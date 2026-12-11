using Kyc.API.Entities;

namespace Kyc.API.Services.Tasks;

/// <summary>A child task as seen by the operation completion policy.</summary>
public readonly record struct ChildState(WorkTaskStatus Status, bool IsRequired, bool ReviewRequired);

/// <summary>
/// Completion policy of an operation. It reports what happened to the children; it never approves an applicant.
/// Precedence: cancelled/failed required child, then timed-out required child, then review, then anything still
/// running or waiting, then optional failures.
/// </summary>
public static class OperationEvaluator
{
    public static OperationOutcome Evaluate(IReadOnlyCollection<ChildState> children)
    {
        if (children.Count == 0) return OperationOutcome.IN_PROGRESS;
        var required = children.Where(c => c.IsRequired).ToList();

        if (required.Any(c => c.Status == WorkTaskStatus.FAILED)) return OperationOutcome.FAILED_REQUIRED;
        if (required.Any(c => c.Status == WorkTaskStatus.CANCELLED)) return OperationOutcome.CANCELLED;
        if (required.Any(c => c.Status == WorkTaskStatus.TIMED_OUT)) return OperationOutcome.TIMED_OUT;

        var requiredPending = required.Any(c => c.Status is WorkTaskStatus.QUEUED or WorkTaskStatus.RUNNING or WorkTaskStatus.RETRY_PENDING);
        if (required.Any(c => c.Status == WorkTaskStatus.RETRY_PENDING)) return OperationOutcome.RETRY_REQUIRED;
        if (requiredPending) return OperationOutcome.IN_PROGRESS;

        // Every required child is COMPLETED.
        if (children.Any(c => c.Status == WorkTaskStatus.COMPLETED && c.ReviewRequired)) return OperationOutcome.REVIEW_REQUIRED;
        var optionalOpen = children.Any(c => !c.IsRequired && c.Status is WorkTaskStatus.QUEUED or WorkTaskStatus.RUNNING or WorkTaskStatus.RETRY_PENDING);
        if (optionalOpen) return OperationOutcome.IN_PROGRESS;
        var optionalBad = children.Any(c => !c.IsRequired && c.Status is WorkTaskStatus.FAILED or WorkTaskStatus.TIMED_OUT or WorkTaskStatus.CANCELLED);
        return optionalBad ? OperationOutcome.COMPLETED_WITH_OPTIONAL_FAILURES : OperationOutcome.COMPLETED;
    }

    public static bool IsFinal(OperationOutcome o) => o is not (OperationOutcome.IN_PROGRESS or OperationOutcome.RETRY_REQUIRED);
}
