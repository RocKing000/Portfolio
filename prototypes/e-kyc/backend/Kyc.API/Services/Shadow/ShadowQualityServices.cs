using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.DTOs.Processing;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Services.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services.Shadow;

/// <summary>In-memory counters for events that leave no database row (skipped or failed submissions). They reset on restart.</summary>
public sealed class ShadowQualityMetrics
{
    private long _submitted, _duplicates, _skippedRate, _skippedQueue, _submitFailed;
    public void Submitted() => Interlocked.Increment(ref _submitted);
    public void Duplicate() => Interlocked.Increment(ref _duplicates);
    public void SkippedRateLimit() => Interlocked.Increment(ref _skippedRate);
    public void SkippedQueueFull() => Interlocked.Increment(ref _skippedQueue);
    public void SubmitFailed() => Interlocked.Increment(ref _submitFailed);
    public ShadowMetricsSnapshot Snapshot() => new(Interlocked.Read(ref _submitted), Interlocked.Read(ref _duplicates),
        Interlocked.Read(ref _skippedRate), Interlocked.Read(ref _skippedQueue), Interlocked.Read(ref _submitFailed));
}

public sealed record ShadowMetricsSnapshot(long Submitted, long DuplicateSubmissions, long SkippedByRateLimit, long SkippedQueueFull, long SubmitFailures);

/// <summary>
/// Collects what the synchronous assessment observed during a request. Scoped to the request; the session service flushes it
/// only after the session (and its new evidence row) has been committed, so the shadow task can always find the evidence.
/// Recording is a no-op while the feature is disabled.
/// </summary>
public sealed class ShadowQualityCapture(IOptions<ShadowImageQualityOptions> options)
{
    private readonly List<BaselineQuality> _pending = [];
    public bool Enabled => options.Value.Enabled;
    public void Record(BaselineQuality baseline) { if (Enabled) _pending.Add(baseline); }
    public IReadOnlyList<BaselineQuality> Drain()
    {
        var items = _pending.ToList();
        _pending.Clear();
        return items;
    }
}

/// <summary>Which quality implementation the processing service reports. "unknown" when it cannot be asked, which makes any comparison NOT_COMPARABLE.</summary>
public sealed class ProcessingVersionCache(IServiceScopeFactory scopes, TimeProvider clock)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30), FailureTtl = TimeSpan.FromSeconds(5);
    private (string Implementation, string Config) _value = (ImageQualityResultV1.UnknownVersion, ImageQualityResultV1.UnknownVersion);
    private DateTimeOffset _expires = DateTimeOffset.MinValue;

    public async Task<(string Implementation, string Config)> GetCachedAsync(CancellationToken ct)
    {
        if (clock.GetUtcNow() < _expires) return _value;
        _value = await FetchAsync(ct);
        _expires = clock.GetUtcNow() + (_value.Implementation == ImageQualityResultV1.UnknownVersion ? FailureTtl : Ttl);
        return _value;
    }

    /// <summary>Always asks the service. Used by the shadow task so it records the versions it really ran with.</summary>
    public async Task<(string Implementation, string Config)> FetchAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var health = await scope.ServiceProvider.GetRequiredService<IProcessingClient>().GetHealthAsync(ct);
            return health?.Quality is { } q && !string.IsNullOrWhiteSpace(q.Implementation) && !string.IsNullOrWhiteSpace(q.ConfigVersion)
                ? (q.Implementation, q.ConfigVersion)
                : (ImageQualityResultV1.UnknownVersion, ImageQualityResultV1.UnknownVersion);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (ImageQualityResultV1.UnknownVersion, ImageQualityResultV1.UnknownVersion);
        }
    }
}

public sealed record BaselineRecorded(Guid ComparisonId, bool Created, ComparisonStatus Status);

/// <summary>
/// Reconciliation: the only writer of <see cref="ImageQualityComparison"/>. Each side (baseline, shadow, task-ended) is an
/// idempotent upsert; the first terminal outcome wins and later reports are ignored, so a retry, a duplicate delivery or a
/// late result can never create a second record or overwrite a finished one. Takes no part in any KYC decision.
/// </summary>
public sealed class ImageQualityComparisonService(KycDbContext db, IOptions<ShadowImageQualityOptions> options, TimeProvider clock, ILogger<ImageQualityComparisonService> logger)
{
    private const int ConcurrencyRetries = 4;

    public async Task<BaselineRecorded> RecordBaselineAsync(BaselineQuality b, string implementation, string config, CancellationToken ct)
    {
        var existing = await FindAsync(b.EvidenceId, implementation, config, ct);
        if (existing is not null) return new(existing.Id, false, existing.Status);

        var baseline = ImageQualityResultV1.From(b.Detection, b.BytesSha256, implementation, config);
        var row = new ImageQualityComparison
        {
            Id = Guid.NewGuid(), KycSessionId = b.SessionId, EvidenceId = b.EvidenceId, EvidenceSha256 = baseline.EvidenceSha256,
            ImplementationVersion = implementation, ConfigVersion = config, BaselineJson = baseline.ToJson(),
            BaselineStartedAt = b.StartedAt, BaselineCompletedAt = b.CompletedAt, BaselineDurationMs = b.DurationMs, CreatedAt = clock.GetUtcNow(),
        };
        db.ImageQualityComparisons.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
            return new(row.Id, true, row.Status);
        }
        catch (DbUpdateException)
        {
            // Lost a race with another submitter for the same evidence and versions: the unique index guarantees one row.
            db.ChangeTracker.Clear();
            var winner = await FindAsync(b.EvidenceId, implementation, config, ct) ?? throw new InvalidOperationException("Comparison row vanished after a unique-key conflict.");
            return new(winner.Id, false, winner.Status);
        }
    }

    public async Task AttachTaskAsync(Guid comparisonId, Guid taskId, CancellationToken ct)
    {
        var row = await db.ImageQualityComparisons.FirstOrDefaultAsync(c => c.Id == comparisonId, ct);
        if (row is null || row.ShadowTaskId is not null) return;
        row.ShadowTaskId = taskId;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { db.ChangeTracker.Clear(); }
    }

    /// <summary>Records the shadow's report. Returns the resulting status; a report for an already-finished comparison is ignored.</summary>
    public async Task<ComparisonStatus> RecordShadowAsync(Guid comparisonId, ShadowOutcome outcome, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            db.ChangeTracker.Clear();
            var row = await db.ImageQualityComparisons.FirstOrDefaultAsync(c => c.Id == comparisonId, ct)
                ?? throw new KeyNotFoundException("Comparison not found.");
            if (row.Status != ComparisonStatus.PENDING)
            {
                if (row.ShadowEvidenceSha256 is not null && outcome.EvidenceSha256 is not null &&
                    !string.Equals(row.ShadowEvidenceSha256, outcome.EvidenceSha256, StringComparison.OrdinalIgnoreCase))
                    logger.LogWarning("Late shadow result for comparison {ComparisonId} ignored: it refers to different evidence than the recorded one", comparisonId);
                return row.Status; // first outcome wins
            }

            row.ShadowStartedAt = outcome.StartedAt;
            row.ShadowCompletedAt = outcome.CompletedAt;
            row.ShadowDurationMs = outcome.DurationMs;
            row.QueueDelayMs = outcome.QueueDelayMs;
            row.ShadowEvidenceSha256 = outcome.EvidenceSha256?.ToUpperInvariant();
            row.ComparedAt = clock.GetUtcNow();

            switch (outcome.Kind)
            {
                case ShadowOutcomeKind.EvidenceUnavailable:
                    (row.Status, row.StatusCode) = (ComparisonStatus.EVIDENCE_UNAVAILABLE, outcome.Code);
                    break;
                case ShadowOutcomeKind.NotComparable:
                    (row.Status, row.StatusCode) = (ComparisonStatus.NOT_COMPARABLE, outcome.Code);
                    break;
                default:
                    var shadow = outcome.Result!;
                    row.ShadowJson = shadow.ToJson();
                    (row.ShadowImplementationVersion, row.ShadowConfigVersion) = (shadow.ImplementationVersion, shadow.ConfigVersion);
                    var baseline = ImageQualityResultV1.Parse(row.BaselineJson)!;
                    var verdict = QualityComparer.Compare(baseline, shadow, options.Value.NumericTolerance);
                    row.Status = verdict.Status;
                    row.StatusCode = verdict.Code;
                    row.DifferencesJson = verdict.Differences.Count == 0 ? null : JsonSerializer.Serialize(verdict.Differences, ImageQualityResultV1.Json);
                    break;
            }

            try
            {
                await db.SaveChangesAsync(ct);
                return row.Status;
            }
            catch (DbUpdateConcurrencyException) when (attempt < ConcurrencyRetries)
            {
                // Someone else (the sweep, a duplicate delivery) finished it first: reload and let the first outcome win.
            }
        }
    }

    /// <summary>
    /// Closes comparisons whose shadow task ended without a result (failed, timed out, cancelled) and ones whose task was never
    /// created. Safe to run repeatedly and from several processes: only PENDING rows change, guarded by the row version.
    /// </summary>
    public async Task<int> ReconcileEndedTasksAsync(int batch, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var ended = await (from c in db.ImageQualityComparisons
                           join t in db.WorkTasks on c.ShadowTaskId equals t.Id
                           where c.Status == ComparisonStatus.PENDING &&
                                 (t.Status == WorkTaskStatus.FAILED || t.Status == WorkTaskStatus.TIMED_OUT || t.Status == WorkTaskStatus.CANCELLED)
                           select new { c.Id, t.Status, t.ErrorCode, t.CompletedAt }).Take(batch).ToListAsync(ct);
        var closed = 0;
        foreach (var e in ended)
        {
            var status = e.Status == WorkTaskStatus.TIMED_OUT ? ComparisonStatus.TASK_TIMED_OUT : ComparisonStatus.TASK_FAILED;
            closed += await CloseAsync(e.Id, status, Safe(e.ErrorCode) ?? e.Status.ToString(), now, ct);
        }

        var cutoff = now - TimeSpan.FromSeconds(options.Value.UnsubmittedGraceSeconds);
        var unsubmitted = await db.ImageQualityComparisons.AsNoTracking()
            .Where(c => c.Status == ComparisonStatus.PENDING && c.ShadowTaskId == null && c.CreatedAt < cutoff)
            .Select(c => c.Id).Take(batch).ToListAsync(ct);
        foreach (var id in unsubmitted) closed += await CloseAsync(id, ComparisonStatus.TASK_FAILED, "NOT_SUBMITTED", now, ct);
        return closed;
    }

    private async Task<int> CloseAsync(Guid id, ComparisonStatus status, string code, DateTimeOffset now, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var row = await db.ImageQualityComparisons.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (row is null || row.Status != ComparisonStatus.PENDING) return 0;
        (row.Status, row.StatusCode, row.ComparedAt) = (status, code, now);
        try { await db.SaveChangesAsync(ct); return 1; }
        catch (DbUpdateConcurrencyException) { db.ChangeTracker.Clear(); return 0; } // a result arrived first; it wins
    }

    private static string? Safe(string? code) => code is { Length: > 0 } c && c.Length <= 64 ? c : null;

    private Task<ImageQualityComparison?> FindAsync(Guid evidenceId, string implementation, string config, CancellationToken ct) =>
        db.ImageQualityComparisons.AsNoTracking().FirstOrDefaultAsync(c => c.EvidenceId == evidenceId && c.ImplementationVersion == implementation && c.ConfigVersion == config, ct);
}

/// <summary>
/// Durable, bounded, non-blocking submission of shadow tasks. Runs after the request's own commit, in its own DI scope, and
/// never throws: a failure here is logged and counted but must not affect the applicant.
/// </summary>
public sealed class ShadowQualitySubmitter(
    IServiceScopeFactory scopes, IOptions<ShadowImageQualityOptions> options, ShadowQualityMetrics metrics,
    ProcessingVersionCache versions, TimeProvider clock, ILogger<ShadowQualitySubmitter> logger)
{
    private readonly object _gate = new();
    private long _windowSecond;
    private int _inWindow;

    public async Task SubmitAsync(IReadOnlyList<BaselineQuality> items, CancellationToken ct)
    {
        foreach (var item in items)
        {
            try { await SubmitOneAsync(item, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                metrics.SubmitFailed();
                logger.LogWarning("Shadow image-quality submission failed ({ExceptionType}); the applicant journey is unaffected", ex.GetType().Name);
            }
        }
    }

    private bool TakeRateToken()
    {
        var second = clock.GetUtcNow().ToUnixTimeSeconds();
        lock (_gate)
        {
            if (second != _windowSecond) (_windowSecond, _inWindow) = (second, 0);
            if (_inWindow >= options.Value.SubmissionRateLimit) return false;
            _inWindow++;
            return true;
        }
    }

    /// <summary>Idempotency key: evidence identity + task type + implementation version + configuration version (hashed to a bounded length).</summary>
    public static string KeyFor(Guid evidenceId, string implementation, string config)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{TaskTypes.DocumentImageQualityShadow}|{implementation}|{config}")))[..16].ToLowerInvariant();
        return $"shadowq:{evidenceId:N}:{digest}";
    }

    private async Task SubmitOneAsync(BaselineQuality item, CancellationToken ct)
    {
        var o = options.Value;
        if (!o.Enabled) return;
        if (!TakeRateToken()) { metrics.SkippedRateLimit(); return; }

        var (implementation, config) = await versions.GetCachedAsync(ct);
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var open = await db.WorkTasks.CountAsync(t => t.TaskType == TaskTypes.DocumentImageQualityShadow &&
            (t.Status == WorkTaskStatus.QUEUED || t.Status == WorkTaskStatus.RUNNING || t.Status == WorkTaskStatus.RETRY_PENDING), ct);
        if (open >= o.MaxQueuedTasks) { metrics.SkippedQueueFull(); return; }

        var comparisons = scope.ServiceProvider.GetRequiredService<ImageQualityComparisonService>();
        var recorded = await comparisons.RecordBaselineAsync(item, implementation, config, ct);
        var result = await scope.ServiceProvider.GetRequiredService<ITaskStore>().SubmitAsync(new SubmitTaskRequest(
            TaskTypes.DocumentImageQualityShadow, KeyFor(item.EvidenceId, implementation, config), item.SessionId,
            $"shadowq:{recorded.ComparisonId}", Priority: 0, IsRequired: false, MaxAttempts: o.MaxAttempts,
            TimeoutSeconds: o.TaskTimeoutSeconds, CorrelationId: item.CorrelationId), ct);
        await comparisons.AttachTaskAsync(recorded.ComparisonId, result.TaskId, ct);
        if (result.Created) metrics.Submitted(); else metrics.Duplicate();
    }
}

/// <summary>
/// The shadow task. Re-reads the same front evidence through secure storage, verifies it is the very bytes the baseline
/// assessed, calls the same processing endpoint, and records the structured result with the reconciler. It never touches a
/// session, station, OCR result or applicant-visible outcome, and a mismatch is a measurement, not a failure.
/// </summary>
public sealed class ImageQualityShadowHandler(
    KycDbContext db, IEvidenceStorage storage, IProcessingClient processing, ImageQualityComparisonService comparisons,
    ProcessingVersionCache versions, IOptions<ProcessingOptions> processingOptions, TimeProvider clock) : ITaskHandler
{
    private const string Prefix = "shadowq:";

    public async Task<TaskHandlerResult> ExecuteAsync(TaskExecutionContext context, CancellationToken ct)
    {
        if (context.PayloadReference is not { } reference || !reference.StartsWith(Prefix, StringComparison.Ordinal) ||
            !Guid.TryParse(reference.AsSpan(Prefix.Length), out var comparisonId))
            return new TaskHandlerResult.Permanent("INVALID_PAYLOAD", "The task payload is not a comparison reference.");

        var comparison = await db.ImageQualityComparisons.AsNoTracking().FirstOrDefaultAsync(c => c.Id == comparisonId, ct);
        if (comparison is null) return new TaskHandlerResult.Permanent("COMPARISON_NOT_FOUND", "The comparison record does not exist.");
        var resultRef = $"qualitycmp:{comparisonId}";
        if (comparison.Status != ComparisonStatus.PENDING) return new TaskHandlerResult.Success(resultRef); // duplicate delivery: already decided

        var task = await db.WorkTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == context.TaskId, ct);
        var started = clock.GetUtcNow();
        var queueDelay = task is null ? 0 : (int)Math.Max(0, (started - (task.ScheduledAt > task.CreatedAt ? task.ScheduledAt : task.CreatedAt)).TotalMilliseconds);
        ShadowOutcome Outcome(ShadowOutcomeKind kind, string? code, ImageQualityResultV1? result, string? hash)
        {
            var done = clock.GetUtcNow();
            return new(kind, code, result, hash, started, done, (int)(done - started).TotalMilliseconds, queueDelay);
        }

        var evidence = await db.CapturedEvidence.AsNoTracking().FirstOrDefaultAsync(e => e.Id == comparison.EvidenceId, ct);
        if (evidence is null || evidence.KycSessionId != comparison.KycSessionId || (context.SessionId is { } sid && sid != evidence.KycSessionId))
            return await Finish(Outcome(ShadowOutcomeKind.EvidenceUnavailable, "EVIDENCE_NOT_FOUND", null, null));
        if (evidence.DeletedAt is not null)
            return await Finish(Outcome(ShadowOutcomeKind.EvidenceUnavailable, "EVIDENCE_DELETED", null, null));

        byte[] content;
        try { content = await storage.ReadAsync(evidence.StorageKey, ct); }
        catch (EvidenceUnavailableException) { return await Finish(Outcome(ShadowOutcomeKind.EvidenceUnavailable, "EVIDENCE_UNREADABLE", null, null)); }
        catch (IOException) { return new TaskHandlerResult.Retryable("STORAGE_IO_ERROR", "The storage could not be read."); }

        var hash = Convert.ToHexString(SHA256.HashData(content));
        // Never silently assess a different image: the bytes must be those recorded at capture and those the baseline assessed.
        if (!hash.Equals(evidence.Sha256, StringComparison.OrdinalIgnoreCase))
            return await Finish(Outcome(ShadowOutcomeKind.NotComparable, "EVIDENCE_HASH_CHANGED", null, hash));
        if (!hash.Equals(comparison.EvidenceSha256, StringComparison.OrdinalIgnoreCase))
            return await Finish(Outcome(ShadowOutcomeKind.NotComparable, "EVIDENCE_HASH_DIFFERS", null, hash));

        try
        {
            var (implementation, config) = await versions.FetchAsync(ct);
            var detection = await processing.DetectDocumentAsync(new DocumentImageRequest(
                $"shadowq-{comparisonId:N}"[..24], StationPayload.From(content), processingOptions.Value.MockScenario.ToUpperInvariant()), ct);
            return await Finish(Outcome(ShadowOutcomeKind.Result, null, ImageQualityResultV1.From(detection, hash, implementation, config), hash));
        }
        catch (ProcessingUnavailableException)
        {
            return new TaskHandlerResult.Retryable("PROCESSING_UNAVAILABLE", "The processing service could not be reached.");
        }
        catch (ProcessingRejectedException)
        {
            return new TaskHandlerResult.Permanent("PROCESSING_REJECTED", "The processing service rejected the image.");
        }

        async Task<TaskHandlerResult> Finish(ShadowOutcome outcome)
        {
            await comparisons.RecordShadowAsync(comparisonId, outcome, CancellationToken.None);
            return new TaskHandlerResult.Success(resultRef);
        }
    }
}

/// <summary>Builds the image payload exactly as the synchronous path does (one place, no copy of the logic).</summary>
public static class StationPayload
{
    public static ImagePayload From(byte[] bytes) => Kyc.API.Services.Workflow.StationExecutionContext.Payload(bytes);
}
