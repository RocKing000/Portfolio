using System.Text.RegularExpressions;
using Kyc.API.Entities;

namespace Kyc.API.Services.Tasks;

public static class TaskTypes
{
    public const string EvidenceIntegrityCheck = "EVIDENCE_INTEGRITY_CHECK";
    /// <summary>Technical proof-of-concept only; registered when Tasks:EnableDiagnosticTasks is true.</summary>
    public const string Diagnostic = "DIAGNOSTIC";
    /// <summary>Phase 2.6: shadow-mode re-run of the front-image quality assessment. Measures only; never decides.</summary>
    public const string DocumentImageQualityShadow = "DOCUMENT_IMAGE_QUALITY_SHADOW";

    /// <summary>Applicant-safe label; never reveals internal task names, workers or errors.</summary>
    public static string Label(string taskType) => taskType switch
    {
        EvidenceIntegrityCheck => "Checking stored image",
        Diagnostic => "Technical check",
        DocumentImageQualityShadow => "Processing",
        _ => "Processing",
    };
}

/// <summary>References are opaque ids ("evidence:&lt;guid&gt;"), never free text, so identity data cannot be smuggled into task rows.</summary>
public static partial class TaskReference
{
    [GeneratedRegex(@"^[a-z][a-z0-9-]{0,31}:[A-Za-z0-9._-]{1,200}$")]
    private static partial Regex Pattern();

    public static bool IsValid(string? reference) => reference is null || Pattern().IsMatch(reference);
    public static string Evidence(Guid evidenceId) => $"evidence:{evidenceId}";
}

public sealed record TaskDependencyRef(Guid TaskId, bool IsRequired = true);

public sealed record SubmitTaskRequest(
    string TaskType,
    string IdempotencyKey,
    Guid? SessionId = null,
    string? PayloadReference = null,
    int Priority = 0,
    bool IsRequired = true,
    IReadOnlyList<TaskDependencyRef>? DependsOn = null,
    int? MaxAttempts = null,
    int? TimeoutSeconds = null,
    DateTimeOffset? ScheduledAt = null,
    string? CorrelationId = null,
    int? WorkflowVersion = null);

public sealed record SubmitTaskResult(Guid TaskId, bool Created);

public sealed record ChildDependency(string Name, bool IsRequired = true);

public sealed record OperationChildSpec(
    string Name, string TaskType, string? PayloadReference = null, bool IsRequired = true,
    IReadOnlyList<ChildDependency>? DependsOn = null, int Priority = 0);

public sealed record OperationSpec(
    string OperationType, string IdempotencyKey, IReadOnlyList<OperationChildSpec> Children,
    Guid? SessionId = null, string? CorrelationId = null, int? WorkflowVersion = null);

public sealed record SubmitOperationResult(Guid OperationId, bool Created, IReadOnlyDictionary<string, Guid> TaskIds);

public sealed record ClaimedTask(
    Guid Id, string TaskType, Guid? SessionId, string? PayloadReference, string CorrelationId,
    int AttemptNumber, long FenceToken, int TimeoutSeconds, DateTimeOffset LeaseExpiresAt);

public enum CompletionResult { Completed, AlreadyCompleted, RejectedStale, RejectedConflict, NotFound }

public enum FailureResult { RetryScheduled, Failed, RejectedStale, NotFound }

public sealed record RecoverySummary(int LeasesExpired, int TimedOut, int RetriesRequeued, int DependentsCancelled)
{
    public int Total => LeasesExpired + TimedOut + RetriesRequeued + DependentsCancelled;
}

/// <summary>What a handler reports. Handlers never touch workflow state: they return facts, the coordinator decides.</summary>
public abstract record TaskHandlerResult
{
    public sealed record Success(string? ResultReference = null, bool ReviewRequired = false) : TaskHandlerResult;
    public sealed record Retryable(string Code, string? SafeDescription = null) : TaskHandlerResult;
    public sealed record Permanent(string Code, string? SafeDescription = null) : TaskHandlerResult;
}

/// <summary>Throw to fail a task without retrying (bad input). The message is not stored.</summary>
public sealed class PermanentTaskException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>The same idempotency key was reused for a different task or payload.</summary>
public sealed class IdempotencyConflictException(string key) : Exception($"Idempotency key '{key}' is already used by a different task.");

public sealed class TaskSubmissionException(string message) : Exception(message);

public sealed record TaskExecutionContext(
    Guid TaskId, Guid? SessionId, string? PayloadReference, int AttemptNumber, string CorrelationId, IServiceProvider Services);

public interface ITaskHandler
{
    Task<TaskHandlerResult> ExecuteAsync(TaskExecutionContext context, CancellationToken ct);
}

/// <summary>Maps a task type to its handler class; used to claim only work this process can execute.</summary>
public sealed record TaskHandlerDescriptor(string TaskType, Type HandlerType, bool DiagnosticOnly = false);

/// <summary>Safe, future-SignalR-ready progress message. Contains no worker, error text or identity data.</summary>
public sealed record TaskProgressEvent(Guid? SessionId, Guid TaskId, string Label, string Status, DateTimeOffset At, bool Failed);

public interface ITaskProgressPublisher
{
    Task PublishAsync(long messageId, TaskProgressEvent progress, CancellationToken ct);
}

public static class TaskProgress
{
    /// <summary>Applicant-facing status. A completed task is "DONE" for that task only; it does not mean verification is complete.</summary>
    public static string ApplicantStatus(WorkTaskStatus s) => s switch
    {
        WorkTaskStatus.QUEUED or WorkTaskStatus.RETRY_PENDING => "WAITING",
        WorkTaskStatus.RUNNING => "IN_PROGRESS",
        WorkTaskStatus.COMPLETED => "DONE",
        WorkTaskStatus.CANCELLED => "CANCELLED",
        _ => "NEEDS_ATTENTION",
    };
}
