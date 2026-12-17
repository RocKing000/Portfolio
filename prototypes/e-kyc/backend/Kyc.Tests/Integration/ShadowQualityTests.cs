using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.DTOs.Processing;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Shadow;
using Kyc.API.Services.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Kyc.Tests.Integration;

/// <summary>
/// Phase 2.6 against a real host: SQL Server LocalDB, the real task coordinator, real encrypted evidence storage and the
/// real session workflow. Only the Python service is faked (deterministic, with shadow-only failure switches).
/// </summary>
public class ShadowQualityTests(ShadowCoordinatorFactory f) : IClassFixture<ShadowCoordinatorFactory>, IAsyncLifetime
{
    // Legacy compatibility set: the shadow comparison is hooked on the single-document front capture and is off by default.
    // Whether it should also run for requirement pages is an open item (LEGACY_DEPENDENCIES, row 9).
    public Task InitializeAsync() => f.UseLegacyWorkflowAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private IServiceScope Scope() => f.Services.CreateScope();
    private ShadowImageQualityOptions Options => f.Services.GetRequiredService<IOptions<ShadowImageQualityOptions>>().Value;

    private async Task<T> Until<T>(Func<KycDbContext, Task<T?>> probe, string what) where T : class
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < Patience)
        {
            using var s = Scope();
            var v = await probe(s.ServiceProvider.GetRequiredService<KycDbContext>());
            if (v is not null) return v;
            await Task.Delay(100);
        }
        throw new TimeoutException($"Timed out waiting for {what}");
    }

    private Task<ImageQualityComparison> Terminal(Guid sessionId) =>
        Until(db => db.ImageQualityComparisons.AsNoTracking().FirstOrDefaultAsync(c => c.KycSessionId == sessionId && c.Status != ComparisonStatus.PENDING), "a finished comparison");

    private Task<ImageQualityComparison> AnyComparison(Guid sessionId) =>
        Until(db => db.ImageQualityComparisons.AsNoTracking().FirstOrDefaultAsync(c => c.KycSessionId == sessionId), "a comparison row");

    private async Task<CapturedEvidence> FrontEvidence(Guid sessionId)
    {
        using var s = Scope();
        return await s.ServiceProvider.GetRequiredService<KycDbContext>().CapturedEvidence.AsNoTracking()
            .FirstAsync(e => e.KycSessionId == sessionId && e.EvidenceType == EvidenceType.DOCUMENT_FRONT && e.IsCurrent);
    }

    /// <summary>A finished session whose shadow submission was switched off, so tests can arrange the shadow side by hand.</summary>
    private async Task<(SessionStateDto State, CapturedEvidence Front, byte[] Bytes)> SessionWithoutShadowAsync()
    {
        var was = Options.Enabled;
        Options.Enabled = false;
        try
        {
            var (state, _, bytes) = await f.CompletedSessionAsync();
            return (state, await FrontEvidence(state.Id), bytes);
        }
        finally { Options.Enabled = was; }
    }

    private static BaselineQuality BaselineFor(CapturedEvidence e, string? hash = null) => new(e.KycSessionId, e.Id, hash ?? e.Sha256,
        new DocumentDetectionResponse { Status = "SUCCESS", IsMock = true, DocumentDetected = true, Quality = new ImageQuality(640, 400, 120.5, 40.25, true, []) },
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 12, "KYC-TEST");

    private async Task<Guid> RecordBaselineAsync(CapturedEvidence e, string? hash = null)
    {
        using var s = Scope();
        var (impl, cfg) = await s.ServiceProvider.GetRequiredService<ProcessingVersionCache>().FetchAsync(default);
        return (await s.ServiceProvider.GetRequiredService<ImageQualityComparisonService>().RecordBaselineAsync(BaselineFor(e, hash), impl, cfg, default)).ComparisonId;
    }

    private async Task<Guid> SubmitShadowTaskAsync(CapturedEvidence e, Guid comparisonId, int priority = 0)
    {
        using var s = Scope();
        var r = await s.ServiceProvider.GetRequiredService<ITaskStore>().SubmitAsync(new SubmitTaskRequest(TaskTypes.DocumentImageQualityShadow,
            $"manual-{Guid.NewGuid():N}", e.KycSessionId, $"shadowq:{comparisonId}", Priority: priority, IsRequired: false, MaxAttempts: 3, TimeoutSeconds: 10), default);
        await s.ServiceProvider.GetRequiredService<ImageQualityComparisonService>().AttachTaskAsync(comparisonId, r.TaskId, default);
        return r.TaskId;
    }

    private async Task<TaskHandlerResult> RunHandlerAsync(Guid comparisonId, Guid sessionId)
    {
        using var s = Scope();
        var handler = s.ServiceProvider.GetRequiredService<ImageQualityShadowHandler>();
        return await handler.ExecuteAsync(new TaskExecutionContext(Guid.NewGuid(), sessionId, $"shadowq:{comparisonId}", 1, "corr", s.ServiceProvider), default);
    }

    private async Task<ImageQualityComparison> Row(Guid id)
    {
        using var s = Scope();
        return await s.ServiceProvider.GetRequiredService<KycDbContext>().ImageQualityComparisons.AsNoTracking().FirstAsync(c => c.Id == id);
    }

    // the happy path

    [Fact]
    public async Task Front_capture_creates_a_shadow_task_that_runs_through_the_coordinator_and_matches_with_the_same_hash()
    {
        f.Processing.ResetShadow();
        var (state, _, front) = await f.CompletedSessionAsync();
        Assert.Equal(SessionStatus.COMPLETED, state.Status); // the synchronous path completes normally

        var cmp = await Terminal(state.Id);
        var evidence = await FrontEvidence(state.Id);
        var expected = Convert.ToHexString(SHA256.HashData(front));
        Assert.Equal(ComparisonStatus.MATCH, cmp.Status);
        Assert.Equal(expected, evidence.Sha256);
        Assert.Equal(expected, cmp.EvidenceSha256);          // what the synchronous path assessed
        Assert.Equal(expected, cmp.ShadowEvidenceSha256);    // what the shadow task assessed
        Assert.Equal(evidence.Id, cmp.EvidenceId);
        Assert.Equal("quality-test", cmp.ImplementationVersion);
        Assert.Equal(cmp.ImplementationVersion, cmp.ShadowImplementationVersion);
        Assert.Equal(cmp.ConfigVersion, cmp.ShadowConfigVersion);
        Assert.NotNull(cmp.ShadowDurationMs);
        Assert.NotNull(cmp.QueueDelayMs);
        Assert.True(cmp.BaselineDurationMs >= 0);
        Assert.Null(cmp.DifferencesJson);

        // it ran as a real task, claimed and completed by the coordinator, with an opaque reference and a result reference
        // The comparison is written by the handler before the coordinator marks the task complete: wait for the task too.
        var task = await Until(db => db.WorkTasks.AsNoTracking()
            .SingleOrDefaultAsync(t => t.Id == cmp.ShadowTaskId && t.Status == WorkTaskStatus.COMPLETED), "the shadow task to complete");
        Assert.Equal(TaskTypes.DocumentImageQualityShadow, task.TaskType);
        Assert.Equal(WorkTaskStatus.COMPLETED, task.Status);
        Assert.False(task.IsRequired);
        Assert.Equal($"shadowq:{cmp.Id}", task.PayloadReference);
        Assert.Equal($"qualitycmp:{cmp.Id}", task.ResultReference);
        Assert.Equal(1, f.Processing.ShadowCalls); // exactly one additional Python request per front image
    }

    [Fact]
    public async Task A_mismatch_is_recorded_field_by_field_and_changes_no_applicant_outcome()
    {
        f.Processing.ResetShadow();
        f.Processing.QualityForCall = shadow => shadow ? new ImageQuality(640, 400, 99.5, 40.25, true, ["LOW_CONTRAST"]) : new ImageQuality(640, 400, 120.5, 40.25, true, []);
        try
        {
            var (state, client, _) = await f.CompletedSessionAsync();
            var cmp = await Terminal(state.Id);
            Assert.Equal(ComparisonStatus.MISMATCH, cmp.Status);
            Assert.Contains("brightness", cmp.DifferencesJson);
            Assert.Contains("issues", cmp.DifferencesJson);

            // the synchronous result stands: the session is exactly as it would be without the shadow
            var after = await (await client.GetAsync($"/api/kyc/sessions/{state.Id}")).ReadAsync<SessionStateDto>();
            Assert.Equal((SessionStatus.COMPLETED, state.Outcome, state.CurrentStation, state.ManualReviewRequired), (after.Status, after.Outcome, after.CurrentStation, after.ManualReviewRequired));
            Assert.Equal(state.Stations.Select(x => x.Status), after.Stations.Select(x => x.Status));
        }
        finally { f.Processing.ResetShadow(); }
    }

    [Fact]
    public async Task When_disabled_nothing_is_collected_submitted_or_compared()
    {
        Options.Enabled = false;
        try
        {
            var (state, _, _) = await f.CompletedSessionAsync();
            using var s = Scope();
            var db = s.ServiceProvider.GetRequiredService<KycDbContext>();
            Assert.False(await db.ImageQualityComparisons.AnyAsync(c => c.KycSessionId == state.Id));
            Assert.False(await db.WorkTasks.AnyAsync(t => t.KycSessionId == state.Id && t.TaskType == TaskTypes.DocumentImageQualityShadow));
        }
        finally { Options.Enabled = true; }
    }

    // failure handling

    [Fact]
    public async Task Python_unavailable_for_the_shadow_retries_then_records_TASK_FAILED_and_never_affects_the_applicant()
    {
        f.Processing.ResetShadow();
        f.Processing.ShadowFailure = "UNAVAILABLE";
        try
        {
            var (state, _, _) = await f.CompletedSessionAsync();
            Assert.Equal(SessionStatus.COMPLETED, state.Status);
            var cmp = await Terminal(state.Id);
            Assert.Equal(ComparisonStatus.TASK_FAILED, cmp.Status);
            Assert.Equal("PROCESSING_UNAVAILABLE", cmp.StatusCode);
            using var s = Scope();
            var task = await s.ServiceProvider.GetRequiredService<KycDbContext>().WorkTasks.AsNoTracking().SingleAsync(t => t.Id == cmp.ShadowTaskId);
            Assert.Equal(WorkTaskStatus.FAILED, task.Status);
            Assert.Equal(3, task.AttemptNumber); // the existing retry policy, no new retry infrastructure
        }
        finally { f.Processing.ResetShadow(); }
    }

    [Fact]
    public async Task A_transient_shadow_failure_is_retried_and_still_yields_exactly_one_comparison()
    {
        f.Processing.ResetShadow();
        f.Processing.ShadowTransientFailures = 1;
        try
        {
            var (state, _, _) = await f.CompletedSessionAsync();
            var cmp = await Terminal(state.Id);
            Assert.Equal(ComparisonStatus.MATCH, cmp.Status);
            using var s = Scope();
            var db = s.ServiceProvider.GetRequiredService<KycDbContext>();
            Assert.Equal(2, (await db.WorkTasks.AsNoTracking().SingleAsync(t => t.Id == cmp.ShadowTaskId)).AttemptNumber);
            Assert.Equal(1, await db.ImageQualityComparisons.CountAsync(c => c.KycSessionId == state.Id));
            Assert.Equal(1, await db.WorkTasks.CountAsync(t => t.KycSessionId == state.Id && t.TaskType == TaskTypes.DocumentImageQualityShadow));
        }
        finally { f.Processing.ResetShadow(); }
    }

    [Fact]
    public async Task A_hanging_shadow_does_not_delay_the_applicant_and_ends_as_TASK_TIMED_OUT()
    {
        f.Processing.ResetShadow();
        f.Processing.ShadowFailure = "HANG";
        try
        {
            var (state, _, _) = await f.CompletedSessionAsync();
            Assert.Equal(SessionStatus.COMPLETED, state.Status);            // the response did not wait for the shadow
            Assert.Equal(ComparisonStatus.PENDING, (await AnyComparison(state.Id)).Status);

            var cmp = await Terminal(state.Id);
            Assert.Equal(ComparisonStatus.TASK_TIMED_OUT, cmp.Status);
            using var s = Scope();
            Assert.Equal(WorkTaskStatus.TIMED_OUT, (await s.ServiceProvider.GetRequiredService<KycDbContext>().WorkTasks.AsNoTracking().SingleAsync(t => t.Id == cmp.ShadowTaskId)).Status);
        }
        finally { f.Processing.ResetShadow(); }
    }

    [Fact]
    public async Task A_worker_that_crashes_mid_task_is_recovered_and_the_comparison_still_completes_once()
    {
        f.Processing.ResetShadow();
        var (_, front, _) = await SessionWithoutShadowAsync();
        var id = await RecordBaselineAsync(front);

        // "crash": a worker claims the task and then never reports or heartbeats. The live coordinator is parked while the task
        // is submitted and claimed, or it could take it first and there would be no crash to recover from.
        Guid taskId;
        using (await f.Claims.OnlyAsync("crashed-worker"))
        {
            taskId = await SubmitShadowTaskAsync(front, id, priority: 100);
            using var s = Scope();
            var store = s.ServiceProvider.GetRequiredService<ITaskStore>();
            Assert.Equal(taskId, Assert.Single(await store.ClaimAsync("crashed-worker", 1, [TaskTypes.DocumentImageQualityShadow], default)).Id);
        }

        var cmp = await Until(db => db.ImageQualityComparisons.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id && c.Status != ComparisonStatus.PENDING), "recovery");
        Assert.Equal(ComparisonStatus.MATCH, cmp.Status);
        using var s2 = Scope();
        var db2 = s2.ServiceProvider.GetRequiredService<KycDbContext>();
        Assert.Equal(2, (await db2.WorkTasks.AsNoTracking().SingleAsync(t => t.Id == taskId)).AttemptNumber);
        Assert.Equal(1, await db2.ImageQualityComparisons.CountAsync(c => c.EvidenceId == front.Id));
        var workers = await db2.WorkTaskAttempts.AsNoTracking().Where(a => a.TaskId == taskId).OrderBy(a => a.AttemptNumber)
            .Select(a => a.WorkerId).ToListAsync();
        Assert.Equal(2, workers.Count);
        Assert.Equal("crashed-worker", workers[0]);
        Assert.NotEqual("crashed-worker", workers[1]);
    }

    // evidence identity

    [Fact]
    public async Task Deleted_evidence_fails_safely_without_calling_python_or_substituting_anything()
    {
        f.Processing.ResetShadow();
        var (_, front, _) = await SessionWithoutShadowAsync();
        var id = await RecordBaselineAsync(front);
        using (var s = Scope())
        {
            var db = s.ServiceProvider.GetRequiredService<KycDbContext>();
            var e = await db.CapturedEvidence.FirstAsync(x => x.Id == front.Id);
            await s.ServiceProvider.GetRequiredService<IEvidenceStorage>().DeleteAsync(e.StorageKey);
            e.DeletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        Assert.IsType<TaskHandlerResult.Success>(await RunHandlerAsync(id, front.KycSessionId));
        var cmp = await Row(id);
        Assert.Equal((ComparisonStatus.EVIDENCE_UNAVAILABLE, "EVIDENCE_DELETED"), (cmp.Status, cmp.StatusCode));
        Assert.Null(cmp.ShadowJson);
        Assert.Equal(0, f.Processing.ShadowCalls);
    }

    [Fact]
    public async Task A_missing_or_tampered_file_is_EVIDENCE_UNAVAILABLE_not_a_retry_loop()
    {
        f.Processing.ResetShadow();
        var (_, front, _) = await SessionWithoutShadowAsync();
        var id = await RecordBaselineAsync(front);
        using (var s = Scope()) await s.ServiceProvider.GetRequiredService<IEvidenceStorage>().DeleteAsync(front.StorageKey);
        Assert.IsType<TaskHandlerResult.Success>(await RunHandlerAsync(id, front.KycSessionId));
        var cmp = await Row(id);
        Assert.Equal((ComparisonStatus.EVIDENCE_UNAVAILABLE, "EVIDENCE_UNREADABLE"), (cmp.Status, cmp.StatusCode));
        Assert.Equal(0, f.Processing.ShadowCalls);
    }

    [Fact]
    public async Task Evidence_whose_recorded_hash_changed_is_NOT_COMPARABLE_and_never_assessed()
    {
        f.Processing.ResetShadow();
        var (_, front, _) = await SessionWithoutShadowAsync();
        var id = await RecordBaselineAsync(front);
        using (var s = Scope())
        {
            var db = s.ServiceProvider.GetRequiredService<KycDbContext>();
            (await db.CapturedEvidence.FirstAsync(x => x.Id == front.Id)).Sha256 = new string('A', 64);
            await db.SaveChangesAsync();
        }
        await RunHandlerAsync(id, front.KycSessionId);
        var cmp = await Row(id);
        Assert.Equal((ComparisonStatus.NOT_COMPARABLE, "EVIDENCE_HASH_CHANGED"), (cmp.Status, cmp.StatusCode));
        Assert.Equal(0, f.Processing.ShadowCalls);
    }

    [Fact]
    public async Task A_baseline_that_assessed_different_bytes_than_the_shadow_reads_is_NOT_COMPARABLE()
    {
        f.Processing.ResetShadow();
        var (_, front, _) = await SessionWithoutShadowAsync();
        var id = await RecordBaselineAsync(front, hash: new string('B', 64));
        await RunHandlerAsync(id, front.KycSessionId);
        var cmp = await Row(id);
        Assert.Equal((ComparisonStatus.NOT_COMPARABLE, "EVIDENCE_HASH_DIFFERS"), (cmp.Status, cmp.StatusCode));
        Assert.Equal(0, f.Processing.ShadowCalls);
    }

    [Fact]
    public async Task Different_implementation_versions_are_NOT_COMPARABLE_not_a_mismatch()
    {
        f.Processing.ResetShadow();
        var (_, front, _) = await SessionWithoutShadowAsync();
        var id = await RecordBaselineAsync(front);   // baseline recorded under "quality-test"
        f.Processing.HealthImplementation = "quality-test-2"; // the service is upgraded before the shadow runs
        try
        {
            await RunHandlerAsync(id, front.KycSessionId);
            var cmp = await Row(id);
            Assert.Equal((ComparisonStatus.NOT_COMPARABLE, "VERSION_DIFFERS"), (cmp.Status, cmp.StatusCode));
            Assert.Equal("quality-test-2", cmp.ShadowImplementationVersion);
        }
        finally { f.Processing.HealthImplementation = "quality-test"; }
    }

    // idempotency and ordering

    [Fact]
    public async Task Duplicate_delivery_and_late_results_never_create_or_overwrite_a_comparison()
    {
        f.Processing.ResetShadow();
        var (_, front, _) = await SessionWithoutShadowAsync();
        var id = await RecordBaselineAsync(front);

        Assert.IsType<TaskHandlerResult.Success>(await RunHandlerAsync(id, front.KycSessionId));
        var first = await Row(id);
        Assert.Equal(ComparisonStatus.MATCH, first.Status);
        Assert.Equal(1, f.Processing.ShadowCalls);

        Assert.IsType<TaskHandlerResult.Success>(await RunHandlerAsync(id, front.KycSessionId)); // duplicate delivery of the same task
        Assert.Equal(1, f.Processing.ShadowCalls);                                                // it did not run the assessment again

        // a late, conflicting report for a finished comparison is ignored: first outcome wins
        using (var s = Scope())
        {
            var late = new ShadowOutcome(ShadowOutcomeKind.Result, null, ImageQualityResultV1.Parse(first.BaselineJson)! with { Brightness = 1.0 }, first.ShadowEvidenceSha256,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, 1);
            var status = await s.ServiceProvider.GetRequiredService<ImageQualityComparisonService>().RecordShadowAsync(id, late, default);
            Assert.Equal(ComparisonStatus.MATCH, status);
        }
        var after = await Row(id);
        Assert.Equal((first.Status, first.ShadowJson, first.ComparedAt, first.ShadowDurationMs), (after.Status, after.ShadowJson, after.ComparedAt, after.ShadowDurationMs));
    }

    [Fact]
    public async Task Submitting_the_same_evidence_twice_creates_one_comparison_and_one_task()
    {
        f.Processing.ResetShadow();
        var (state, _, _) = await f.CompletedSessionAsync();
        var cmp = await Terminal(state.Id);
        var submitter = f.Services.GetRequiredService<ShadowQualitySubmitter>();
        var evidence = await FrontEvidence(state.Id);
        await submitter.SubmitAsync([BaselineFor(evidence), BaselineFor(evidence)], default);

        using var s = Scope();
        var db = s.ServiceProvider.GetRequiredService<KycDbContext>();
        Assert.Equal(1, await db.ImageQualityComparisons.CountAsync(c => c.EvidenceId == evidence.Id));
        Assert.Equal(1, await db.WorkTasks.CountAsync(t => t.KycSessionId == state.Id && t.TaskType == TaskTypes.DocumentImageQualityShadow));
        Assert.Equal(cmp.Id, (await db.ImageQualityComparisons.AsNoTracking().SingleAsync(c => c.EvidenceId == evidence.Id)).Id);
    }

    [Fact]
    public async Task Submission_is_rate_limited_and_the_queue_is_bounded_without_ever_throwing()
    {
        f.Processing.ResetShadow();
        var (_, front, _) = await SessionWithoutShadowAsync();
        var metrics = f.Services.GetRequiredService<ShadowQualityMetrics>();
        var submitter = f.Services.GetRequiredService<ShadowQualitySubmitter>();
        var (oldRate, oldQueue) = (Options.SubmissionRateLimit, Options.MaxQueuedTasks);
        try
        {
            Options.SubmissionRateLimit = 1;
            var before = metrics.Snapshot();
            // five distinct baselines in the same instant: at most one per second gets through the limiter
            var batch = Enumerable.Range(0, 5).Select(_ => BaselineFor(front) with { EvidenceId = Guid.NewGuid() }).ToList();
            await submitter.SubmitAsync(batch, default); // unknown evidence ids: any that pass the limiter fail safely and are counted
            var after = metrics.Snapshot();
            Assert.True(after.SkippedByRateLimit - before.SkippedByRateLimit >= 3, "most of the burst must be skipped by the rate limit");

            Options.SubmissionRateLimit = 100;
            Options.MaxQueuedTasks = 1;
            using (var s = Scope())
            {   // occupy the bounded queue with a task that is not due for an hour
                await s.ServiceProvider.GetRequiredService<ITaskStore>().SubmitAsync(new SubmitTaskRequest(TaskTypes.DocumentImageQualityShadow, $"cap-{Guid.NewGuid():N}", front.KycSessionId,
                    $"shadowq:{Guid.NewGuid()}", ScheduledAt: DateTimeOffset.UtcNow.AddHours(1)), default);
            }
            var b2 = metrics.Snapshot();
            await submitter.SubmitAsync([BaselineFor(front) with { EvidenceId = Guid.NewGuid() }], default);
            Assert.Equal(b2.SkippedQueueFull + 1, metrics.Snapshot().SkippedQueueFull);
        }
        finally { (Options.SubmissionRateLimit, Options.MaxQueuedTasks) = (oldRate, oldQueue); }
    }

    // reconciliation sweep

    [Fact]
    public async Task A_comparison_whose_task_failed_permanently_or_was_never_created_is_closed_by_the_sweep()
    {
        var (_, front, _) = await SessionWithoutShadowAsync();
        var id = await RecordBaselineAsync(front);
        // the task points at a comparison that does not exist: a permanent failure
        using (var s = Scope())
        {
            var r = await s.ServiceProvider.GetRequiredService<ITaskStore>().SubmitAsync(new SubmitTaskRequest(TaskTypes.DocumentImageQualityShadow, $"bad-{Guid.NewGuid():N}",
                front.KycSessionId, $"shadowq:{Guid.NewGuid()}", IsRequired: false), default);
            await s.ServiceProvider.GetRequiredService<ImageQualityComparisonService>().AttachTaskAsync(id, r.TaskId, default);
        }
        var cmp = await Until(db => db.ImageQualityComparisons.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id && c.Status != ComparisonStatus.PENDING), "the sweep");
        Assert.Equal((ComparisonStatus.TASK_FAILED, "COMPARISON_NOT_FOUND"), (cmp.Status, cmp.StatusCode));

        // a comparison that never got a task is closed after the grace period
        var (_, front2, _) = await SessionWithoutShadowAsync();
        var orphan = await RecordBaselineAsync(front2);
        using (var s = Scope())
        {
            var db = s.ServiceProvider.GetRequiredService<KycDbContext>();
            (await db.ImageQualityComparisons.FirstAsync(c => c.Id == orphan)).CreatedAt = DateTimeOffset.UtcNow.AddHours(-1);
            await db.SaveChangesAsync();
        }
        var closed = await Until(db => db.ImageQualityComparisons.AsNoTracking().FirstOrDefaultAsync(c => c.Id == orphan && c.Status != ComparisonStatus.PENDING), "the sweep of an unsubmitted comparison");
        Assert.Equal((ComparisonStatus.TASK_FAILED, "NOT_SUBMITTED"), (closed.Status, closed.StatusCode));
    }

    // monitoring and privacy

    [Fact]
    public async Task Monitoring_exposes_the_task_type_and_comparison_outcomes_to_staff_only_without_images_or_identifiers()
    {
        f.Processing.ResetShadow();
        var (state, applicant, _) = await f.CompletedSessionAsync();
        var cmp = await Terminal(state.Id);

        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().GetAsync("/api/admin/shadow-quality/summary")).StatusCode);
        Assert.True((await applicant.GetAsync("/api/admin/shadow-quality/summary")).StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);

        foreach (var (user, pw) in new[] { ("admin", KycApiFactory.AdminPassword), ("operator", KycApiFactory.OperatorPassword) })
        {
            var staff = await f.LoginAsync(user, pw);
            var summaryResponse = await staff.GetAsync("/api/admin/shadow-quality/summary");
            Assert.Equal(HttpStatusCode.OK, summaryResponse.StatusCode);
            var body = await summaryResponse.Content.ReadAsStringAsync();
            var summary = System.Text.Json.JsonSerializer.Deserialize<ShadowQualitySummaryDto>(body, ApiHelpers.Json);
            // The task row is closed just after the comparison it produced, so a slow machine can read the summary in between.
            for (var i = 0; i < 50 && summary!.TasksByStatus.GetValueOrDefault("COMPLETED") < 1; i++)
            {
                await Task.Delay(100);
                body = await (await staff.GetAsync("/api/admin/shadow-quality/summary")).Content.ReadAsStringAsync();
                summary = System.Text.Json.JsonSerializer.Deserialize<ShadowQualitySummaryDto>(body, ApiHelpers.Json);
            }
            Assert.True(summary!.Enabled);
            Assert.True(summary.ComparisonsByStatus.GetValueOrDefault("MATCH") >= 1);
            Assert.True(summary.TasksByStatus.GetValueOrDefault("COMPLETED") >= 1);
            Assert.True(summary.ShadowDuration.Samples >= 1);
            Assert.NotNull(summary.BaselineDuration.P95Ms);
            Assert.Contains("not a KYC failure", summary.Note);

            var list = await staff.GetAsync($"/api/admin/shadow-quality/comparisons?sessionId={state.Id}");
            var listBody = await list.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            Assert.Contains(cmp.Id.ToString(), listBody);
            foreach (var forbidden in new[] { "contentBase64", "storageKey", "aadhaar", "stackTrace", "password" })
            {
                Assert.DoesNotContain(forbidden, body, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(forbidden, listBody, StringComparison.OrdinalIgnoreCase);
            }
            Assert.Equal(HttpStatusCode.OK, (await staff.GetAsync($"/api/admin/shadow-quality/comparisons/{cmp.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await staff.GetAsync($"/api/admin/shadow-quality/comparisons/{Guid.NewGuid()}")).StatusCode);
        }

        // the generic task monitoring also lists the new type
        var admin = await f.LoginAsync("admin", KycApiFactory.AdminPassword);
        var tasks = await (await admin.GetAsync("/api/admin/tasks/summary")).Content.ReadFromJsonAsync<TaskSummaryDto>(ApiHelpers.Json);
        Assert.Contains(tasks!.ByType, t => t.TaskType == TaskTypes.DocumentImageQualityShadow);
        // there is no write endpoint
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await admin.PostAsJsonAsync("/api/admin/shadow-quality/comparisons", new { })).StatusCode);
        // privacy: logs never contain the evidence hash or image content
        Assert.DoesNotContain(f.Logs.Lines, l => l.Contains(cmp.EvidenceSha256, StringComparison.OrdinalIgnoreCase));
    }

    // workflow regression

    private static string Project(SessionStateDto s) => System.Text.Json.JsonSerializer.Serialize(new
    {
        s.Status, s.Outcome, s.CurrentStation, s.ManualReviewRequired, s.ProgressPercent, s.StatusMessage, s.IsTerminal, s.DocumentType, s.ReviewStatus,
        Stations = s.Stations.Select(x => new { x.Key, x.Status, x.RetriesUsed }).ToList(),
    }, ApiHelpers.Json);

    [Fact]
    public async Task Sync_only_and_shadow_enabled_produce_identical_applicant_outcomes_even_when_the_shadow_fails()
    {
        using var control = new KycApiFactory(); // shadow disabled, coordinator off: the pre-Phase-2.6 behaviour
        await control.UseLegacyWorkflowAsync(); // the control must take the same single-document path as the shadow run
        f.Processing.ResetShadow();

        var withoutShadow = Project((await control.CompletedSessionAsync()).State);
        var withShadow = Project((await f.CompletedSessionAsync()).State);
        Assert.Equal(withoutShadow, withShadow);

        // a manual-review journey (face match below threshold) is unchanged as well
        Assert.Equal(Project((await control.ManualReviewSessionAsync()).State), Project((await f.ManualReviewSessionAsync()).State));

        // and with a shadow that always fails, still identical
        f.Processing.ShadowFailure = "UNAVAILABLE";
        try { Assert.Equal(withoutShadow, Project((await f.CompletedSessionAsync()).State)); }
        finally { f.Processing.ResetShadow(); }
    }

    [Fact]
    public async Task The_synchronous_detection_result_is_stored_exactly_as_before_when_the_shadow_is_enabled()
    {
        // Neither run is purged: decision D1 minimises the stored results of a purged case, so only like may be compared with like.
        using var control = new UnpurgedFactory();
        await control.UseLegacyWorkflowAsync();
        var a = await control.CompletedSessionAsync();
        var b = await f.CompletedSessionAsync();
        static async Task<List<string>> Results(KycApiFactory fac, Guid id)
        {
            using var s = fac.Services.CreateScope();
            return (await s.ServiceProvider.GetRequiredService<KycDbContext>().VerificationResults.AsNoTracking()
                .Where(r => r.KycSessionId == id).ToListAsync()).OrderBy(r => r.Station).ThenBy(r => r.CheckType)
                .Select(r => System.Text.RegularExpressions.Regex.Replace($"{r.Station}/{r.CheckType}/{r.Status}/{r.Score}/{r.ResultJson}",
                    "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", "<id>")).ToList(); // generated ids differ per run by design
        }
        var ra = await Results(control, a.State.Id); var rb = await Results(f, b.State.Id);
        for (var i = 0; i < Math.Min(ra.Count, rb.Count); i++) Assert.True(ra[i] == rb[i], $"result {i}: {ra[i]} <> {rb[i]}");
        Assert.Equal(ra.Count, rb.Count);
    }
}

file sealed class UnpurgedFactory : KycApiFactory
{
    protected override bool PurgeOnDecision => false;
}

/// <summary>The per-type concurrency cap is enforced when tasks are claimed, so a backlog can never exceed it. Coordinator off: the test drives claims.</summary>
public class ShadowConcurrencyCapTests(KycApiFactory f) : IClassFixture<KycApiFactory>
{
    [Fact]
    public async Task At_most_MaxConcurrentTasks_shadow_tasks_run_at_once_and_other_types_are_unaffected()
    {
        using var s = f.Services.CreateScope();
        var store = s.ServiceProvider.GetRequiredService<ITaskStore>();
        var core = f.Services.GetRequiredService<TaskWorkerCore>();
        Assert.Equal(1, f.Services.GetRequiredService<IOptions<ShadowImageQualityOptions>>().Value.MaxConcurrentTasks);

        foreach (var i in Enumerable.Range(0, 3))
            await store.SubmitAsync(new SubmitTaskRequest(TaskTypes.DocumentImageQualityShadow, $"cap-{i}-{Guid.NewGuid():N}", null, $"shadowq:{Guid.NewGuid()}", IsRequired: false), default);
        foreach (var i in Enumerable.Range(0, 2))
            await store.SubmitAsync(new SubmitTaskRequest(TaskTypes.Diagnostic, $"diag-{i}-{Guid.NewGuid():N}", null, "diag:ok"), default);

        var first = await core.ClaimAsync("cap-worker", 8, default);
        Assert.Equal(1, first.Count(c => c.TaskType == TaskTypes.DocumentImageQualityShadow));
        Assert.Equal(2, first.Count(c => c.TaskType == TaskTypes.Diagnostic)); // other types are not held back by the cap

        var second = await core.ClaimAsync("cap-worker", 8, default);
        Assert.DoesNotContain(second, c => c.TaskType == TaskTypes.DocumentImageQualityShadow); // one is still running

        var running = first.Single(c => c.TaskType == TaskTypes.DocumentImageQualityShadow);
        await store.CompleteAsync(running.Id, "cap-worker", running.FenceToken, "x:y", false, default);
        var third = await core.ClaimAsync("cap-worker", 8, default);
        Assert.Equal(1, third.Count(c => c.TaskType == TaskTypes.DocumentImageQualityShadow)); // the next one starts once a slot is free
    }
}
