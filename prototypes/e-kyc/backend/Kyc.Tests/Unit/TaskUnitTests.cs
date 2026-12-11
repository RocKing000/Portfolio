using Kyc.API.Configuration;
using Kyc.API.Entities;
using Kyc.API.Services.Tasks;
using Microsoft.Extensions.Options;

namespace Kyc.Tests.Unit;

public class TaskStateMachineTests
{
    private static readonly WorkTaskStatus[] All = Enum.GetValues<WorkTaskStatus>();

    [Theory]
    [InlineData(WorkTaskStatus.QUEUED, WorkTaskStatus.RUNNING)]
    [InlineData(WorkTaskStatus.QUEUED, WorkTaskStatus.CANCELLED)]
    [InlineData(WorkTaskStatus.RUNNING, WorkTaskStatus.COMPLETED)]
    [InlineData(WorkTaskStatus.RUNNING, WorkTaskStatus.FAILED)]
    [InlineData(WorkTaskStatus.RUNNING, WorkTaskStatus.RETRY_PENDING)]
    [InlineData(WorkTaskStatus.RUNNING, WorkTaskStatus.TIMED_OUT)]
    [InlineData(WorkTaskStatus.RUNNING, WorkTaskStatus.CANCELLED)]
    [InlineData(WorkTaskStatus.RETRY_PENDING, WorkTaskStatus.QUEUED)]
    [InlineData(WorkTaskStatus.RETRY_PENDING, WorkTaskStatus.CANCELLED)]
    [InlineData(WorkTaskStatus.TIMED_OUT, WorkTaskStatus.RETRY_PENDING)]
    public void Valid_transitions_are_allowed(WorkTaskStatus from, WorkTaskStatus to) =>
        Assert.True(TaskStateMachine.CanTransition(from, to));

    [Fact]
    public void Every_other_transition_is_prohibited()
    {
        var allowed = new HashSet<(WorkTaskStatus, WorkTaskStatus)>
        {
            (WorkTaskStatus.QUEUED, WorkTaskStatus.RUNNING), (WorkTaskStatus.QUEUED, WorkTaskStatus.CANCELLED),
            (WorkTaskStatus.RUNNING, WorkTaskStatus.COMPLETED), (WorkTaskStatus.RUNNING, WorkTaskStatus.FAILED),
            (WorkTaskStatus.RUNNING, WorkTaskStatus.RETRY_PENDING), (WorkTaskStatus.RUNNING, WorkTaskStatus.TIMED_OUT),
            (WorkTaskStatus.RUNNING, WorkTaskStatus.CANCELLED), (WorkTaskStatus.RETRY_PENDING, WorkTaskStatus.QUEUED),
            (WorkTaskStatus.RETRY_PENDING, WorkTaskStatus.CANCELLED), (WorkTaskStatus.TIMED_OUT, WorkTaskStatus.RETRY_PENDING),
        };
        foreach (var from in All)
            foreach (var to in All)
                Assert.Equal(allowed.Contains((from, to)), TaskStateMachine.CanTransition(from, to));
    }

    [Theory]
    [InlineData(WorkTaskStatus.COMPLETED)]
    [InlineData(WorkTaskStatus.FAILED)]
    [InlineData(WorkTaskStatus.CANCELLED)]
    public void Final_states_never_leave(WorkTaskStatus final)
    {
        Assert.True(TaskStateMachine.IsFinal(final));
        foreach (var to in All) Assert.False(TaskStateMachine.CanTransition(final, to));
    }

    [Fact]
    public void A_completed_task_cannot_return_to_running() =>
        Assert.Throws<InvalidTaskTransitionException>(() => TaskStateMachine.EnsureTransition(WorkTaskStatus.COMPLETED, WorkTaskStatus.RUNNING));

    [Fact]
    public void A_task_cannot_skip_the_queue() =>
        Assert.False(TaskStateMachine.CanTransition(WorkTaskStatus.RETRY_PENDING, WorkTaskStatus.RUNNING));
}

public class OperationEvaluatorTests
{
    private static ChildState Req(WorkTaskStatus s, bool review = false) => new(s, true, review);
    private static ChildState Opt(WorkTaskStatus s) => new(s, false, false);

    [Fact]
    public void All_required_completed_completes() =>
        Assert.Equal(OperationOutcome.COMPLETED, OperationEvaluator.Evaluate([Req(WorkTaskStatus.COMPLETED), Req(WorkTaskStatus.COMPLETED)]));

    [Fact]
    public void Optional_failure_degrades_but_does_not_fail() =>
        Assert.Equal(OperationOutcome.COMPLETED_WITH_OPTIONAL_FAILURES,
            OperationEvaluator.Evaluate([Req(WorkTaskStatus.COMPLETED), Opt(WorkTaskStatus.FAILED)]));

    [Fact]
    public void Required_failure_fails_even_if_others_still_run() =>
        Assert.Equal(OperationOutcome.FAILED_REQUIRED, OperationEvaluator.Evaluate([Req(WorkTaskStatus.FAILED), Req(WorkTaskStatus.RUNNING)]));

    [Fact]
    public void Required_timeout_is_reported_as_timeout() =>
        Assert.Equal(OperationOutcome.TIMED_OUT, OperationEvaluator.Evaluate([Req(WorkTaskStatus.COMPLETED), Req(WorkTaskStatus.TIMED_OUT)]));

    [Fact]
    public void Pending_retry_is_reported_as_retry_required() =>
        Assert.Equal(OperationOutcome.RETRY_REQUIRED, OperationEvaluator.Evaluate([Req(WorkTaskStatus.COMPLETED), Req(WorkTaskStatus.RETRY_PENDING)]));

    [Fact]
    public void Unfinished_required_task_keeps_operation_in_progress() =>
        Assert.Equal(OperationOutcome.IN_PROGRESS, OperationEvaluator.Evaluate([Req(WorkTaskStatus.COMPLETED), Req(WorkTaskStatus.QUEUED)]));

    [Fact]
    public void Worker_reported_review_request_surfaces_as_review_required() =>
        Assert.Equal(OperationOutcome.REVIEW_REQUIRED, OperationEvaluator.Evaluate([Req(WorkTaskStatus.COMPLETED, review: true), Req(WorkTaskStatus.COMPLETED)]));

    [Fact]
    public void Open_optional_task_delays_completion() =>
        Assert.Equal(OperationOutcome.IN_PROGRESS, OperationEvaluator.Evaluate([Req(WorkTaskStatus.COMPLETED), Opt(WorkTaskStatus.RUNNING)]));

    [Fact]
    public void Cancelled_required_task_cancels_the_operation() =>
        Assert.Equal(OperationOutcome.CANCELLED, OperationEvaluator.Evaluate([Req(WorkTaskStatus.CANCELLED), Req(WorkTaskStatus.COMPLETED)]));

    [Fact]
    public void Empty_operation_is_in_progress() => Assert.Equal(OperationOutcome.IN_PROGRESS, OperationEvaluator.Evaluate([]));
}

public class TaskOptionsTests
{
    private static ValidateOptionsResult Check(Action<TaskOptions> change)
    {
        var o = new TaskOptions();
        change(o);
        return new TaskOptionsValidator().Validate(null, o);
    }

    [Fact] public void Defaults_are_valid() => Assert.True(Check(_ => { }).Succeeded);
    [Fact] public void Lease_must_outlive_two_heartbeats() => Assert.True(Check(o => (o.LeaseSeconds, o.HeartbeatIntervalSeconds) = (15, 10)).Failed);
    [Fact] public void Concurrency_must_be_positive() => Assert.True(Check(o => o.WorkerConcurrency = 0).Failed);
    [Fact] public void Max_retry_delay_not_below_base() => Assert.True(Check(o => (o.RetryBaseDelaySeconds, o.RetryMaxDelaySeconds) = (60, 30)).Failed);
    [Fact] public void Polling_must_not_be_a_busy_loop() => Assert.True(Check(o => o.PollingIntervalMilliseconds = 5).Failed);

    [Fact]
    public void Retry_delay_grows_exponentially_and_is_capped()
    {
        var o = new TaskOptions { RetryBaseDelaySeconds = 5, RetryMaxDelaySeconds = 30 };
        Assert.Equal(TimeSpan.FromSeconds(5), o.RetryDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(10), o.RetryDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(20), o.RetryDelay(3));
        Assert.Equal(TimeSpan.FromSeconds(30), o.RetryDelay(4));
    }
}

public class TaskReferenceTests
{
    [Theory]
    [InlineData("evidence:7c9e6679-7425-40de-944b-e07fc1f90ae7")]
    [InlineData("integrity:OK")]
    [InlineData("diag:transient-2")]
    [InlineData(null)]
    public void Opaque_references_are_accepted(string? r) => Assert.True(TaskReference.IsValid(r));

    [Theory]
    [InlineData("ABCDE1234F")]                 // a PAN
    [InlineData("name:Asha Rao")]              // free text with a space
    [InlineData("1234 5678 9012")]             // an Aadhaar-like number
    [InlineData("evidence:a/b")]
    [InlineData("")]
    public void Anything_that_looks_like_free_text_or_an_identifier_is_rejected(string r) => Assert.False(TaskReference.IsValid(r));
}
