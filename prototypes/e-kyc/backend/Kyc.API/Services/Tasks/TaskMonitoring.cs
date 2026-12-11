using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services.Tasks;

public interface ITaskMonitoringService
{
    Task<TaskSummaryDto> GetSummaryAsync(CancellationToken ct);
    Task<PagedResult<TaskDto>> ListAsync(WorkTaskStatus? status, string? taskType, Guid? sessionId, int page, int pageSize, CancellationToken ct);
    Task<TaskDto> GetAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<TaskAttemptDto>> GetAttemptsAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<TaskEventDto>> GetEventsAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<TaskDto>> GetForSessionAsync(Guid sessionId, CancellationToken ct);
    Task<TaskOperationDto> GetOperationAsync(Guid id, CancellationToken ct);
}

public sealed class TaskMonitoringService(KycDbContext db, IOptions<TaskOptions> options, TimeProvider clock) : ITaskMonitoringService
{
    public async Task<TaskSummaryDto> GetSummaryAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var counts = await db.WorkTasks.AsNoTracking().GroupBy(t => new { t.TaskType, t.Status })
            .Select(g => new { g.Key.TaskType, g.Key.Status, N = g.Count(), MaxAttempt = g.Max(x => x.AttemptNumber) }).ToListAsync(ct);
        int Count(WorkTaskStatus s) => counts.Where(c => c.Status == s).Sum(c => c.N);

        var oldest = await db.WorkTasks.AsNoTracking().Where(t => t.Status == WorkTaskStatus.QUEUED)
            .OrderBy(t => t.ScheduledAt).Select(t => (DateTimeOffset?)t.ScheduledAt).FirstOrDefaultAsync(ct);
        var expired = await db.WorkTasks.CountAsync(t => t.Status == WorkTaskStatus.RUNNING && t.LeaseExpiresAt != null && t.LeaseExpiresAt <= now, ct);
        var outbox = await db.TaskOutbox.CountAsync(m => m.DispatchedAt == null, ct);

        var durations = await (from a in db.WorkTaskAttempts.AsNoTracking()
                               join t in db.WorkTasks.AsNoTracking() on a.TaskId equals t.Id
                               where a.Outcome == "COMPLETED" && a.DurationMs != null
                               group a by t.TaskType into g
                               select new { TaskType = g.Key, Avg = g.Average(x => (double)x.DurationMs!), Max = g.Max(x => x.DurationMs) }).ToListAsync(ct);

        var byType = counts.GroupBy(c => c.TaskType).Select(g =>
        {
            int N(WorkTaskStatus s) => g.Where(c => c.Status == s).Sum(c => c.N);
            var d = durations.FirstOrDefault(x => x.TaskType == g.Key);
            return new TaskTypeSummaryDto(g.Key, g.Sum(c => c.N), N(WorkTaskStatus.QUEUED), N(WorkTaskStatus.RUNNING), N(WorkTaskStatus.COMPLETED),
                N(WorkTaskStatus.FAILED), N(WorkTaskStatus.RETRY_PENDING), N(WorkTaskStatus.TIMED_OUT), N(WorkTaskStatus.CANCELLED),
                d?.Avg, d?.Max, g.Max(c => c.MaxAttempt));
        }).OrderBy(x => x.TaskType).ToList();

        var stale = TimeSpan.FromSeconds(options.Value.WorkerStaleAfterSeconds);
        var workers = (await db.TaskWorkers.AsNoTracking().OrderByDescending(w => w.LastHeartbeatAt).Take(20).ToListAsync(ct))
            .Select(w => new TaskWorkerDto(w.WorkerId, w.HostName, w.StartedAt, w.LastHeartbeatAt, w.StoppedAt, w.MaxConcurrency, w.RunningTasks,
                w.StoppedAt is null && now - w.LastHeartbeatAt <= stale)).ToList();

        return new TaskSummaryDto(counts.Sum(c => c.N), Count(WorkTaskStatus.QUEUED), Count(WorkTaskStatus.RUNNING), Count(WorkTaskStatus.COMPLETED),
            Count(WorkTaskStatus.FAILED), Count(WorkTaskStatus.RETRY_PENDING), Count(WorkTaskStatus.TIMED_OUT), Count(WorkTaskStatus.CANCELLED),
            oldest, oldest is null ? null : Math.Max(0, (now - oldest.Value).TotalSeconds), expired, outbox, byType, workers);
    }

    public async Task<PagedResult<TaskDto>> ListAsync(WorkTaskStatus? status, string? taskType, Guid? sessionId, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var q = db.WorkTasks.AsNoTracking().Include(t => t.Dependencies).AsQueryable();
        if (status is { } s) q = q.Where(t => t.Status == s);
        if (!string.IsNullOrWhiteSpace(taskType)) q = q.Where(t => t.TaskType == taskType);
        if (sessionId is { } sid) q = q.Where(t => t.KycSessionId == sid);
        var total = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(t => t.CreatedAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new PagedResult<TaskDto>(rows.Select(ToDto).ToList(), page, pageSize, total);
    }

    public async Task<TaskDto> GetAsync(Guid id, CancellationToken ct) =>
        ToDto(await db.WorkTasks.AsNoTracking().Include(t => t.Dependencies).FirstOrDefaultAsync(t => t.Id == id, ct)
              ?? throw new KeyNotFoundException("Task not found."));

    public async Task<IReadOnlyList<TaskAttemptDto>> GetAttemptsAsync(Guid id, CancellationToken ct)
    {
        await EnsureExistsAsync(id, ct);
        return await db.WorkTaskAttempts.AsNoTracking().Where(a => a.TaskId == id).OrderBy(a => a.AttemptNumber)
            .Select(a => new TaskAttemptDto(a.AttemptNumber, a.WorkerId, a.FenceToken, a.StartedAt, a.EndedAt, a.Outcome, a.ErrorCode, a.DurationMs)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<TaskEventDto>> GetEventsAsync(Guid id, CancellationToken ct)
    {
        await EnsureExistsAsync(id, ct);
        return await db.WorkTaskEvents.AsNoTracking().Where(e => e.TaskId == id).OrderBy(e => e.Id)
            .Select(e => new TaskEventDto(e.Id, e.EventType, e.FromStatus, e.ToStatus, e.WorkerId, e.AttemptNumber, e.Code, e.OccurredAt)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<TaskDto>> GetForSessionAsync(Guid sessionId, CancellationToken ct) =>
        (await db.WorkTasks.AsNoTracking().Include(t => t.Dependencies).Where(t => t.KycSessionId == sessionId).OrderBy(t => t.CreatedAt).ToListAsync(ct))
        .Select(ToDto).ToList();

    public async Task<TaskOperationDto> GetOperationAsync(Guid id, CancellationToken ct)
    {
        var op = await db.TaskOperations.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, ct) ?? throw new KeyNotFoundException("Operation not found.");
        var tasks = await db.WorkTasks.AsNoTracking().Include(t => t.Dependencies).Where(t => t.OperationId == id).OrderBy(t => t.CreatedAt).ToListAsync(ct);
        return new TaskOperationDto(op.Id, op.KycSessionId, op.OperationType, op.Outcome, op.CreatedAt, op.CompletedAt, tasks.Select(ToDto).ToList());
    }

    private async Task EnsureExistsAsync(Guid id, CancellationToken ct)
    {
        if (!await db.WorkTasks.AnyAsync(t => t.Id == id, ct)) throw new KeyNotFoundException("Task not found.");
    }

    private static TaskDto ToDto(WorkTask t) => new(t.Id, t.KycSessionId, t.OperationId, t.TaskType, t.Status, t.Priority, t.IsRequired,
        t.AttemptNumber, t.MaxAttempts, t.CreatedAt, t.ScheduledAt, t.StartedAt, t.CompletedAt, t.LastHeartbeatAt, t.LeaseExpiresAt, t.TimeoutAt,
        t.WorkerId, t.ErrorCode, t.SafeErrorDescription, t.CorrelationId, t.WorkflowVersion, t.ReviewRequired, t.PayloadReference, t.ResultReference,
        t.Dependencies.Select(d => new TaskDependencyDto(d.DependsOnTaskId, d.IsRequired)).ToList());
}
