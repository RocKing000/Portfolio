using Kyc.API.Models;
using Kyc.API.Services.Workflow;

namespace Kyc.Tests.Unit;

/// <summary>Decision D3: timeout, inactivity and processing failure are pending exceptions or expiry, never a decision.</summary>
public class Ws1ExceptionRuntimeTests
{
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero));

    private WorkflowRuntime Started(Func<StationSnapshot, StationSnapshot>? change = null)
    {
        var rt = WorkflowRuntime.Create(Snapshots.Default(change), _clock);
        rt.Start(null);
        return rt;
    }

    private WorkflowRuntime SelfieTimedOut()
    {
        var rt = Started(s => s.Key == StationKey.SELFIE_CAPTURE ? s with { MaxRetries = 0, TimeoutSeconds = 60 } : s);
        rt.RecordCapture(EvidenceType.DOCUMENT_FRONT);
        rt.RecordCapture(EvidenceType.DOCUMENT_BACK);
        rt.PassAutomaticStation("ok");
        _clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(rt.CheckTimeout());
        return rt;
    }

    private static void AssertPendingException(WorkflowRuntime rt)
    {
        Assert.Equal((SessionStatus.MANUAL_REVIEW, VerificationOutcome.MANUAL_REVIEW), (rt.Status, rt.Outcome));
        Assert.True(rt.ManualReviewRequired);
        Assert.False(FinalDecision.IsFinal(rt.Outcome));
        Assert.DoesNotContain(rt.NewEvents, e => e.Type is KycEventType.KYC_FAILED or KycEventType.KYC_COMPLETED);
    }

    [Fact]
    public void A_selfie_timeout_waits_for_a_person_who_may_reject_but_not_approve()
    {
        var rt = SelfieTimedOut();
        AssertPendingException(rt);
        Assert.Equal(StationStatus.FAILED, rt[StationKey.SELFIE_CAPTURE].Status);
        Assert.Equal(StationKey.VERIFICATION_RESULT, rt.CurrentStation);
        Assert.Equal("REQUIRED_EVIDENCE_MISSING",
            Assert.Throws<WorkflowViolationException>(() => rt.CompleteReview(approved: true, "alice")).Code);
        Assert.Equal(SessionStatus.MANUAL_REVIEW, rt.Status);

        rt.CompleteReview(approved: false, "alice");
        Assert.Equal(VerificationOutcome.REVIEW_REJECTED, rt.Outcome);
    }

    [Fact]
    public void A_reviewer_can_reopen_a_timed_out_selfie()
    {
        var rt = SelfieTimedOut();
        rt.ReopenForRecapture(RecaptureTarget.SELFIE, "Please take your photo", "alice");
        Assert.Equal(EvidenceType.SELFIE, rt.ExpectedCapture);
        Assert.False(rt.CaptureTimedOut);
    }

    [Fact]
    public void A_timeout_before_the_camera_started_expires_the_session()
    {
        var rt = WorkflowRuntime.Create(Snapshots.Default(s => s.Key == StationKey.SESSION_INITIALIZATION
            ? s with { MaxRetries = 0, TimeoutSeconds = 60 } : s), _clock);
        _clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(rt.CheckTimeout());
        Assert.Equal((SessionStatus.EXPIRED, VerificationOutcome.EXPIRED), (rt.Status, rt.Outcome));
        Assert.False(FinalDecision.IsFinal(rt.Outcome));
    }

    [Fact]
    public void Idle_expiry_while_processing_never_completed_goes_to_a_person()
    {
        var rt = Started();
        rt.RecordCapture(EvidenceType.DOCUMENT_FRONT);
        rt.RecordCapture(EvidenceType.DOCUMENT_BACK);
        rt.RecordProcessingError("down");
        rt.Expire("No activity for 30 minutes");
        AssertPendingException(rt);
        Assert.DoesNotContain(rt.NewEvents, e => e.Type == KycEventType.SESSION_EXPIRED);
        Assert.Equal("REQUIRED_EVIDENCE_MISSING",
            Assert.Throws<WorkflowViolationException>(() => rt.CompleteReview(approved: true, "alice")).Code);
    }

    [Theory]
    [InlineData(StationKey.DOCUMENT_VERIFICATION)]
    [InlineData(StationKey.BIOMETRIC_VERIFICATION)]
    public void A_failed_automatic_check_configured_to_fail_still_goes_to_a_person(StationKey station)
    {
        var rt = Started(s => s.Key == station ? s with { MaxRetries = 0, FailureAction = FailureAction.FAIL_SESSION } : s);
        rt.RecordCapture(EvidenceType.DOCUMENT_FRONT);
        rt.RecordCapture(EvidenceType.DOCUMENT_BACK);
        if (station == StationKey.BIOMETRIC_VERIFICATION)
        {
            rt.PassAutomaticStation("ok");
            rt.RecordCapture(EvidenceType.SELFIE);
        }
        Assert.Equal(FailureResolution.ManualReview, rt.FailAutomaticStation("failed"));
        Assert.NotEqual(SessionStatus.FAILED, rt.Status);
        Assert.False(FinalDecision.IsFinal(rt.Outcome));
    }

    [Fact]
    public void A_failed_outcome_is_not_a_final_decision() => Assert.False(FinalDecision.IsFinal(VerificationOutcome.DEMO_FAILED));
}
