using System.ComponentModel.DataAnnotations;

namespace Kyc.API.Entities;

/// <summary>Lifecycle state of a unit of background work (see docs/architecture/ASYNC_TASK_ORCHESTRATION.md).</summary>
public enum WorkTaskStatus { QUEUED, RUNNING, COMPLETED, FAILED, RETRY_PENDING, CANCELLED, TIMED_OUT }

/// <summary>Outcome of a multi-task operation, derived from its child tasks by <c>OperationEvaluator</c>.</summary>
public enum OperationOutcome
{
    IN_PROGRESS,
    COMPLETED,
    COMPLETED_WITH_OPTIONAL_FAILURES,
    FAILED_REQUIRED,
    TIMED_OUT,
    RETRY_REQUIRED,
    REVIEW_REQUIRED,
    CANCELLED,
}

/// <summary>
/// One independently executable operation. Holds references only: never image bytes, OCR text, identifiers or
/// raw exception messages. <see cref="PayloadReference"/> / <see cref="ResultReference"/> are opaque ids such as
/// "evidence:&lt;guid&gt;" that point at already-protected storage.
/// </summary>
public class WorkTask : AuditableEntity
{
    public Guid Id { get; set; }
    public Guid? KycSessionId { get; set; }
    public Guid? OperationId { get; set; }
    [MaxLength(64)] public required string TaskType { get; set; }
    public WorkTaskStatus Status { get; set; } = WorkTaskStatus.QUEUED;
    public int Priority { get; set; }
    /// <summary>A required task failing fails its operation; an optional one only degrades it.</summary>
    public bool IsRequired { get; set; } = true;
    [MaxLength(128)] public required string IdempotencyKey { get; set; }
    [MaxLength(256)] public string? PayloadReference { get; set; }
    [MaxLength(256)] public string? ResultReference { get; set; }
    /// <summary>The worker reported that a human must look at the result. It never approves anything.</summary>
    public bool ReviewRequired { get; set; }
    public int AttemptNumber { get; set; }
    public int MaxAttempts { get; set; }
    public int TimeoutSeconds { get; set; }
    public DateTimeOffset ScheduledAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? LastHeartbeatAt { get; set; }
    /// <summary>The lease is renewed by heartbeats; when it passes the task is abandoned and recovered.</summary>
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    /// <summary>Hard limit of the current attempt, not extended by heartbeats.</summary>
    public DateTimeOffset? TimeoutAt { get; set; }
    [MaxLength(64)] public string? WorkerId { get; set; }
    /// <summary>Incremented at every claim. A worker may only finish the attempt whose token it holds.</summary>
    public long FenceToken { get; set; }
    [MaxLength(64)] public string? ErrorCode { get; set; }
    [MaxLength(256)] public string? SafeErrorDescription { get; set; }
    [MaxLength(64)] public required string CorrelationId { get; set; }
    public int? WorkflowVersion { get; set; }
    [Timestamp] public byte[] RowVersion { get; set; } = [];
    public List<WorkTaskDependency> Dependencies { get; set; } = [];
}

public class WorkTaskDependency
{
    public Guid TaskId { get; set; }
    public Guid DependsOnTaskId { get; set; }
    /// <summary>Required: must be COMPLETED before the task may run. Optional: must merely be finished (any terminal state).</summary>
    public bool IsRequired { get; set; } = true;
}

/// <summary>A group of tasks that together make up one logical operation (for example one document).</summary>
public class TaskOperation : AuditableEntity
{
    public Guid Id { get; set; }
    public Guid? KycSessionId { get; set; }
    [MaxLength(64)] public required string OperationType { get; set; }
    [MaxLength(128)] public required string IdempotencyKey { get; set; }
    [MaxLength(64)] public required string CorrelationId { get; set; }
    public OperationOutcome Outcome { get; set; } = OperationOutcome.IN_PROGRESS;
    public DateTimeOffset? CompletedAt { get; set; }
}

/// <summary>One execution attempt of a task by one worker.</summary>
public class WorkTaskAttempt
{
    public Guid Id { get; set; }
    public Guid TaskId { get; set; }
    public int AttemptNumber { get; set; }
    [MaxLength(64)] public required string WorkerId { get; set; }
    public long FenceToken { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    /// <summary>COMPLETED, FAILED, RETRYABLE_FAILURE, TIMED_OUT, LEASE_EXPIRED, RELEASED, CANCELLED, REJECTED_LATE.</summary>
    [MaxLength(40)] public string? Outcome { get; set; }
    [MaxLength(64)] public string? ErrorCode { get; set; }
    public long? DurationMs { get; set; }
}

/// <summary>Append-style history of status changes and rejected late results. Carries codes only.</summary>
public class WorkTaskEvent
{
    public long Id { get; set; }
    public Guid TaskId { get; set; }
    [MaxLength(40)] public required string EventType { get; set; }
    public WorkTaskStatus? FromStatus { get; set; }
    public WorkTaskStatus? ToStatus { get; set; }
    [MaxLength(64)] public string? WorkerId { get; set; }
    public int AttemptNumber { get; set; }
    [MaxLength(64)] public string? Code { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

/// <summary>
/// Progress messages written in the same transaction as the state change and delivered after commit, so a crash
/// between the two cannot lose them. Delivery is at-least-once; consumers de-duplicate by <see cref="Id"/>.
/// </summary>
public class TaskOutboxMessage
{
    public long Id { get; set; }
    public Guid TaskId { get; set; }
    public Guid? KycSessionId { get; set; }
    [MaxLength(40)] public required string MessageType { get; set; }
    [MaxLength(1024)] public required string PayloadJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DispatchedAt { get; set; }
    public int DispatchAttempts { get; set; }
}

public class TaskWorkerRegistration
{
    [MaxLength(64)] public required string WorkerId { get; set; }
    [MaxLength(64)] public required string HostName { get; set; }
    public int ProcessId { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset LastHeartbeatAt { get; set; }
    public DateTimeOffset? StoppedAt { get; set; }
    public int MaxConcurrency { get; set; }
    public int RunningTasks { get; set; }
}
