using Kyc.API.Models;
using Kyc.API.Services.Workflow;

namespace Kyc.Tests.Unit;

/// <summary>Phase 1.1 engine behaviour: expiry, manual-review decisions and reopening for recapture.</summary>
public class WorkflowRuntimeReviewTests
{
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));

    private WorkflowRuntime ToManualReview()
    {
        var rt = WorkflowRuntime.Create(Snapshots.Default(), _clock);
        rt.Start(null);
        rt.RecordCapture(EvidenceType.DOCUMENT_FRONT);
        rt.RecordCapture(EvidenceType.DOCUMENT_BACK);
        rt.PassAutomaticStation("ok");
        rt.RecordCapture(EvidenceType.SELFIE);
        rt.PassAutomaticStation("low match", manualReviewReason: "Face match below threshold");
        rt.FinalizeResult([]);
        Assert.Equal(SessionStatus.MANUAL_REVIEW, rt.Status);
        return rt;
    }

    [Fact]
    public void Expire_closes_an_open_session_and_is_terminal()
    {
        var rt = WorkflowRuntime.Create(Snapshots.Default(), _clock);
        rt.Start(null);
        rt.Expire("No activity for 30 minutes");

        Assert.Equal(SessionStatus.EXPIRED, rt.Status);
        Assert.Equal(VerificationOutcome.EXPIRED, rt.Outcome);
        Assert.True(rt.IsTerminal);
        Assert.Equal(StationStatus.FAILED, rt[StationKey.DOCUMENT_CAPTURE].Status);
        Assert.Contains(rt.NewEvents, e => e.Type == KycEventType.SESSION_EXPIRED);
        Assert.Equal("SESSION_CLOSED", Assert.Throws<WorkflowViolationException>(() => rt.RecordCapture(EvidenceType.DOCUMENT_FRONT)).Code);
        Assert.Throws<WorkflowViolationException>(() => rt.Expire("again"));
    }

    [Fact]
    public void Approve_and_reject_are_demo_outcomes_and_only_allowed_in_review()
    {
        var approved = ToManualReview();
        approved.CompleteReview(approved: true, "alice");
        Assert.Equal(SessionStatus.COMPLETED, approved.Status);
        Assert.Equal(VerificationOutcome.REVIEW_APPROVED, approved.Outcome);
        Assert.Contains("NOT an identity verification", approved.StatusMessage);
        Assert.Equal("NOT_AWAITING_REVIEW", Assert.Throws<WorkflowViolationException>(() => approved.CompleteReview(false, "bob")).Code);

        var rejected = ToManualReview();
        rejected.CompleteReview(approved: false, "alice");
        Assert.Equal(SessionStatus.FAILED, rejected.Status);
        Assert.Equal(VerificationOutcome.REVIEW_REJECTED, rejected.Outcome);
        Assert.Equal(StationStatus.FAILED, rejected[StationKey.VERIFICATION_RESULT].Status);

        var inProgress = WorkflowRuntime.Create(Snapshots.Default(), _clock);
        Assert.Throws<WorkflowViolationException>(() => inProgress.CompleteReview(true, "alice"));
    }

    [Fact]
    public void Request_info_reopens_the_selfie_station_and_returns_to_review_after_recapture()
    {
        var rt = ToManualReview();
        rt.ReopenForRecapture(RecaptureTarget.SELFIE, "Please retake your selfie in better light", "alice");

        Assert.Equal(SessionStatus.IN_PROGRESS, rt.Status);
        Assert.Equal(VerificationOutcome.PENDING, rt.Outcome);
        Assert.Equal(StationKey.SELFIE_CAPTURE, rt.CurrentStation);
        Assert.Equal(EvidenceType.SELFIE, rt.ExpectedCapture);
        Assert.Null(rt.CurrentDeadline); // no capture deadline while waiting for the applicant
        Assert.Equal(StationStatus.COMPLETED, rt[StationKey.DOCUMENT_VERIFICATION].Status); // earlier stations untouched
        Assert.Equal(StationStatus.PENDING, rt[StationKey.BIOMETRIC_VERIFICATION].Status);
        Assert.Equal(0, rt[StationKey.BIOMETRIC_VERIFICATION].RetriesUsed);
        Assert.Contains("better light", rt.StatusMessage);
        Assert.Contains(rt.NewEvents, e => e.Type == KycEventType.REVIEW_INFO_REQUESTED);
        Assert.Contains(rt.NewEvents, e => e.Type == KycEventType.SESSION_REOPENED);

        rt.RecordCapture(EvidenceType.SELFIE);
        rt.PassAutomaticStation("biometrics ok");
        rt.FinalizeResult([]);
        Assert.Equal(SessionStatus.MANUAL_REVIEW, rt.Status); // reviewer must look again
    }

    [Fact]
    public void Request_info_for_the_document_resets_every_later_station()
    {
        var rt = ToManualReview();
        rt.ReopenForRecapture(RecaptureTarget.DOCUMENT, "The document photo is blurred", "alice");
        Assert.Equal(StationKey.DOCUMENT_CAPTURE, rt.CurrentStation);
        Assert.Equal(EvidenceType.DOCUMENT_FRONT, rt.ExpectedCapture);
        foreach (var key in new[] { StationKey.DOCUMENT_VERIFICATION, StationKey.SELFIE_CAPTURE, StationKey.BIOMETRIC_VERIFICATION, StationKey.VERIFICATION_RESULT })
            Assert.Equal(StationStatus.PENDING, rt[key].Status);
        Assert.Equal(StationStatus.COMPLETED, rt[StationKey.SESSION_INITIALIZATION].Status);
    }

    [Fact]
    public void Request_info_for_a_disabled_station_is_rejected()
    {
        var rt = WorkflowRuntime.Create(Snapshots.Default(s => s.Key is StationKey.SELFIE_CAPTURE or StationKey.BIOMETRIC_VERIFICATION
            ? s with { IsEnabled = false } : s with { AlwaysRequireManualReview = s.Key == StationKey.VERIFICATION_RESULT }), _clock);
        rt.Start(null);
        rt.RecordCapture(EvidenceType.DOCUMENT_FRONT);
        rt.RecordCapture(EvidenceType.DOCUMENT_BACK);
        rt.PassAutomaticStation("ok");
        rt.FinalizeResult([]);
        Assert.Equal(SessionStatus.MANUAL_REVIEW, rt.Status);
        Assert.Equal("STATION_DISABLED",
            Assert.Throws<WorkflowViolationException>(() => rt.ReopenForRecapture(RecaptureTarget.SELFIE, "selfie please", "alice")).Code);
    }
}
