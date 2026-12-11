using Kyc.API.Models;
using Kyc.API.Services.Workflow;

namespace Kyc.Tests.Unit;

public class WorkflowRuntimeTests
{
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero));

    private WorkflowRuntime Started(WorkflowSnapshot? snapshot = null)
    {
        var rt = WorkflowRuntime.Create(snapshot ?? Snapshots.Default(), _clock);
        rt.Start(null);
        return rt;
    }

    private static List<KycEventType> Types(WorkflowRuntime rt) => rt.NewEvents.Select(e => e.Type).ToList();

    [Fact]
    public void Create_activates_session_initialization_and_records_creation()
    {
        var rt = WorkflowRuntime.Create(Snapshots.Default(), _clock);
        Assert.Equal(SessionStatus.CREATED, rt.Status);
        Assert.Equal(StationKey.SESSION_INITIALIZATION, rt.CurrentStation);
        Assert.Equal(StationStatus.ACTIVE, rt[StationKey.SESSION_INITIALIZATION].Status);
        Assert.All(rt.Progress.Skip(1), p => Assert.Equal(StationStatus.PENDING, p.Status));
        Assert.Equal(KycEventType.SESSION_CREATED, rt.NewEvents[0].Type);
        Assert.Null(rt.ExpectedCapture);
    }

    [Fact]
    public void Start_moves_to_document_capture_and_expects_front()
    {
        var rt = Started();
        Assert.Equal(SessionStatus.IN_PROGRESS, rt.Status);
        Assert.Equal(StationKey.DOCUMENT_CAPTURE, rt.CurrentStation);
        Assert.Equal(EvidenceType.DOCUMENT_FRONT, rt.ExpectedCapture);
        Assert.Contains(KycEventType.CAMERA_INITIALIZED, Types(rt));
        Assert.Contains(KycEventType.SESSION_STARTED, Types(rt));
        Assert.Contains(KycEventType.DOCUMENT_CAPTURE_STARTED, Types(rt));
    }

    [Fact]
    public void Start_twice_is_rejected()
    {
        var rt = Started();
        var ex = Assert.Throws<WorkflowViolationException>(() => rt.Start(null));
        Assert.Equal("SESSION_ALREADY_STARTED", ex.Code);
    }

    [Theory]
    [InlineData(EvidenceType.SELFIE)]
    [InlineData(EvidenceType.DOCUMENT_BACK)]
    public void Captures_out_of_order_are_rejected(EvidenceType type)
    {
        var rt = Started();
        var ex = Assert.Throws<WorkflowViolationException>(() => rt.RecordCapture(type));
        Assert.Equal("CAPTURE_OUT_OF_ORDER", ex.Code);
    }

    [Fact]
    public void Capture_before_start_is_rejected()
    {
        var rt = WorkflowRuntime.Create(Snapshots.Default(), _clock);
        var ex = Assert.Throws<WorkflowViolationException>(() => rt.RecordCapture(EvidenceType.DOCUMENT_FRONT));
        Assert.Equal("CAPTURE_NOT_EXPECTED", ex.Code);
    }

    [Fact]
    public void Front_and_back_complete_capture_and_activate_verification()
    {
        var rt = Started();
        rt.RecordCapture(EvidenceType.DOCUMENT_FRONT);
        Assert.Equal(EvidenceType.DOCUMENT_BACK, rt.ExpectedCapture);
        rt.RecordCapture(EvidenceType.DOCUMENT_BACK);
        Assert.Equal(StationStatus.COMPLETED, rt[StationKey.DOCUMENT_CAPTURE].Status);
        Assert.Equal(StationKey.DOCUMENT_VERIFICATION, rt.CurrentStation);
        Assert.True(rt.RequiresProcessing);
    }

    [Fact]
    public void Back_side_not_required_completes_after_front()
    {
        var rt = Started(Snapshots.Default(s => s.Key == StationKey.DOCUMENT_CAPTURE ? s with { RequireBackSide = false } : s));
        rt.RecordCapture(EvidenceType.DOCUMENT_FRONT);
        Assert.Equal(StationKey.DOCUMENT_VERIFICATION, rt.CurrentStation);
    }

    [Fact]
    public void Happy_path_ends_with_demo_passed_never_verified()
    {
        var rt = Started();
        rt.RecordCapture(EvidenceType.DOCUMENT_FRONT);
        rt.RecordCapture(EvidenceType.DOCUMENT_BACK);
        rt.PassAutomaticStation("ok");
        Assert.Equal(StationKey.SELFIE_CAPTURE, rt.CurrentStation);
        rt.RecordCapture(EvidenceType.SELFIE);
        rt.PassAutomaticStation("ok");
        Assert.Equal(StationKey.VERIFICATION_RESULT, rt.CurrentStation);
        rt.FinalizeResult();

        Assert.Equal(SessionStatus.COMPLETED, rt.Status);
        Assert.Equal(VerificationOutcome.DEMO_PASSED, rt.Outcome);
        Assert.True(rt.IsTerminal);
        Assert.Equal(100, rt.ProgressPercent);
        Assert.All(rt.Progress, p => Assert.Equal(StationStatus.COMPLETED, p.Status));
        Assert.Contains(KycEventType.KYC_COMPLETED, Types(rt));
        Assert.DoesNotContain("VERIFIED", Enum.GetNames<VerificationOutcome>());
    }

    [Fact]
    public void Verification_failure_with_retries_left_returns_to_capture()
    {
        var rt = Started();
        rt.RecordCapture(EvidenceType.DOCUMENT_FRONT);
        rt.RecordCapture(EvidenceType.DOCUMENT_BACK);

        var resolution = rt.FailAutomaticStation("Blurry");

        Assert.Equal(FailureResolution.RetryScheduled, resolution);
        Assert.Equal(StationKey.DOCUMENT_CAPTURE, rt.CurrentStation);
        Assert.Equal(EvidenceType.DOCUMENT_FRONT, rt.ExpectedCapture);
        Assert.Equal(1, rt[StationKey.DOCUMENT_VERIFICATION].RetriesUsed);
        Assert.Equal(StationStatus.PENDING, rt[StationKey.DOCUMENT_VERIFICATION].Status);
        Assert.Contains(KycEventType.RETRY_REQUIRED, Types(rt));
    }

    [Fact]
    public void Exhausted_retries_with_manual_review_action_continues_journey_flagged()
    {
        var rt = Started(Snapshots.Default(s => s.Key == StationKey.DOCUMENT_VERIFICATION ? s with { MaxRetries = 0 } : s));
        rt.RecordCapture(EvidenceType.DOCUMENT_FRONT);
        rt.RecordCapture(EvidenceType.DOCUMENT_BACK);

        Assert.Equal(FailureResolution.ManualReview, rt.FailAutomaticStation("Unreadable"));
        Assert.Equal(StationStatus.MANUAL_REVIEW, rt[StationKey.DOCUMENT_VERIFICATION].Status);
        Assert.Equal(StationKey.SELFIE_CAPTURE, rt.CurrentStation);

        rt.RecordCapture(EvidenceType.SELFIE);
        rt.PassAutomaticStation("ok");
        rt.FinalizeResult();
        Assert.Equal(SessionStatus.MANUAL_REVIEW, rt.Status);
        Assert.Equal(VerificationOutcome.MANUAL_REVIEW, rt.Outcome);
        Assert.Contains(KycEventType.MANUAL_REVIEW_REQUIRED, Types(rt));
    }

    [Fact]
    public void Exhausted_retries_with_fail_action_fails_session()
    {
        var rt = Started(Snapshots.Default(s => s.Key == StationKey.BIOMETRIC_VERIFICATION
            ? s with { MaxRetries = 0, FailureAction = FailureAction.FAIL_SESSION } : s));
        rt.RecordCapture(EvidenceType.DOCUMENT_FRONT);
        rt.RecordCapture(EvidenceType.DOCUMENT_BACK);
        rt.PassAutomaticStation("ok");
        rt.RecordCapture(EvidenceType.SELFIE);

        Assert.Equal(FailureResolution.SessionFailed, rt.FailAutomaticStation("No match"));
        Assert.Equal(SessionStatus.FAILED, rt.Status);
        Assert.Equal(VerificationOutcome.DEMO_FAILED, rt.Outcome);
        Assert.Equal(StationStatus.FAILED, rt[StationKey.BIOMETRIC_VERIFICATION].Status);
        Assert.Equal(StationStatus.FAILED, rt[StationKey.VERIFICATION_RESULT].Status);
        Assert.Contains(KycEventType.KYC_FAILED, Types(rt));
        Assert.Throws<WorkflowViolationException>(() => rt.Cancel("late"));
    }

    [Fact]
    public void Disabled_stations_are_skipped_in_fixed_order()
    {
        var rt = Started(Snapshots.Default(s => s.Key is StationKey.SELFIE_CAPTURE or StationKey.BIOMETRIC_VERIFICATION
            ? s with { IsEnabled = false } : s));
        rt.RecordCapture(EvidenceType.DOCUMENT_FRONT);
        rt.RecordCapture(EvidenceType.DOCUMENT_BACK);
        rt.PassAutomaticStation("ok");

        Assert.Equal(StationKey.VERIFICATION_RESULT, rt.CurrentStation);
        Assert.Equal(StationStatus.SKIPPED, rt[StationKey.SELFIE_CAPTURE].Status);
        Assert.Equal(StationStatus.SKIPPED, rt[StationKey.BIOMETRIC_VERIFICATION].Status);
        Assert.Contains(KycEventType.STATION_SKIPPED, Types(rt));
    }

    [Fact]
    public void Document_capture_timeout_restarts_then_accepts_only_a_request_for_a_person()
    {
        var rt = Started(Snapshots.Default(s => s.Key == StationKey.DOCUMENT_CAPTURE ? s with { MaxRetries = 1, TimeoutSeconds = 60 } : s));
        Assert.False(rt.CheckTimeout());

        _clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(rt.CheckTimeout());
        Assert.Equal(SessionStatus.IN_PROGRESS, rt.Status);
        Assert.Equal(1, rt[StationKey.DOCUMENT_CAPTURE].RetriesUsed);
        Assert.Contains(KycEventType.STATION_TIMEOUT, Types(rt));

        _clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(rt.CheckTimeout());
        Assert.Equal(SessionStatus.IN_PROGRESS, rt.Status);
        Assert.True(rt.CaptureTimedOut);
        Assert.Null(rt.CurrentDeadline);
        Assert.Equal("STATION_TIMED_OUT", Assert.Throws<WorkflowViolationException>(rt.EnsureNotTimedOut).Code);

        // No further retry and no new deadline, however long or often it is asked.
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.False(rt.CheckTimeout());
        Assert.Equal(1, rt[StationKey.DOCUMENT_CAPTURE].RetriesUsed);
    }

    [Fact]
    public void Another_capture_station_still_fails_when_its_retries_are_exhausted()
    {
        var rt = Started(Snapshots.Default(s => s.Key == StationKey.DOCUMENT_CAPTURE ? s with { IsEnabled = false }
            : s.Key == StationKey.DOCUMENT_VERIFICATION ? s with { IsEnabled = false }
            : s.Key == StationKey.SELFIE_CAPTURE ? s with { MaxRetries = 0, TimeoutSeconds = 60 } : s));
        _clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(rt.CheckTimeout());
        Assert.Equal(SessionStatus.FAILED, rt.Status);
        Assert.Contains(KycEventType.KYC_FAILED, Types(rt));
    }

    [Fact]
    public void Processing_error_keeps_station_active_for_retry()
    {
        var rt = Started();
        rt.RecordCapture(EvidenceType.DOCUMENT_FRONT);
        rt.RecordCapture(EvidenceType.DOCUMENT_BACK);
        rt.RecordProcessingError("down");
        Assert.True(rt.RequiresProcessing);
        Assert.Equal(StationStatus.ACTIVE, rt[StationKey.DOCUMENT_VERIFICATION].Status);
        Assert.Contains(KycEventType.PROCESSING_ERROR, Types(rt));
    }

    [Fact]
    public void Always_manual_review_policy_routes_to_review()
    {
        var rt = Started(Snapshots.Default(s => s.Key == StationKey.VERIFICATION_RESULT ? s with { AlwaysRequireManualReview = true } : s));
        rt.RecordCapture(EvidenceType.DOCUMENT_FRONT);
        rt.RecordCapture(EvidenceType.DOCUMENT_BACK);
        rt.PassAutomaticStation("ok");
        rt.RecordCapture(EvidenceType.SELFIE);
        rt.PassAutomaticStation("ok");
        rt.FinalizeResult();
        Assert.Equal(VerificationOutcome.MANUAL_REVIEW, rt.Outcome);
    }

    [Fact]
    public void Cancel_marks_session_cancelled()
    {
        var rt = Started();
        rt.Cancel("user");
        Assert.Equal(SessionStatus.CANCELLED, rt.Status);
        Assert.Equal(VerificationOutcome.CANCELLED, rt.Outcome);
        Assert.Contains(KycEventType.SESSION_CANCELLED, Types(rt));
        Assert.Throws<WorkflowViolationException>(() => rt.RecordCapture(EvidenceType.DOCUMENT_FRONT));
    }
}
