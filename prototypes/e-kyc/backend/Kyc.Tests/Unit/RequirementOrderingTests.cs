using Kyc.API.Models;
using Kyc.API.Services;
using Kyc.API.Services.Workflow;

namespace Kyc.Tests.Unit;

/// <summary>Phase 5 stage 4: cross-requirement order, runtime hooks and progress initialisation (pure logic, no database).</summary>
public class RequirementOrderingTests
{
    private static readonly RequirementSnapshot Aadhaar = Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1);
    private static readonly RequirementSnapshot Pan = Req.Make("PAN_ID", RequiredDocumentType.PAN, 2, sides: [Req.Side("FRONT", 1)]);

    private static readonly SideProgress[] AadhaarDone =
    [
        Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.CAPTURED), Req.P("AADHAAR_ID", "BACK", RequirementSideStatus.CAPTURED),
    ];

    [Fact]
    public void A_later_requirement_cannot_be_captured_before_an_earlier_mandatory_one_is_complete()
    {
        var snap = Req.Snapshot(Aadhaar, Pan);
        var d = RequirementEngine.CanCapture(snap, [], "PAN_ID", "FRONT");
        Assert.False(d.Allowed);
        Assert.Equal("REQUIREMENT_OUT_OF_ORDER", d.Code);
        Assert.True(RequirementEngine.CanCapture(snap, [], "AADHAAR_ID", "FRONT").Allowed);
    }

    [Fact]
    public void Half_finished_earlier_requirement_still_blocks_the_next()
    {
        var snap = Req.Snapshot(Aadhaar, Pan);
        var d = RequirementEngine.CanCapture(snap, [Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.CAPTURED)], "PAN_ID", "FRONT");
        Assert.Equal("REQUIREMENT_OUT_OF_ORDER", d.Code);
    }

    [Fact]
    public void Next_requirement_opens_once_the_earlier_one_is_complete()
    {
        Assert.True(RequirementEngine.CanCapture(Req.Snapshot(Aadhaar, Pan), AadhaarDone, "PAN_ID", "FRONT").Allowed);
    }

    [Fact]
    public void Back_before_front_is_refused_within_a_requirement()
    {
        var d = RequirementEngine.CanCapture(Req.Snapshot(Aadhaar, Pan), [], "AADHAAR_ID", "BACK");
        Assert.Equal("WRONG_SIDE_ORDER", d.Code);
    }

    [Fact]
    public void Optional_earlier_requirement_does_not_block_a_mandatory_later_one()
    {
        var optional = Req.Make("VOTER_ID", RequiredDocumentType.VOTER_ID, 1, required: false);
        var snap = Req.Snapshot(optional, Pan);
        Assert.True(RequirementEngine.CanCapture(snap, [], "PAN_ID", "FRONT").Allowed);
    }

    [Fact]
    public void Either_alternative_may_be_chosen_first_regardless_of_order()
    {
        var passport = Req.Make("PASSPORT_ID", RequiredDocumentType.PASSPORT, 2, group: "PROOF");
        var aadhaar = Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, group: "PROOF");
        var snap = Req.Snapshot(aadhaar, passport);
        Assert.True(RequirementEngine.CanCapture(snap, [], "PASSPORT_ID", "INFO_PAGE").Allowed);
        Assert.True(RequirementEngine.CanCapture(snap, [], "AADHAAR_ID", "FRONT").Allowed);
    }

    [Fact]
    public void Once_one_alternative_is_chosen_the_other_is_refused_and_a_later_requirement_waits_for_the_group()
    {
        var passport = Req.Make("PASSPORT_ID", RequiredDocumentType.PASSPORT, 2, group: "PROOF");
        var aadhaar = Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, group: "PROOF");
        var snap = Req.Snapshot(aadhaar, passport, Req.Make("PAN_ID", RequiredDocumentType.PAN, 3, sides: [Req.Side("FRONT", 1)]));

        var started = new[] { Req.P("PASSPORT_ID", "INFO_PAGE", RequirementSideStatus.CAPTURED) };
        Assert.Equal("ALTERNATIVE_ALREADY_CHOSEN", RequirementEngine.CanCapture(snap, started, "AADHAAR_ID", "FRONT").Code);
        // The group is complete, so the aadhaar member is not-needed and PAN is open.
        Assert.True(RequirementEngine.CanCapture(snap, started, "PAN_ID", "FRONT").Allowed);
        // Group still unsatisfied: PAN stays closed.
        Assert.Equal("REQUIREMENT_OUT_OF_ORDER", RequirementEngine.CanCapture(snap, [], "PAN_ID", "FRONT").Code);
    }

    [Fact]
    public void An_exhausted_alternative_does_not_block_the_other_one()
    {
        var passport = Req.Make("PASSPORT_ID", RequiredDocumentType.PASSPORT, 2, group: "PROOF");
        var aadhaar = Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, group: "PROOF", maxAttempts: 1);
        var snap = Req.Snapshot(aadhaar, passport);
        var failed = new[] { Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.NEEDS_RECAPTURE, attempts: 1) };
        Assert.Equal("ATTEMPTS_EXHAUSTED", RequirementEngine.CanCapture(snap, failed, "AADHAAR_ID", "FRONT").Code);
        Assert.True(RequirementEngine.CanCapture(snap, failed, "PASSPORT_ID", "INFO_PAGE").Allowed);
    }

    [Fact]
    public void A_failed_earlier_requirement_reports_blocked_not_out_of_order()
    {
        var one = Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, maxAttempts: 1);
        var snap = Req.Snapshot(one, Pan);
        var failed = new[] { Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.NEEDS_RECAPTURE, attempts: 1) };
        Assert.Equal("REQUIREMENT_BLOCKED", RequirementEngine.CanCapture(snap, failed, "PAN_ID", "FRONT").Code);
    }

    [Fact]
    public void Recapturing_a_completed_earlier_requirement_stays_allowed_while_a_later_one_is_open()
    {
        var snap = Req.Snapshot(Aadhaar, Pan);
        var progress = AadhaarDone.Append(Req.P("PAN_ID", "FRONT", RequirementSideStatus.CAPTURED)).ToList();
        Assert.True(RequirementEngine.CanCapture(snap, progress, "AADHAAR_ID", "FRONT").Allowed);
    }

    // runtime hooks

    [Fact]
    public void Requirements_runtime_expects_no_evidence_type_capture_and_refuses_the_legacy_path()
    {
        var clock = TimeProvider.System;
        var rt = WorkflowRuntime.Create(Req.Snapshot(Aadhaar, Pan), clock);
        rt.Start(null);
        Assert.True(rt.UsesRequirements);
        Assert.True(rt.DocumentCaptureOpen);
        Assert.Null(rt.ExpectedCapture);
        var ex = Assert.Throws<WorkflowViolationException>(() => rt.EnsureCaptureAllowed(EvidenceType.DOCUMENT_FRONT));
        Assert.Equal("REQUIREMENT_CAPTURE_REQUIRED", ex.Code);
    }

    [Fact]
    public void Legacy_runtime_is_unchanged()
    {
        var legacy = new WorkflowSnapshot(Guid.NewGuid(), 1, "T", "T", DefaultWorkflow.Stations);
        var rt = WorkflowRuntime.Create(legacy, TimeProvider.System);
        rt.Start(null);
        Assert.False(rt.UsesRequirements);
        Assert.Equal(EvidenceType.DOCUMENT_FRONT, rt.ExpectedCapture);
        Assert.Equal("REQUIREMENTS_NOT_ENABLED", Assert.Throws<WorkflowViolationException>(rt.EnsureRequirementCaptureOpen).Code);
    }

    [Fact]
    public void Completing_document_capture_activates_the_next_station()
    {
        var rt = WorkflowRuntime.Create(Req.Snapshot(Aadhaar), TimeProvider.System);
        rt.Start(null);
        rt.RecordRequirementCapture("AADHAAR_ID", "FRONT", 1);
        rt.CompleteDocumentCapture();
        Assert.NotEqual(StationKey.DOCUMENT_CAPTURE, rt.CurrentStation);
        Assert.False(rt.DocumentCaptureOpen);
        Assert.Contains(rt.NewEvents, e => e.Type == KycEventType.REQUIREMENT_SIDE_CAPTURED);
        // Closed: nothing more may be captured.
        Assert.Throws<WorkflowViolationException>(rt.EnsureRequirementCaptureOpen);
    }

    // progress initialisation

    [Fact]
    public void Progress_rows_are_deterministic_one_per_requirement_and_side()
    {
        var snap = Req.Snapshot(Pan, Aadhaar); // order given out of sequence on purpose
        var sessionId = Guid.NewGuid();
        var a = KycSessionService.NewProgressRows(sessionId, snap);
        var b = KycSessionService.NewProgressRows(sessionId, snap);
        Assert.Equal(new[] { "AADHAAR_ID/FRONT", "AADHAAR_ID/BACK", "PAN_ID/FRONT" }, a.Select(r => $"{r.RequirementKey}/{r.SideKey}"));
        Assert.Equal(a.Select(r => (r.RequirementKey, r.SideKey)), b.Select(r => (r.RequirementKey, r.SideKey)));
        Assert.All(a, r => { Assert.Equal(RequirementSideStatus.PENDING, r.Status); Assert.Equal(0, r.AttemptsUsed); Assert.Equal(sessionId, r.KycSessionId); });
        Assert.Equal("AADHAAR", a[0].ExpectedDocumentType);
    }
}
