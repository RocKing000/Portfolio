using Kyc.API.Configuration;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services;

namespace Kyc.Tests.Unit;

public class RawImageLifecycleTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly RetentionOptions Options = new();

    private static KycSession Session(SessionStatus status, VerificationOutcome outcome = VerificationOutcome.PENDING,
        ReviewStatus review = ReviewStatus.NOT_REQUIRED, bool purgeOnDecision = true, DateTimeOffset? completedAt = null) => new()
    {
        Status = status, Outcome = outcome, ReviewStatus = review, RawPurgeOnDecision = purgeOnDecision, CompletedAt = completedAt,
        Reference = "SYNTHETIC", ConfigurationSnapshotJson = "{}", StationProgressJson = "[]", AccessTokenHash = "x",
    };

    private static CasePurge Purge(CasePurgeStatus status, TimeSpan? age = null) => new() { Status = status, RequiredAt = Now - (age ?? TimeSpan.FromSeconds(5)) };

    private static RawImageState Evaluate(KycSession s, CasePurge? p, int images) => RawImageLifecycle.Evaluate(s, p, images, Options, Now);

    [Theory]
    [InlineData(SessionStatus.CREATED, VerificationOutcome.PENDING, ReviewStatus.NOT_REQUIRED)]
    [InlineData(SessionStatus.IN_PROGRESS, VerificationOutcome.PENDING, ReviewStatus.NOT_REQUIRED)]
    [InlineData(SessionStatus.IN_PROGRESS, VerificationOutcome.PENDING, ReviewStatus.INFO_REQUESTED)]
    [InlineData(SessionStatus.MANUAL_REVIEW, VerificationOutcome.MANUAL_REVIEW, ReviewStatus.PENDING)]
    public void An_active_case_with_images_has_no_warning(SessionStatus status, VerificationOutcome outcome, ReviewStatus review)
    {
        var state = Evaluate(Session(status, outcome, review), null, 3);
        Assert.Equal(RawImageState.IN_USE, state);
        Assert.False(RawImageLifecycle.IsWarning(state));
    }

    [Fact]
    public void Pending_failed_overdue_and_complete_are_told_apart()
    {
        var decided = Session(SessionStatus.COMPLETED, VerificationOutcome.REVIEW_APPROVED, ReviewStatus.APPROVED, completedAt: Now);
        Assert.Equal(RawImageState.PURGE_PENDING, Evaluate(decided, Purge(CasePurgeStatus.PENDING), 3));
        Assert.Equal(RawImageState.PURGE_OVERDUE, Evaluate(decided, Purge(CasePurgeStatus.PENDING, TimeSpan.FromHours(1)), 3));
        Assert.Equal(RawImageState.PURGE_FAILED, Evaluate(decided, Purge(CasePurgeStatus.INCOMPLETE), 1));
        Assert.Equal(RawImageState.PURGE_FAILED, Evaluate(decided, Purge(CasePurgeStatus.INCOMPLETE), 0)); // e.g. unmasked text left
        Assert.Equal(RawImageState.PURGED, Evaluate(decided, Purge(CasePurgeStatus.COMPLETED), 0));
        Assert.False(RawImageLifecycle.IsWarning(RawImageState.PURGE_PENDING));
        Assert.False(RawImageLifecycle.IsWarning(RawImageState.PURGED));
        Assert.True(RawImageLifecycle.IsWarning(RawImageState.PURGE_FAILED));
        Assert.True(RawImageLifecycle.IsWarning(RawImageState.PURGE_OVERDUE));
    }

    [Fact]
    public void Contradictory_records_are_never_reported_as_purged()
    {
        var decided = Session(SessionStatus.FAILED, VerificationOutcome.REVIEW_REJECTED, ReviewStatus.REJECTED, completedAt: Now);
        Assert.Equal(RawImageState.INCONSISTENT, Evaluate(decided, Purge(CasePurgeStatus.COMPLETED), 1)); // says done, images listed
        Assert.Equal(RawImageState.INCONSISTENT, Evaluate(decided, null, 2));                             // purge record missing
        Assert.Equal(RawImageState.INCONSISTENT, Evaluate(Session(SessionStatus.IN_PROGRESS), Purge(CasePurgeStatus.COMPLETED), 0));
        Assert.True(RawImageLifecycle.IsWarning(RawImageState.INCONSISTENT));
    }

    [Fact]
    public void A_case_decided_before_the_purge_rule_follows_its_retention_period()
    {
        var old = Session(SessionStatus.COMPLETED, VerificationOutcome.DEMO_PASSED, purgeOnDecision: false, completedAt: Now.AddDays(-5));
        Assert.Equal(RawImageState.RETAINED, Evaluate(old, null, 3));
        var overdue = Session(SessionStatus.CANCELLED, VerificationOutcome.CANCELLED, completedAt: Now.AddDays(-40));
        Assert.Equal(RawImageState.RETENTION_OVERDUE, Evaluate(overdue, null, 3));
        Assert.Equal(RawImageState.NONE, Evaluate(old, null, 0));
    }

    [Fact]
    public void An_expired_session_follows_the_expired_period_even_if_a_reviewer_had_asked_for_more()
    {
        var s = Session(SessionStatus.EXPIRED, VerificationOutcome.EXPIRED, ReviewStatus.INFO_REQUESTED, completedAt: Now.AddDays(-1));
        Assert.Equal(RawImageState.RETAINED, Evaluate(s, null, 2));
        var late = Session(SessionStatus.EXPIRED, VerificationOutcome.EXPIRED, ReviewStatus.INFO_REQUESTED, completedAt: Now.AddDays(-31));
        Assert.Equal(RawImageState.RETENTION_OVERDUE, Evaluate(late, null, 2));
    }

    [Fact]
    public void A_cancelled_session_still_marked_as_waiting_for_the_applicant_is_surfaced()
    {
        var s = Session(SessionStatus.CANCELLED, VerificationOutcome.CANCELLED, ReviewStatus.INFO_REQUESTED, completedAt: Now.AddDays(-1));
        Assert.Equal(RawImageState.RETENTION_UNRESOLVED, Evaluate(s, null, 2));
        Assert.True(RawImageLifecycle.IsWarning(RawImageState.RETENTION_UNRESOLVED));
    }
}
