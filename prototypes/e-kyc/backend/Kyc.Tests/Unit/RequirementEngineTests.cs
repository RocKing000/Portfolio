using Kyc.API.Models;
using Kyc.API.Services.Workflow;
using Kyc.API.Validators;

namespace Kyc.Tests.Unit;

internal static class Req
{
    public static RequirementSideSnapshot Side(string key, int seq, bool required = true) => new(key, key, null, seq, required);

    public static RequirementSnapshot Make(string key, RequiredDocumentType type, int order, bool required = true, string? group = null,
        int maxAttempts = 2, bool recapture = true, params RequirementSideSnapshot[] sides) => new(
        key, key, type, required, order, null, group, null, null, recapture, maxAttempts, type.ToString(), [], "STANDARD",
        sides.Length > 0 ? sides : type == RequiredDocumentType.PASSPORT ? [Side("INFO_PAGE", 1)] : [Side("FRONT", 1), Side("BACK", 2)]);

    public static WorkflowSnapshot Snapshot(params RequirementSnapshot[] reqs) =>
        new(Guid.NewGuid(), 1, "T", "T", DefaultWorkflow.Stations, 2, reqs);

    public static SideProgress P(string req, string side, RequirementSideStatus status, int attempts = 1) => new(req, side, status, attempts);
}

public class RequirementEngineTests
{
    private static readonly RequirementSnapshot Aadhaar = Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1);
    private static readonly RequirementSnapshot Pan = Req.Make("PAN_ID", RequiredDocumentType.PAN, 2, sides: [Req.Side("FRONT", 1)]);
    private static readonly RequirementSnapshot Passport = Req.Make("PASSPORT_ID", RequiredDocumentType.PASSPORT, 3);

    [Fact]
    public void Legacy_snapshot_has_no_requirements()
    {
        var legacy = new WorkflowSnapshot(Guid.NewGuid(), 1, "T", "T", DefaultWorkflow.Stations);
        Assert.False(legacy.UsesRequirements);
        Assert.True(Req.Snapshot(Aadhaar).UsesRequirements);
    }

    [Fact]
    public void Sequence_follows_display_order_then_side_order()
    {
        var snap = Req.Snapshot(Pan, Aadhaar); // given out of order on purpose
        var e = RequirementEngine.Evaluate(snap, []);
        Assert.Equal(new NextCapture("AADHAAR_ID", "FRONT"), e.Next);
        Assert.False(e.Satisfied);

        e = RequirementEngine.Evaluate(snap, [Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.CAPTURED)]);
        Assert.Equal(new NextCapture("AADHAAR_ID", "BACK"), e.Next);

        e = RequirementEngine.Evaluate(snap, [Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.CAPTURED), Req.P("AADHAAR_ID", "BACK", RequirementSideStatus.CAPTURED)]);
        Assert.Equal(new NextCapture("PAN_ID", "FRONT"), e.Next);
        Assert.Equal(RequirementState.COMPLETE, e.Items.Single(i => i.Requirement.Key == "AADHAAR_ID").State);
    }

    [Fact]
    public void All_mandatory_requirements_done_means_satisfied_and_progress_is_100()
    {
        var snap = Req.Snapshot(Aadhaar, Pan);
        var e = RequirementEngine.Evaluate(snap,
        [
            Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.VERIFIED), Req.P("AADHAAR_ID", "BACK", RequirementSideStatus.CAPTURED),
            Req.P("PAN_ID", "FRONT", RequirementSideStatus.CAPTURED),
        ]);
        Assert.True(e.Satisfied);
        Assert.Null(e.Next);
        Assert.Equal(100, e.PercentComplete);
    }

    [Fact]
    public void Evidence_for_one_requirement_never_satisfies_another()
    {
        var snap = Req.Snapshot(Aadhaar, Req.Make("DL_ID", RequiredDocumentType.DRIVING_LICENSE, 2));
        // AADHAAR FRONT+BACK captured; the DL (same side names) is untouched.
        var e = RequirementEngine.Evaluate(snap, [Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.CAPTURED), Req.P("AADHAAR_ID", "BACK", RequirementSideStatus.CAPTURED)]);
        Assert.Equal(RequirementState.NOT_STARTED, e.Items.Single(i => i.Requirement.Key == "DL_ID").State);
        Assert.Equal(new NextCapture("DL_ID", "FRONT"), e.Next);
        Assert.False(e.Satisfied);
    }

    [Fact]
    public void Optional_requirement_does_not_block()
    {
        var snap = Req.Snapshot(Aadhaar, Req.Make("PAN_ID", RequiredDocumentType.PAN, 2, required: false, sides: [Req.Side("FRONT", 1)]));
        var e = RequirementEngine.Evaluate(snap, [Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.CAPTURED), Req.P("AADHAAR_ID", "BACK", RequirementSideStatus.CAPTURED)]);
        Assert.True(e.Satisfied);
    }

    [Fact]
    public void Optional_side_does_not_block_completion()
    {
        var pan = Req.Make("PAN_ID", RequiredDocumentType.PAN, 1, sides: [Req.Side("FRONT", 1), Req.Side("BACK", 2, required: false)]);
        var e = RequirementEngine.Evaluate(Req.Snapshot(pan), [Req.P("PAN_ID", "FRONT", RequirementSideStatus.CAPTURED)]);
        Assert.True(e.Satisfied);
    }

    // alternatives

    private static WorkflowSnapshot AadhaarOrPassport() => Req.Snapshot(
        Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, group: "PROOF"),
        Req.Make("PASSPORT_ID", RequiredDocumentType.PASSPORT, 2, group: "PROOF"),
        Req.Make("PAN_ID", RequiredDocumentType.PAN, 3, sides: [Req.Side("FRONT", 1)]));

    [Fact]
    public void Completing_one_alternative_satisfies_the_group_and_others_stop_being_outstanding()
    {
        var snap = AadhaarOrPassport();
        var e = RequirementEngine.Evaluate(snap, [Req.P("PASSPORT_ID", "INFO_PAGE", RequirementSideStatus.CAPTURED)]);
        Assert.Equal(RequirementState.COMPLETE, e.Items.Single(i => i.Requirement.Key == "PASSPORT_ID").State);
        Assert.Equal(RequirementState.NOT_NEEDED, e.Items.Single(i => i.Requirement.Key == "AADHAAR_ID").State);
        Assert.Equal(new NextCapture("PAN_ID", "FRONT"), e.Next); // Aadhaar is not asked for
        e = RequirementEngine.Evaluate(snap, [Req.P("PASSPORT_ID", "INFO_PAGE", RequirementSideStatus.CAPTURED), Req.P("PAN_ID", "FRONT", RequirementSideStatus.CAPTURED)]);
        Assert.True(e.Satisfied);
    }

    [Fact]
    public void Unstarted_group_offers_the_first_alternative_first()
    {
        var e = RequirementEngine.Evaluate(AadhaarOrPassport(), []);
        Assert.Equal(new NextCapture("AADHAAR_ID", "FRONT"), e.Next);
    }

    [Fact]
    public void Starting_an_alternative_does_not_lock_the_other_but_a_complete_one_does()
    {
        // Stage 4.1 correction: this test used to assert that merely starting a member made the others "already chosen".
        var snap = AadhaarOrPassport();
        var progress = new[] { Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.CAPTURED) };
        Assert.True(RequirementEngine.CanCapture(snap, progress, "PASSPORT_ID", "INFO_PAGE").Allowed);
        Assert.True(RequirementEngine.CanCapture(snap, progress, "AADHAAR_ID", "BACK").Allowed);
        var complete = new[] { Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.CAPTURED), Req.P("AADHAAR_ID", "BACK", RequirementSideStatus.CAPTURED) };
        var decision = RequirementEngine.CanCapture(snap, complete, "PASSPORT_ID", "INFO_PAGE");
        Assert.False(decision.Allowed);
        Assert.Equal("ALTERNATIVE_ALREADY_CHOSEN", decision.Code);
    }

    [Fact]
    public void Failed_alternative_leaves_the_other_available()
    {
        var snap = AadhaarOrPassport();
        var progress = new[] { Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.NEEDS_RECAPTURE, attempts: 2) };
        var e = RequirementEngine.Evaluate(snap, progress);
        Assert.Equal(RequirementState.FAILED, e.Items.Single(i => i.Requirement.Key == "AADHAAR_ID").State);
        Assert.False(e.Blocked);
        Assert.True(RequirementEngine.CanCapture(snap, progress, "PASSPORT_ID", "INFO_PAGE").Allowed);
        Assert.Equal(new NextCapture("PASSPORT_ID", "INFO_PAGE"), e.Next);
    }

    [Fact]
    public void Exhausted_requirement_with_no_alternative_blocks_the_journey()
    {
        var snap = Req.Snapshot(Aadhaar);
        var e = RequirementEngine.Evaluate(snap, [Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.NEEDS_RECAPTURE, attempts: 2)]);
        Assert.True(e.Blocked);
        Assert.False(e.Satisfied);
        Assert.Null(e.Next);
    }

    [Fact]
    public void Group_with_all_members_optional_never_blocks()
    {
        var snap = Req.Snapshot(Req.Make("PAN_ID", RequiredDocumentType.PAN, 1, sides: [Req.Side("FRONT", 1)]),
            Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 2, required: false, group: "PROOF"),
            Req.Make("PASSPORT_ID", RequiredDocumentType.PASSPORT, 3, required: false, group: "PROOF"));
        var e = RequirementEngine.Evaluate(snap, [Req.P("PAN_ID", "FRONT", RequirementSideStatus.CAPTURED)]);
        Assert.True(e.Satisfied);
    }

    // CanCapture

    [Fact]
    public void Unknown_requirement_or_side_is_refused()
    {
        var snap = Req.Snapshot(Aadhaar);
        Assert.Equal("REQUIREMENT_NOT_IN_WORKFLOW", RequirementEngine.CanCapture(snap, [], "PAN_ID", "FRONT").Code);
        Assert.Equal("SIDE_NOT_IN_REQUIREMENT", RequirementEngine.CanCapture(snap, [], "AADHAAR_ID", "INFO_PAGE").Code);
    }

    [Fact]
    public void Skipping_ahead_to_the_back_is_refused()
    {
        var snap = Req.Snapshot(Aadhaar);
        var d = RequirementEngine.CanCapture(snap, [], "AADHAAR_ID", "BACK");
        Assert.Equal("WRONG_SIDE_ORDER", d.Code);
        Assert.True(RequirementEngine.CanCapture(snap, [], "AADHAAR_ID", "FRONT").Allowed);
    }

    [Fact]
    public void Optional_earlier_side_does_not_block_a_later_side()
    {
        var doc = Req.Make("DL_ID", RequiredDocumentType.DRIVING_LICENSE, 1, sides: [Req.Side("FRONT", 1, required: false), Req.Side("BACK", 2)]);
        // The first side must be mandatory per the validator, but the engine itself only honours the flags it is given.
        Assert.True(RequirementEngine.CanCapture(Req.Snapshot(doc), [], "DL_ID", "BACK").Allowed);
    }

    [Fact]
    public void Attempt_limit_is_enforced_per_side_independently()
    {
        var snap = Req.Snapshot(Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, maxAttempts: 2));
        var progress = new[]
        {
            Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.CAPTURED, attempts: 1),
            Req.P("AADHAAR_ID", "BACK", RequirementSideStatus.NEEDS_RECAPTURE, attempts: 1),
        };
        Assert.True(RequirementEngine.CanCapture(snap, progress, "AADHAAR_ID", "BACK").Allowed);
        progress[1] = Req.P("AADHAAR_ID", "BACK", RequirementSideStatus.NEEDS_RECAPTURE, attempts: 2);
        var d = RequirementEngine.CanCapture(snap, progress, "AADHAAR_ID", "BACK");
        Assert.Equal("ATTEMPTS_EXHAUSTED", d.Code);
    }

    [Fact]
    public void Voluntary_retake_needs_recapture_allowed()
    {
        var yes = Req.Snapshot(Req.Make("PAN_ID", RequiredDocumentType.PAN, 1, recapture: true, sides: [Req.Side("FRONT", 1)]));
        var no = Req.Snapshot(Req.Make("PAN_ID", RequiredDocumentType.PAN, 1, maxAttempts: 1, recapture: false, sides: [Req.Side("FRONT", 1)]));
        var captured = new[] { Req.P("PAN_ID", "FRONT", RequirementSideStatus.CAPTURED, attempts: 1) };
        Assert.True(RequirementEngine.CanCapture(yes, captured, "PAN_ID", "FRONT").Allowed);
        Assert.False(RequirementEngine.CanCapture(no, captured, "PAN_ID", "FRONT").Allowed);
    }

    [Fact]
    public void Side_waiting_for_a_reviewer_is_locked()
    {
        var snap = Req.Snapshot(Aadhaar);
        var d = RequirementEngine.CanCapture(snap, [Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.MANUAL_REVIEW)], "AADHAAR_ID", "FRONT");
        Assert.Equal("SIDE_LOCKED", d.Code);
    }

    [Fact]
    public void Recapture_request_takes_priority_as_the_next_action()
    {
        var snap = Req.Snapshot(Aadhaar);
        var e = RequirementEngine.Evaluate(snap, [Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.NEEDS_RECAPTURE)]);
        Assert.Equal(new NextCapture("AADHAAR_ID", "FRONT"), e.Next);
        Assert.Equal(RequirementState.NEEDS_RECAPTURE, e.Items[0].State);
    }

    [Fact]
    public void Evaluation_is_deterministic()
    {
        var snap = AadhaarOrPassport();
        var progress = new[] { Req.P("PASSPORT_ID", "INFO_PAGE", RequirementSideStatus.CAPTURED) };
        Assert.Equal(RequirementEngine.Evaluate(snap, progress).Next, RequirementEngine.Evaluate(snap, progress).Next);
    }
}

public class WorkflowRequirementValidatorTests
{
    private static RequirementValidationResult Run(bool allowAny = false, params RequirementSnapshot[] reqs) =>
        WorkflowRequirementValidator.Validate(reqs, DefaultWorkflow.Stations, allowAny);

    private static RequirementSnapshot Good(string key = "AADHAAR_ID", RequiredDocumentType t = RequiredDocumentType.AADHAAR, int order = 1) => Req.Make(key, t, order);

    [Fact] public void Valid_aadhaar_pan_passport_workflow_passes()
    {
        var r = Run(false, Good(), Req.Make("PAN_ID", RequiredDocumentType.PAN, 2, sides: [Req.Side("FRONT", 1)]), Req.Make("PASSPORT_ID", RequiredDocumentType.PASSPORT, 3,
            sides: [Req.Side("INFO_PAGE", 1), Req.Side("ADDRESS_PAGE", 2)]));
        Assert.True(r.IsValid, string.Join("; ", r.Errors.Select(e => e.Message)));
    }

    [Fact] public void Empty_requirement_set_is_rejected() => Assert.False(Run().IsValid);

    [Fact] public void Duplicate_keys_and_orders_are_rejected()
    {
        var r = Run(false, Good(), Good());
        Assert.Contains(r.Errors, e => e.Field == "requirements.key");
        Assert.Contains(r.Errors, e => e.Field == "requirements.displayOrder");
    }

    [Fact] public void ANY_SUPPORTED_is_refused_for_new_workflows_but_allowed_as_single_legacy_requirement()
    {
        var any = Req.Make("ANY_ID", RequiredDocumentType.ANY_SUPPORTED, 1);
        Assert.Contains(Run(false, any).Errors, e => e.Field.EndsWith(".documentType"));
        Assert.True(Run(true, any).IsValid);
        Assert.False(Run(true, any, Good("PAN_ID", RequiredDocumentType.PAN, 2)).IsValid); // not alongside others
    }

    [Fact] public void Invalid_side_for_document_type_is_rejected()
    {
        var bad = Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, sides: [Req.Side("INFO_PAGE", 1)]);
        Assert.Contains(Run(false, bad).Errors, e => e.Message.Contains("not valid for AADHAAR"));
    }

    [Fact] public void First_side_must_be_mandatory_primary_side()
    {
        var bad = Req.Make("PASSPORT_ID", RequiredDocumentType.PASSPORT, 1, sides: [Req.Side("ADDRESS_PAGE", 1), Req.Side("INFO_PAGE", 2)]);
        Assert.False(Run(false, bad).IsValid);
        var optionalFirst = Req.Make("PASSPORT_ID", RequiredDocumentType.PASSPORT, 1, sides: [Req.Side("INFO_PAGE", 1, required: false)]);
        Assert.False(Run(false, optionalFirst).IsValid);
    }

    [Fact] public void A_passport_requirement_without_a_mandatory_address_page_cannot_be_published()
    {
        foreach (var sides in new[] { new[] { Req.Side("INFO_PAGE", 1) }, new[] { Req.Side("INFO_PAGE", 1), Req.Side("ADDRESS_PAGE", 2, required: false) } })
            Assert.Contains(Run(false, Req.Make("PASSPORT_ID", RequiredDocumentType.PASSPORT, 1, sides: sides)).Errors,
                e => e.Message.Contains("both pages"));
    }

    [Fact] public void Alternative_group_rules()
    {
        Assert.Contains(Run(false, Req.Make("A", RequiredDocumentType.AADHAAR, 1, group: "PROOF")).Errors, e => e.Message.Contains("at least two"));
        var mixed = Run(false, Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, group: "PROOF"), Req.Make("PASSPORT_ID", RequiredDocumentType.PASSPORT, 2, required: false, group: "PROOF"));
        Assert.Contains(mixed.Errors, e => e.Message.Contains("all be mandatory or all optional"));
        var ok = Run(false, Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, group: "PROOF"), Req.Make("PASSPORT_ID", RequiredDocumentType.PASSPORT, 2, group: "PROOF",
            sides: [Req.Side("INFO_PAGE", 1), Req.Side("ADDRESS_PAGE", 2)]));
        Assert.True(ok.IsValid);
    }

    [Fact] public void Attempt_and_recapture_rules()
    {
        Assert.False(Run(false, Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, maxAttempts: 9)).IsValid);
        Assert.False(Run(false, Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, maxAttempts: 2, recapture: false)).IsValid);
        Assert.True(Run(false, Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, maxAttempts: 1, recapture: false)).IsValid);
    }

    [Fact] public void Thresholds_may_only_tighten_the_station_minimum()
    {
        var floor = DefaultWorkflow.Stations.Single(s => s.Key == StationKey.DOCUMENT_VERIFICATION).MinConfidence;
        var low = Good() with { MinOcrConfidence = floor - 0.05m };
        var high = Good() with { MinOcrConfidence = floor + 0.05m };
        Assert.False(Run(false, low).IsValid);
        Assert.True(Run(false, high).IsValid);
        Assert.False(Run(false, Good() with { MinImageQuality = 0.2m }).IsValid);
    }

    [Fact] public void Profile_must_match_the_document_type_and_policy_must_be_known()
    {
        Assert.False(Run(false, Good() with { OcrProfile = "PAN" }).IsValid);
        Assert.False(Run(false, Good() with { ValidationPolicy = "SKIP_EXPIRY" }).IsValid);
        Assert.True(Run(false, Good() with { ValidationPolicy = "ALWAYS_MANUAL_REVIEW" }).IsValid);
    }

    [Fact] public void Requires_ocr_enabled_for_document_specific_processing()
    {
        var stations = DefaultWorkflow.Stations.Select(s => s.Key == StationKey.DOCUMENT_VERIFICATION ? s with { OcrEnabled = false } : s).ToList();
        var r = WorkflowRequirementValidator.Validate([Good()], stations, false);
        Assert.Contains(r.Errors, e => e.Field == "DOCUMENT_VERIFICATION.ocrEnabled");
    }

    [Fact] public void At_least_one_requirement_must_be_mandatory()
        => Assert.False(Run(false, Req.Make("PAN_ID", RequiredDocumentType.PAN, 1, required: false, sides: [Req.Side("FRONT", 1)])).IsValid);

    [Fact] public void Bad_keys_and_field_names_are_rejected()
    {
        Assert.False(Run(false, Good("aadhaar id")).IsValid);
        Assert.False(Run(false, Good() with { RequiredFields = ["name; DROP"] }).IsValid);
        Assert.True(Run(false, Good() with { RequiredFields = ["name", "date_of_birth"] }).IsValid);
    }
}
