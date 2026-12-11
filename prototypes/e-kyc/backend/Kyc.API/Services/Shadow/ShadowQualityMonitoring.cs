using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Services.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services.Shadow;

public sealed record DurationStats(int Samples, double? AverageMs, double? P50Ms, double? P95Ms, double? P99Ms, double? MaxMs);

public sealed record ShadowQualitySummaryDto(
    bool Enabled, int MaxConcurrentTasks, int MaxQueuedTasks, int SubmissionRateLimit,
    Dictionary<string, int> TasksByStatus, int TasksRetried, int QueueDepth,
    Dictionary<string, int> ComparisonsByStatus, int ComparisonsPending,
    DurationStats BaselineDuration, DurationStats ShadowDuration, DurationStats QueueDelay, DurationStats TimeToComparison,
    ShadowMetricsSnapshot ProcessCounters, int SampleWindow, string Note);

public sealed record ImageQualityComparisonDto(
    Guid Id, Guid SessionId, Guid EvidenceId, string EvidenceSha256, string Status, string? StatusCode, Guid? ShadowTaskId,
    string ImplementationVersion, string ConfigVersion, string? ShadowImplementationVersion, string? ShadowConfigVersion,
    ImageQualityResultV1? Baseline, ImageQualityResultV1? Shadow, IReadOnlyList<FieldDifference> Differences,
    int BaselineDurationMs, int? ShadowDurationMs, int? QueueDelayMs, DateTimeOffset CreatedAt, DateTimeOffset? ComparedAt);

public interface IShadowQualityMonitoring
{
    Task<ShadowQualitySummaryDto> GetSummaryAsync(CancellationToken ct);
    Task<PagedResult<ImageQualityComparisonDto>> ListAsync(ComparisonStatus? status, Guid? sessionId, int page, int pageSize, CancellationToken ct);
    Task<ImageQualityComparisonDto> GetAsync(Guid id, CancellationToken ct);
}

/// <summary>Read-only operator view. Exposes structured numbers and hashes only: no image, no OCR text, no identifier, no stack trace.</summary>
public sealed class ShadowQualityMonitoring(KycDbContext db, IOptions<ShadowImageQualityOptions> options, ShadowQualityMetrics metrics) : IShadowQualityMonitoring
{
    private const int Window = 1000;

    public static DurationStats Stats(IReadOnlyCollection<double> v)
    {
        if (v.Count == 0) return new(0, null, null, null, null, null);
        var s = v.OrderBy(x => x).ToArray();
        double P(double p) => Math.Round(s[Math.Min(s.Length - 1, (int)Math.Ceiling(p * s.Length) - 1)], 1);
        return new(s.Length, Math.Round(s.Average(), 1), P(.5), P(.95), P(.99), Math.Round(s[^1], 1));
    }

    public async Task<ShadowQualitySummaryDto> GetSummaryAsync(CancellationToken ct)
    {
        var o = options.Value;
        var tasks = await db.WorkTasks.AsNoTracking().Where(t => t.TaskType == TaskTypes.DocumentImageQualityShadow)
            .GroupBy(t => t.Status).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
        var retried = await db.WorkTasks.AsNoTracking().CountAsync(t => t.TaskType == TaskTypes.DocumentImageQualityShadow && t.AttemptNumber > 1, ct);
        var comparisons = await db.ImageQualityComparisons.AsNoTracking().GroupBy(c => c.Status).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
        var recent = await db.ImageQualityComparisons.AsNoTracking().OrderByDescending(c => c.CreatedAt).Take(Window)
            .Select(c => new { c.BaselineDurationMs, c.ShadowDurationMs, c.QueueDelayMs, c.CreatedAt, c.ComparedAt, c.Status }).ToListAsync(ct);

        var byTask = tasks.ToDictionary(x => x.Key.ToString(), x => x.N);
        var depth = tasks.Where(x => x.Key is WorkTaskStatus.QUEUED or WorkTaskStatus.RETRY_PENDING or WorkTaskStatus.RUNNING).Sum(x => x.N);
        var byStatus = comparisons.ToDictionary(x => x.Key.ToString(), x => x.N);
        return new(o.Enabled, o.MaxConcurrentTasks, o.MaxQueuedTasks, o.SubmissionRateLimit, byTask, retried, depth,
            byStatus, byStatus.GetValueOrDefault(nameof(ComparisonStatus.PENDING)),
            Stats(recent.Select(r => (double)r.BaselineDurationMs).ToList()),
            Stats(recent.Where(r => r.ShadowDurationMs is not null).Select(r => (double)r.ShadowDurationMs!.Value).ToList()),
            Stats(recent.Where(r => r.QueueDelayMs is not null).Select(r => (double)r.QueueDelayMs!.Value).ToList()),
            Stats(recent.Where(r => r.ComparedAt is not null && r.Status != ComparisonStatus.PENDING).Select(r => (r.ComparedAt!.Value - r.CreatedAt).TotalMilliseconds).ToList()),
            metrics.Snapshot(), recent.Count,
            "Measurement only. A mismatch is not a KYC failure and nothing here changes an applicant, station or decision. Durations cover the most recent comparisons; process counters reset on restart.");
    }

    public async Task<PagedResult<ImageQualityComparisonDto>> ListAsync(ComparisonStatus? status, Guid? sessionId, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var q = db.ImageQualityComparisons.AsNoTracking().AsQueryable();
        if (status is { } s) q = q.Where(c => c.Status == s);
        if (sessionId is { } sid) q = q.Where(c => c.KycSessionId == sid);
        var total = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(c => c.CreatedAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new(rows.Select(ToDto).ToList(), page, pageSize, total);
    }

    public async Task<ImageQualityComparisonDto> GetAsync(Guid id, CancellationToken ct) =>
        ToDto(await db.ImageQualityComparisons.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct) ?? throw new KeyNotFoundException("Comparison not found."));

    private static ImageQualityComparisonDto ToDto(ImageQualityComparison c) => new(
        c.Id, c.KycSessionId, c.EvidenceId, c.EvidenceSha256, c.Status.ToString(), c.StatusCode, c.ShadowTaskId,
        c.ImplementationVersion, c.ConfigVersion, c.ShadowImplementationVersion, c.ShadowConfigVersion,
        ImageQualityResultV1.Parse(c.BaselineJson), ImageQualityResultV1.Parse(c.ShadowJson),
        c.DifferencesJson is null ? [] : System.Text.Json.JsonSerializer.Deserialize<List<FieldDifference>>(c.DifferencesJson, ImageQualityResultV1.Json) ?? [],
        c.BaselineDurationMs, c.ShadowDurationMs, c.QueueDelayMs, c.CreatedAt, c.ComparedAt);
}
