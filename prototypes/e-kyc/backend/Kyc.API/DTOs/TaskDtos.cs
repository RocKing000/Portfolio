using Kyc.API.Entities;

namespace Kyc.API.DTOs;

/// <summary>Monitoring views of background tasks. They hold ids, codes and timings only: no images, OCR text or identifiers.</summary>
public sealed record TaskDependencyDto(Guid TaskId, bool IsRequired);

public sealed record TaskDto(
    Guid Id, Guid? SessionId, Guid? OperationId, string TaskType, WorkTaskStatus Status, int Priority, bool IsRequired,
    int AttemptNumber, int MaxAttempts, DateTimeOffset CreatedAt, DateTimeOffset ScheduledAt, DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt, DateTimeOffset? LastHeartbeatAt, DateTimeOffset? LeaseExpiresAt, DateTimeOffset? TimeoutAt,
    string? WorkerId, string? ErrorCode, string? SafeErrorDescription, string CorrelationId, int? WorkflowVersion, bool ReviewRequired,
    string? PayloadReference, string? ResultReference, IReadOnlyList<TaskDependencyDto> Dependencies);

public sealed record TaskAttemptDto(int AttemptNumber, string WorkerId, long FenceToken, DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt, string? Outcome, string? ErrorCode, long? DurationMs);

public sealed record TaskEventDto(long Id, string EventType, WorkTaskStatus? FromStatus, WorkTaskStatus? ToStatus, string? WorkerId,
    int AttemptNumber, string? Code, DateTimeOffset OccurredAt);

public sealed record TaskTypeSummaryDto(string TaskType, int Total, int Queued, int Running, int Completed, int Failed,
    int RetryPending, int TimedOut, int Cancelled, double? AverageDurationMs, long? MaxDurationMs, int MaxAttempts);

public sealed record TaskWorkerDto(string WorkerId, string HostName, DateTimeOffset StartedAt, DateTimeOffset LastHeartbeatAt,
    DateTimeOffset? StoppedAt, int MaxConcurrency, int RunningTasks, bool Available);

public sealed record TaskSummaryDto(
    int Total, int Queued, int Running, int Completed, int Failed, int RetryPending, int TimedOut, int Cancelled,
    DateTimeOffset? OldestQueuedAt, double? OldestQueuedAgeSeconds, int ExpiredLeases, int PendingOutboxMessages,
    IReadOnlyList<TaskTypeSummaryDto> ByType, IReadOnlyList<TaskWorkerDto> Workers);

public sealed record TaskOperationDto(Guid Id, Guid? SessionId, string OperationType, OperationOutcome Outcome,
    DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt, IReadOnlyList<TaskDto> Tasks);

public sealed record SubmitEvidenceIntegrityRequest(Guid EvidenceId);

public sealed record SubmitTaskResponse(Guid TaskId, bool Created);

public sealed record CancelTaskRequest(string? Reason);
