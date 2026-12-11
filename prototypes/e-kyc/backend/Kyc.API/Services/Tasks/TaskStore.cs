using System.Text.Json;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services.Tasks;

/// <summary>
/// Durable task state. Every change goes through <see cref="TaskStateMachine"/>, runs in a transaction together with
/// its history row and outbox message, and is guarded by a rowversion so two writers cannot both win.
/// Time always comes from the injected <see cref="TimeProvider"/> (never from SQL), so tests control it.
/// </summary>
public interface ITaskStore
{
    Task<SubmitTaskResult> SubmitAsync(SubmitTaskRequest request, CancellationToken ct);
    Task<SubmitOperationResult> SubmitOperationAsync(OperationSpec spec, CancellationToken ct);
    Task<IReadOnlyList<ClaimedTask>> ClaimAsync(string workerId, int max, IReadOnlyCollection<string> taskTypes, CancellationToken ct);
    Task<bool> HeartbeatAsync(Guid taskId, string workerId, long fenceToken, CancellationToken ct);
    Task<CompletionResult> CompleteAsync(Guid taskId, string workerId, long fenceToken, string? resultReference, bool reviewRequired, CancellationToken ct);
    Task<FailureResult> FailAsync(Guid taskId, string workerId, long fenceToken, string errorCode, string? safeDescription, bool retryable, CancellationToken ct);
    Task<FailureResult> TimeOutAsync(Guid taskId, string workerId, long fenceToken, CancellationToken ct);
    Task<bool> ReleaseAsync(Guid taskId, string workerId, long fenceToken, CancellationToken ct);
    Task<bool> CancelAsync(Guid taskId, string reasonCode, CancellationToken ct);
    Task<RecoverySummary> RecoverAsync(int batch, CancellationToken ct);
    Task<IReadOnlyList<TaskOutboxMessage>> ReadPendingOutboxAsync(int batch, CancellationToken ct);
    Task MarkOutboxDispatchedAsync(IReadOnlyCollection<long> ids, CancellationToken ct);
    Task RecordOutboxFailureAsync(long id, CancellationToken ct);
    Task RegisterWorkerAsync(string workerId, int maxConcurrency, CancellationToken ct);
    Task WorkerHeartbeatAsync(string workerId, int running, CancellationToken ct);
    Task WorkerStoppedAsync(string workerId, CancellationToken ct);
}

public sealed class SqlTaskStore(KycDbContext db, IOptions<TaskOptions> options, TimeProvider clock, ILogger<SqlTaskStore> logger) : ITaskStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int ConcurrencyRetries = 6;
    private TaskOptions O => options.Value;

    // plumbing
    private async Task<T> InTransactionAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            for (var attempt = 1; ; attempt++)
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                try
                {
                    var result = await work();
                    await tx.CommitAsync(ct);
                    return result;
                }
                catch (DbUpdateConcurrencyException) when (attempt < ConcurrencyRetries)
                {
                    // Another writer changed the row first: roll back, reload and re-evaluate against the new state.
                    await tx.RollbackAsync(ct);
                }
            }
        });
    }

    private void Event(WorkTask t, string type, WorkTaskStatus? from, WorkTaskStatus? to, DateTimeOffset now, string? code = null) =>
        db.WorkTaskEvents.Add(new WorkTaskEvent
        {
            TaskId = t.Id, EventType = type, FromStatus = from, ToStatus = to, WorkerId = t.WorkerId,
            AttemptNumber = t.AttemptNumber, Code = code, OccurredAt = now,
        });

    private void Progress(WorkTask t, DateTimeOffset now)
    {
        var p = new TaskProgressEvent(t.KycSessionId, t.Id, TaskTypes.Label(t.TaskType), TaskProgress.ApplicantStatus(t.Status), now,
            t.Status is WorkTaskStatus.FAILED or WorkTaskStatus.TIMED_OUT);
        db.TaskOutbox.Add(new TaskOutboxMessage
        {
            TaskId = t.Id, KycSessionId = t.KycSessionId, MessageType = "TASK_PROGRESS",
            PayloadJson = JsonSerializer.Serialize(p, Json), CreatedAt = now,
        });
    }

    /// <summary>Moves a task through the state machine and records the change. Callers set the other fields.</summary>
    private void Move(WorkTask t, WorkTaskStatus to, DateTimeOffset now, string eventType, string? code = null)
    {
        var from = t.Status;
        TaskStateMachine.EnsureTransition(from, to);
        t.Status = to;
        Event(t, eventType, from, to, now, code);
        Progress(t, now);
    }

    private async Task CloseAttemptAsync(WorkTask t, string outcome, string? code, DateTimeOffset now, CancellationToken ct)
    {
        var attempt = await db.WorkTaskAttempts.FirstOrDefaultAsync(a => a.TaskId == t.Id && a.AttemptNumber == t.AttemptNumber && a.EndedAt == null, ct);
        if (attempt is null) return;
        attempt.EndedAt = now;
        attempt.Outcome = outcome;
        attempt.ErrorCode = code;
        attempt.DurationMs = (long)(now - attempt.StartedAt).TotalMilliseconds;
    }

    private async Task RefreshOperationAsync(Guid? operationId, DateTimeOffset now, CancellationToken ct)
    {
        if (operationId is not { } id) return;
        await db.SaveChangesAsync(ct); // make the child change visible to the query below
        var op = await db.TaskOperations.FirstOrDefaultAsync(o => o.Id == id, ct);
        if (op is null) return;
        var children = await db.WorkTasks.Where(t => t.OperationId == id)
            .Select(t => new ChildState(t.Status, t.IsRequired, t.ReviewRequired)).ToListAsync(ct);
        var outcome = OperationEvaluator.Evaluate(children);
        if (outcome == op.Outcome) return;
        op.Outcome = outcome;
        op.CompletedAt = OperationEvaluator.IsFinal(outcome) ? now : null;
        logger.LogInformation("Task operation {OperationId} is now {Outcome}", id, outcome);
    }

    private static bool IsOwner(WorkTask t, string workerId, long fence) =>
        t.Status == WorkTaskStatus.RUNNING && t.WorkerId == workerId && t.FenceToken == fence;

    // submit
    public async Task<SubmitTaskResult> SubmitAsync(SubmitTaskRequest r, CancellationToken ct)
    {
        Validate(r);
        var existing = await db.WorkTasks.AsNoTracking().FirstOrDefaultAsync(t => t.IdempotencyKey == r.IdempotencyKey, ct);
        if (existing is not null) return SameRequest(existing, r) ? new(existing.Id, false) : throw new IdempotencyConflictException(r.IdempotencyKey);

        try
        {
            return await InTransactionAsync(async () =>
            {
                var now = clock.GetUtcNow();
                var depIds = (r.DependsOn ?? []).Select(d => d.TaskId).Distinct().ToList();
                if (depIds.Count > 0)
                {
                    var found = await db.WorkTasks.CountAsync(t => depIds.Contains(t.Id), ct);
                    if (found != depIds.Count) throw new TaskSubmissionException("A dependency task does not exist.");
                }
                var task = NewTask(r, Guid.NewGuid(), null, now);
                foreach (var d in r.DependsOn ?? [])
                    task.Dependencies.Add(new WorkTaskDependency { TaskId = task.Id, DependsOnTaskId = d.TaskId, IsRequired = d.IsRequired });
                db.WorkTasks.Add(task);
                Event(task, "SUBMITTED", null, WorkTaskStatus.QUEUED, now);
                Progress(task, now);
                await db.SaveChangesAsync(ct);
                return new SubmitTaskResult(task.Id, true);
            }, ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Lost a race with a concurrent submission of the same key: return the winner.
            db.ChangeTracker.Clear();
            var winner = await db.WorkTasks.AsNoTracking().FirstAsync(t => t.IdempotencyKey == r.IdempotencyKey, ct);
            return SameRequest(winner, r) ? new(winner.Id, false) : throw new IdempotencyConflictException(r.IdempotencyKey);
        }
    }

    public async Task<SubmitOperationResult> SubmitOperationAsync(OperationSpec spec, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(spec.IdempotencyKey) || spec.IdempotencyKey.Length > 100) throw new TaskSubmissionException("Invalid operation idempotency key.");
        var names = spec.Children.Select(c => c.Name).ToList();
        if (names.Count == 0 || names.Distinct().Count() != names.Count) throw new TaskSubmissionException("Operation children must have unique names.");
        foreach (var c in spec.Children)
            foreach (var d in c.DependsOn ?? [])
                if (!names.Contains(d.Name) || d.Name == c.Name) throw new TaskSubmissionException("A child depends on an unknown task or on itself.");
        if (HasCycle(spec.Children)) throw new TaskSubmissionException("Operation dependencies contain a cycle.");

        var existing = await db.TaskOperations.AsNoTracking().FirstOrDefaultAsync(o => o.IdempotencyKey == spec.IdempotencyKey, ct);
        if (existing is not null) return await ExistingOperationAsync(existing, spec, ct);

        try
        {
            return await InTransactionAsync(async () =>
            {
                var now = clock.GetUtcNow();
                var correlation = spec.CorrelationId ?? Guid.NewGuid().ToString("N");
                var op = new TaskOperation
                {
                    Id = Guid.NewGuid(), KycSessionId = spec.SessionId, OperationType = spec.OperationType,
                    IdempotencyKey = spec.IdempotencyKey, CorrelationId = correlation,
                };
                db.TaskOperations.Add(op);
                var ids = spec.Children.ToDictionary(c => c.Name, _ => Guid.NewGuid());
                foreach (var c in spec.Children)
                {
                    var req = new SubmitTaskRequest(c.TaskType, $"{spec.IdempotencyKey}:{c.Name}", spec.SessionId, c.PayloadReference,
                        c.Priority, c.IsRequired, null, null, null, null, correlation, spec.WorkflowVersion);
                    Validate(req);
                    var task = NewTask(req, ids[c.Name], op.Id, now);
                    foreach (var d in c.DependsOn ?? [])
                        task.Dependencies.Add(new WorkTaskDependency { TaskId = task.Id, DependsOnTaskId = ids[d.Name], IsRequired = d.IsRequired });
                    db.WorkTasks.Add(task);
                    Event(task, "SUBMITTED", null, WorkTaskStatus.QUEUED, now);
                    Progress(task, now);
                }
                await db.SaveChangesAsync(ct);
                return new SubmitOperationResult(op.Id, true, ids);
            }, ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            db.ChangeTracker.Clear();
            var winner = await db.TaskOperations.AsNoTracking().FirstAsync(o => o.IdempotencyKey == spec.IdempotencyKey, ct);
            return await ExistingOperationAsync(winner, spec, ct);
        }
    }

    private async Task<SubmitOperationResult> ExistingOperationAsync(TaskOperation op, OperationSpec spec, CancellationToken ct)
    {
        var tasks = await db.WorkTasks.AsNoTracking().Where(t => t.OperationId == op.Id).ToListAsync(ct);
        var map = new Dictionary<string, Guid>();
        foreach (var c in spec.Children)
        {
            var t = tasks.FirstOrDefault(x => x.IdempotencyKey == $"{spec.IdempotencyKey}:{c.Name}");
            if (t is null || t.TaskType != c.TaskType || t.PayloadReference != c.PayloadReference) throw new IdempotencyConflictException(spec.IdempotencyKey);
            map[c.Name] = t.Id;
        }
        return new SubmitOperationResult(op.Id, false, map);
    }

    private WorkTask NewTask(SubmitTaskRequest r, Guid id, Guid? operationId, DateTimeOffset now) => new()
    {
        Id = id, KycSessionId = r.SessionId, OperationId = operationId, TaskType = r.TaskType, IdempotencyKey = r.IdempotencyKey,
        PayloadReference = r.PayloadReference, Priority = r.Priority, IsRequired = r.IsRequired,
        MaxAttempts = r.MaxAttempts ?? O.MaxAttempts, TimeoutSeconds = r.TimeoutSeconds ?? O.TaskTimeoutSeconds,
        ScheduledAt = r.ScheduledAt ?? now, CorrelationId = r.CorrelationId ?? Guid.NewGuid().ToString("N"),
        WorkflowVersion = r.WorkflowVersion, Status = WorkTaskStatus.QUEUED,
    };

    private static void Validate(SubmitTaskRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.TaskType) || r.TaskType.Length > 64) throw new TaskSubmissionException("Invalid task type.");
        if (string.IsNullOrWhiteSpace(r.IdempotencyKey) || r.IdempotencyKey.Length > 128) throw new TaskSubmissionException("Invalid idempotency key.");
        if (!TaskReference.IsValid(r.PayloadReference)) throw new TaskSubmissionException("PayloadReference must be an opaque reference such as 'evidence:<id>'.");
        if (r.MaxAttempts is < 1 or > 20) throw new TaskSubmissionException("MaxAttempts must be 1-20.");
        if (r.TimeoutSeconds is < 1) throw new TaskSubmissionException("TimeoutSeconds must be positive.");
    }

    private static bool SameRequest(WorkTask t, SubmitTaskRequest r) =>
        t.TaskType == r.TaskType && t.PayloadReference == r.PayloadReference && t.KycSessionId == r.SessionId;

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is SqlException { Number: 2601 or 2627 };

    private static bool HasCycle(IReadOnlyList<OperationChildSpec> children)
    {
        var remaining = children.ToDictionary(c => c.Name, c => (c.DependsOn ?? []).Select(d => d.Name).ToHashSet());
        while (remaining.Count > 0)
        {
            var ready = remaining.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key).ToList();
            if (ready.Count == 0) return true;
            foreach (var n in ready) remaining.Remove(n);
            foreach (var deps in remaining.Values) deps.ExceptWith(ready);
        }
        return false;
    }

    // claim
    public sealed record ClaimRow(Guid Id, string TaskType, Guid? KycSessionId, string? PayloadReference, string CorrelationId,
        int AttemptNumber, long FenceToken, int TimeoutSeconds, DateTimeOffset LeaseExpiresAt);

    public async Task<IReadOnlyList<ClaimedTask>> ClaimAsync(string workerId, int max, IReadOnlyCollection<string> taskTypes, CancellationToken ct)
    {
        if (max <= 0 || taskTypes.Count == 0) return [];
        return await InTransactionAsync<IReadOnlyList<ClaimedTask>>(async () =>
        {
            var now = clock.GetUtcNow();
            var typeParams = taskTypes.Select((t, i) => new SqlParameter($"@type{i}", t)).ToList();
            var typeList = string.Join(",", typeParams.Select(p => p.ParameterName));
            // READPAST + UPDLOCK: concurrent claimers skip rows another claimer holds instead of waiting or double-claiming.
            // A task is eligible when every REQUIRED dependency is COMPLETED and every OPTIONAL one has finished.
            var sql = $@"
WITH due AS (
    SELECT TOP (@take) t.*
    FROM WorkTasks t WITH (UPDLOCK, READPAST, ROWLOCK)
    WHERE t.Status = 'QUEUED' AND t.ScheduledAt <= @now AND t.TaskType IN ({typeList})
      AND NOT EXISTS (
          SELECT 1 FROM WorkTaskDependencies d JOIN WorkTasks p ON p.Id = d.DependsOnTaskId
          WHERE d.TaskId = t.Id
            AND ((d.IsRequired = 1 AND p.Status <> 'COMPLETED')
              OR (d.IsRequired = 0 AND p.Status IN ('QUEUED','RUNNING','RETRY_PENDING'))))
    ORDER BY t.Priority DESC, t.ScheduledAt, t.CreatedAt)
UPDATE due SET Status = 'RUNNING', WorkerId = @worker, FenceToken = FenceToken + 1, AttemptNumber = AttemptNumber + 1,
    StartedAt = @now, LastHeartbeatAt = @now, LeaseExpiresAt = DATEADD(second, @lease, @now),
    TimeoutAt = DATEADD(second, TimeoutSeconds, @now), UpdatedAt = @now, ErrorCode = NULL, SafeErrorDescription = NULL
OUTPUT inserted.Id, inserted.TaskType, inserted.KycSessionId, inserted.PayloadReference, inserted.CorrelationId,
       inserted.AttemptNumber, inserted.FenceToken, inserted.TimeoutSeconds, inserted.LeaseExpiresAt;";
            var parameters = new List<SqlParameter>
            {
                new("@take", max), new("@now", now), new("@worker", workerId), new("@lease", O.LeaseSeconds),
            };
            parameters.AddRange(typeParams);
            var rows = await db.Database.SqlQueryRaw<ClaimRow>(sql, parameters.Cast<object>().ToArray()).ToListAsync(ct);

            foreach (var row in rows)
            {
                db.WorkTaskAttempts.Add(new WorkTaskAttempt
                {
                    Id = Guid.NewGuid(), TaskId = row.Id, AttemptNumber = row.AttemptNumber, WorkerId = workerId,
                    FenceToken = row.FenceToken, StartedAt = now,
                });
                db.WorkTaskEvents.Add(new WorkTaskEvent
                {
                    TaskId = row.Id, EventType = "CLAIMED", FromStatus = WorkTaskStatus.QUEUED, ToStatus = WorkTaskStatus.RUNNING,
                    WorkerId = workerId, AttemptNumber = row.AttemptNumber, OccurredAt = now,
                });
                db.TaskOutbox.Add(new TaskOutboxMessage
                {
                    TaskId = row.Id, KycSessionId = row.KycSessionId, MessageType = "TASK_PROGRESS", CreatedAt = now,
                    PayloadJson = JsonSerializer.Serialize(new TaskProgressEvent(row.KycSessionId, row.Id, TaskTypes.Label(row.TaskType),
                        TaskProgress.ApplicantStatus(WorkTaskStatus.RUNNING), now, false), Json),
                });
            }
            await db.SaveChangesAsync(ct);
            return rows.Select(r => new ClaimedTask(r.Id, r.TaskType, r.KycSessionId, r.PayloadReference, r.CorrelationId,
                r.AttemptNumber, r.FenceToken, r.TimeoutSeconds, r.LeaseExpiresAt)).ToList();
        }, ct);
    }

    // heartbeat / completion
    public async Task<bool> HeartbeatAsync(Guid taskId, string workerId, long fenceToken, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var lease = now.AddSeconds(O.LeaseSeconds);
        var rows = await db.WorkTasks
            .Where(t => t.Id == taskId && t.Status == WorkTaskStatus.RUNNING && t.WorkerId == workerId && t.FenceToken == fenceToken)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.LastHeartbeatAt, now).SetProperty(t => t.LeaseExpiresAt, lease), ct);
        return rows == 1;
    }

    public Task<CompletionResult> CompleteAsync(Guid taskId, string workerId, long fenceToken, string? resultReference, bool reviewRequired, CancellationToken ct)
    {
        if (!TaskReference.IsValid(resultReference)) throw new TaskSubmissionException("ResultReference must be an opaque reference.");
        return InTransactionAsync(async () =>
        {
            var now = clock.GetUtcNow();
            var t = await db.WorkTasks.FirstOrDefaultAsync(x => x.Id == taskId, ct);
            if (t is null) return CompletionResult.NotFound;

            if (t.Status == WorkTaskStatus.COMPLETED)
            {
                // Duplicate delivery of the same result is a no-op; a different result never overwrites the first one.
                var same = t.ResultReference == resultReference && t.ReviewRequired == reviewRequired;
                Event(t, same ? "DUPLICATE_COMPLETION_IGNORED" : "CONFLICTING_RESULT_REJECTED", t.Status, t.Status, now);
                await db.SaveChangesAsync(ct);
                return same ? CompletionResult.AlreadyCompleted : CompletionResult.RejectedConflict;
            }
            if (!IsOwner(t, workerId, fenceToken))
            {
                Event(t, "LATE_RESULT_REJECTED", t.Status, t.Status, now, "STALE_WORKER");
                await db.SaveChangesAsync(ct);
                return CompletionResult.RejectedStale;
            }

            Move(t, WorkTaskStatus.COMPLETED, now, "COMPLETED");
            t.ResultReference = resultReference;
            t.ReviewRequired = reviewRequired;
            t.CompletedAt = now;
            t.LeaseExpiresAt = null;
            t.TimeoutAt = null;
            await CloseAttemptAsync(t, "COMPLETED", null, now, ct);
            await RefreshOperationAsync(t.OperationId, now, ct);
            await db.SaveChangesAsync(ct);
            return CompletionResult.Completed;
        }, ct);
    }

    public Task<FailureResult> FailAsync(Guid taskId, string workerId, long fenceToken, string errorCode, string? safeDescription, bool retryable, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var now = clock.GetUtcNow();
            var t = await db.WorkTasks.FirstOrDefaultAsync(x => x.Id == taskId, ct);
            if (t is null) return FailureResult.NotFound;
            if (!IsOwner(t, workerId, fenceToken))
            {
                Event(t, "LATE_RESULT_REJECTED", t.Status, t.Status, now, "STALE_WORKER");
                await db.SaveChangesAsync(ct);
                return FailureResult.RejectedStale;
            }
            var result = ApplyFailure(t, errorCode, Truncate(safeDescription, 256), retryable, now);
            await CloseAttemptAsync(t, result == FailureResult.RetryScheduled ? "RETRYABLE_FAILURE" : "FAILED", errorCode, now, ct);
            await RefreshOperationAsync(t.OperationId, now, ct);
            await db.SaveChangesAsync(ct);
            return result;
        }, ct);

    private FailureResult ApplyFailure(WorkTask t, string code, string? description, bool retryable, DateTimeOffset now)
    {
        t.ErrorCode = Truncate(code, 64);
        t.SafeErrorDescription = description;
        t.LeaseExpiresAt = null;
        t.TimeoutAt = null;
        if (retryable && t.AttemptNumber < t.MaxAttempts)
        {
            Move(t, WorkTaskStatus.RETRY_PENDING, now, "RETRY_SCHEDULED", code);
            t.ScheduledAt = now + O.RetryDelay(t.AttemptNumber);
            return FailureResult.RetryScheduled;
        }
        Move(t, WorkTaskStatus.FAILED, now, retryable ? "RETRIES_EXHAUSTED" : "FAILED", code);
        t.CompletedAt = now;
        return FailureResult.Failed;
    }

    public Task<FailureResult> TimeOutAsync(Guid taskId, string workerId, long fenceToken, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var now = clock.GetUtcNow();
            var t = await db.WorkTasks.FirstOrDefaultAsync(x => x.Id == taskId, ct);
            if (t is null) return FailureResult.NotFound;
            if (!IsOwner(t, workerId, fenceToken)) return FailureResult.RejectedStale;
            var result = TimeOutCore(t, now);
            await CloseAttemptAsync(t, "TIMED_OUT", "TASK_TIMEOUT", now, ct);
            await RefreshOperationAsync(t.OperationId, now, ct);
            await db.SaveChangesAsync(ct);
            return result;
        }, ct);

    /// <summary>RUNNING → TIMED_OUT, then → RETRY_PENDING when attempts remain (a timeout is treated as retryable).</summary>
    private FailureResult TimeOutCore(WorkTask t, DateTimeOffset now)
    {
        t.ErrorCode = "TASK_TIMEOUT";
        t.SafeErrorDescription = "The task exceeded its time limit.";
        t.LeaseExpiresAt = null;
        t.TimeoutAt = null;
        Move(t, WorkTaskStatus.TIMED_OUT, now, "TIMED_OUT", "TASK_TIMEOUT");
        if (t.AttemptNumber < t.MaxAttempts)
        {
            Move(t, WorkTaskStatus.RETRY_PENDING, now, "RETRY_SCHEDULED", "TASK_TIMEOUT");
            t.ScheduledAt = now + O.RetryDelay(t.AttemptNumber);
            return FailureResult.RetryScheduled;
        }
        t.CompletedAt = now;
        return FailureResult.Failed;
    }

    public Task<bool> ReleaseAsync(Guid taskId, string workerId, long fenceToken, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var now = clock.GetUtcNow();
            var t = await db.WorkTasks.FirstOrDefaultAsync(x => x.Id == taskId, ct);
            if (t is null || !IsOwner(t, workerId, fenceToken)) return false;
            t.ErrorCode = "SHUTDOWN";
            Move(t, WorkTaskStatus.RETRY_PENDING, now, "RELEASED", "SHUTDOWN");
            t.ScheduledAt = now; // graceful shutdown: runnable again immediately
            t.LeaseExpiresAt = null;
            t.TimeoutAt = null;
            await CloseAttemptAsync(t, "RELEASED", "SHUTDOWN", now, ct);
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

    public Task<bool> CancelAsync(Guid taskId, string reasonCode, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var now = clock.GetUtcNow();
            var t = await db.WorkTasks.FirstOrDefaultAsync(x => x.Id == taskId, ct);
            if (t is null || !TaskStateMachine.CanTransition(t.Status, WorkTaskStatus.CANCELLED)) return false;
            var wasRunning = t.Status == WorkTaskStatus.RUNNING;
            t.ErrorCode = Truncate(reasonCode, 64);
            t.CompletedAt = now;
            t.LeaseExpiresAt = null;
            t.TimeoutAt = null;
            Move(t, WorkTaskStatus.CANCELLED, now, "CANCELLED", reasonCode);
            if (wasRunning) await CloseAttemptAsync(t, "CANCELLED", reasonCode, now, ct);
            await RefreshOperationAsync(t.OperationId, now, ct);
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

    // recovery
    public async Task<RecoverySummary> RecoverAsync(int batch, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        int leases = 0, timeouts = 0, requeued = 0, cancelled = 0;

        // The hard timeout of an attempt is not extended by heartbeats, so it is checked first.
        var timedOut = await db.WorkTasks.AsNoTracking()
            .Where(t => t.Status == WorkTaskStatus.RUNNING && t.TimeoutAt != null && t.TimeoutAt <= now)
            .OrderBy(t => t.TimeoutAt).Select(t => t.Id).Take(batch).ToListAsync(ct);
        foreach (var id in timedOut)
        {
            var done = await RecoverOneAsync(id, WorkTaskStatus.RUNNING, t => t.TimeoutAt is { } at && at <= now,
                t => { TimeOutCore(t, now); return true; }, "TIMED_OUT", "TASK_TIMEOUT", now, ct);
            if (done) timeouts++;
        }

        var expired = await db.WorkTasks.AsNoTracking()
            .Where(t => t.Status == WorkTaskStatus.RUNNING && t.LeaseExpiresAt != null && t.LeaseExpiresAt <= now)
            .OrderBy(t => t.LeaseExpiresAt).Select(t => t.Id).Take(batch).ToListAsync(ct);
        foreach (var id in expired)
        {
            var done = await RecoverOneAsync(id, WorkTaskStatus.RUNNING, t => t.LeaseExpiresAt is { } at && at <= now,
                t => { ApplyFailure(t, "LEASE_EXPIRED", "The worker stopped responding.", true, now); return true; },
                "LEASE_EXPIRED", "LEASE_EXPIRED", now, ct);
            if (done) leases++;
        }

        var retries = await db.WorkTasks.AsNoTracking()
            .Where(t => t.Status == WorkTaskStatus.RETRY_PENDING && t.ScheduledAt <= now)
            .OrderBy(t => t.ScheduledAt).Select(t => t.Id).Take(batch).ToListAsync(ct);
        foreach (var id in retries)
        {
            var done = await RecoverOneAsync(id, WorkTaskStatus.RETRY_PENDING, t => t.ScheduledAt <= now,
                t => { Move(t, WorkTaskStatus.QUEUED, now, "REQUEUED"); return true; }, null, null, now, ct);
            if (done) requeued++;
        }

        // A required dependency that can no longer complete makes its dependents unrunnable: cancel them explicitly.
        var blocked = await db.WorkTasks.AsNoTracking()
            .Where(t => t.Status == WorkTaskStatus.QUEUED && t.Dependencies.Any(d => d.IsRequired &&
                db.WorkTasks.Any(p => p.Id == d.DependsOnTaskId &&
                    (p.Status == WorkTaskStatus.FAILED || p.Status == WorkTaskStatus.CANCELLED || p.Status == WorkTaskStatus.TIMED_OUT))))
            .Select(t => t.Id).Take(batch).ToListAsync(ct);
        foreach (var id in blocked)
        {
            var done = await RecoverOneAsync(id, WorkTaskStatus.QUEUED, _ => true, t =>
            {
                t.ErrorCode = "DEPENDENCY_FAILED";
                t.SafeErrorDescription = "A required earlier task did not complete.";
                t.CompletedAt = now;
                Move(t, WorkTaskStatus.CANCELLED, now, "CANCELLED", "DEPENDENCY_FAILED");
                return true;
            }, null, null, now, ct);
            if (done) cancelled++;
        }

        var summary = new RecoverySummary(leases, timeouts, requeued, cancelled);
        if (summary.Total > 0)
            logger.LogInformation("Task recovery: {Leases} lease(s) expired, {Timeouts} timeout(s), {Requeued} retry(ies) requeued, {Cancelled} dependent(s) cancelled",
                leases, timeouts, requeued, cancelled);
        return summary;
    }

    /// <summary>Re-reads the task inside a transaction and applies the change only if it is still in the expected state and condition.</summary>
    private Task<bool> RecoverOneAsync(Guid id, WorkTaskStatus expected, Func<WorkTask, bool> stillDue, Func<WorkTask, bool> apply,
        string? attemptOutcome, string? attemptCode, DateTimeOffset now, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var t = await db.WorkTasks.FirstOrDefaultAsync(x => x.Id == id, ct);
            // Someone else already handled it, or a heartbeat / completion arrived meanwhile.
            if (t is null || t.Status != expected || !stillDue(t)) return false;
            apply(t);
            if (attemptOutcome is not null) await CloseAttemptAsync(t, attemptOutcome, attemptCode, now, ct);
            await RefreshOperationAsync(t.OperationId, now, ct);
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

    // outbox
    public async Task<IReadOnlyList<TaskOutboxMessage>> ReadPendingOutboxAsync(int batch, CancellationToken ct) =>
        await db.TaskOutbox.AsNoTracking().Where(m => m.DispatchedAt == null).OrderBy(m => m.Id).Take(batch).ToListAsync(ct);

    public async Task MarkOutboxDispatchedAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        var now = clock.GetUtcNow();
        await db.TaskOutbox.Where(m => ids.Contains(m.Id) && m.DispatchedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.DispatchedAt, now).SetProperty(m => m.DispatchAttempts, m => m.DispatchAttempts + 1), ct);
    }

    public async Task RecordOutboxFailureAsync(long id, CancellationToken ct) =>
        await db.TaskOutbox.Where(m => m.Id == id).ExecuteUpdateAsync(s => s.SetProperty(m => m.DispatchAttempts, m => m.DispatchAttempts + 1), ct);

    // worker registry
    public async Task RegisterWorkerAsync(string workerId, int maxConcurrency, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var w = await db.TaskWorkers.FirstOrDefaultAsync(x => x.WorkerId == workerId, ct);
        if (w is null)
        {
            db.TaskWorkers.Add(new TaskWorkerRegistration
            {
                WorkerId = workerId, HostName = Environment.MachineName, ProcessId = Environment.ProcessId,
                StartedAt = now, LastHeartbeatAt = now, MaxConcurrency = maxConcurrency,
            });
        }
        else
        {
            (w.StartedAt, w.LastHeartbeatAt, w.StoppedAt, w.MaxConcurrency, w.RunningTasks) = (now, now, null, maxConcurrency, 0);
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task WorkerHeartbeatAsync(string workerId, int running, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await db.TaskWorkers.Where(w => w.WorkerId == workerId)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.LastHeartbeatAt, now).SetProperty(w => w.RunningTasks, running), ct);
    }

    public async Task WorkerStoppedAsync(string workerId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await db.TaskWorkers.Where(w => w.WorkerId == workerId)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.StoppedAt, now).SetProperty(w => w.RunningTasks, 0), ct);
    }

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
