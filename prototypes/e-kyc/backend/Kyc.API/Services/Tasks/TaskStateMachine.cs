using Kyc.API.Entities;

namespace Kyc.API.Services.Tasks;

/// <summary>
/// The only place that decides which task status changes are legal. COMPLETED, FAILED and CANCELLED are final:
/// nothing leaves them, so a finished task can never silently run again. TIMED_OUT may only move to RETRY_PENDING
/// (the coordinator does that when attempts remain).
/// </summary>
public static class TaskStateMachine
{
    private static readonly Dictionary<WorkTaskStatus, WorkTaskStatus[]> Allowed = new()
    {
        [WorkTaskStatus.QUEUED] = [WorkTaskStatus.RUNNING, WorkTaskStatus.CANCELLED],
        [WorkTaskStatus.RUNNING] = [WorkTaskStatus.COMPLETED, WorkTaskStatus.FAILED, WorkTaskStatus.RETRY_PENDING,
            WorkTaskStatus.TIMED_OUT, WorkTaskStatus.CANCELLED],
        [WorkTaskStatus.RETRY_PENDING] = [WorkTaskStatus.QUEUED, WorkTaskStatus.CANCELLED],
        [WorkTaskStatus.TIMED_OUT] = [WorkTaskStatus.RETRY_PENDING],
        [WorkTaskStatus.COMPLETED] = [],
        [WorkTaskStatus.FAILED] = [],
        [WorkTaskStatus.CANCELLED] = [],
    };

    public static bool CanTransition(WorkTaskStatus from, WorkTaskStatus to) => Allowed[from].Contains(to);

    public static IReadOnlyList<WorkTaskStatus> NextStates(WorkTaskStatus from) => Allowed[from];

    public static bool IsFinal(WorkTaskStatus s) => Allowed[s].Length == 0;

    /// <summary>Finished for dependency purposes: will not run again unless a timeout is retried.</summary>
    public static bool IsTerminal(WorkTaskStatus s) => s is WorkTaskStatus.COMPLETED or WorkTaskStatus.FAILED
        or WorkTaskStatus.CANCELLED or WorkTaskStatus.TIMED_OUT;

    public static void EnsureTransition(WorkTaskStatus from, WorkTaskStatus to)
    {
        if (!CanTransition(from, to)) throw new InvalidTaskTransitionException(from, to);
    }
}

public sealed class InvalidTaskTransitionException(WorkTaskStatus from, WorkTaskStatus to)
    : InvalidOperationException($"Task transition {from} -> {to} is not allowed.")
{
    public WorkTaskStatus From { get; } = from;
    public WorkTaskStatus To { get; } = to;
}
