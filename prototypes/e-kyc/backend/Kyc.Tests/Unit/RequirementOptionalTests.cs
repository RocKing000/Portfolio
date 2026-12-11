using Kyc.API.Models;
using Kyc.API.Services.Workflow;

namespace Kyc.Tests.Unit;

/// <summary>Phase 5 stage 4.1: optional requirements, skip, and alternative groups (starting never satisfies a group).</summary>
public class RequirementOptionalTests
{
    private static readonly RequirementSnapshot Pan = Req.Make("PAN_ID", RequiredDocumentType.PAN, 1, sides: [Req.Side("FRONT", 1)]);
    private static RequirementSnapshot Voter(int order = 2, string? group = null) =>
        Req.Make("VOTER_ID", RequiredDocumentType.VOTER_ID, order, required: false, group: group, sides: [Req.Side("FRONT", 1)]);

    private static SideProgress Done(string req, string side = "FRONT") => Req.P(req, side, RequirementSideStatus.CAPTURED);
    private static SideProgress Skipped(string req, string side = "FRONT") => Req.P(req, side, RequirementSideStatus.SKIPPED, 0);

    // optional requirements

    [Fact]
    public void Mandatory_complete_with_an_open_optional_is_satisfied_but_not_settled()
    {
        var snap = Req.Snapshot(Pan, Voter());
        var e = RequirementEngine.Evaluate(snap, [Done("PAN_ID")]);
        Assert.True(e.Satisfied);
        Assert.False(e.Settled);                                   // the station must stay open
        Assert.Null(e.Next);                                       // nothing mandatory is outstanding
        Assert.Equal(new NextCapture("VOTER_ID", "FRONT"), e.NextOptional);
        Assert.True(RequirementEngine.CanCapture(snap, [Done("PAN_ID")], "VOTER_ID", "FRONT").Allowed);
    }

    [Fact]
    public void Optional_is_not_mandatory_whether_it_comes_before_or_after()
    {
        var before = Req.Snapshot(Voter(order: 1), Req.Make("PAN_ID", RequiredDocumentType.PAN, 2, sides: [Req.Side("FRONT", 1)]));
        var e = RequirementEngine.Evaluate(before, []);
        Assert.Equal(new NextCapture("PAN_ID", "FRONT"), e.Next);  // mandatory first even though the optional is listed first
        Assert.True(RequirementEngine.CanCapture(before, [], "PAN_ID", "FRONT").Allowed);
        Assert.True(RequirementEngine.Evaluate(before, [Done("PAN_ID")]).Satisfied);
    }

    [Theory]
    [InlineData(RequirementSideStatus.CAPTURED)]
    [InlineData(RequirementSideStatus.SKIPPED)]
    public void Complete_or_skipped_optional_settles_the_station(RequirementSideStatus status)
    {
        var e = RequirementEngine.Evaluate(Req.Snapshot(Pan, Voter()), [Done("PAN_ID"), Req.P("VOTER_ID", "FRONT", status, 0)]);
        Assert.True(e.Settled);
        Assert.Null(e.NextOptional);
    }

    [Fact]
    public void Optional_that_ran_out_of_attempts_does_not_block_settlement()
    {
        var voter = Req.Make("VOTER_ID", RequiredDocumentType.VOTER_ID, 2, required: false, maxAttempts: 1, sides: [Req.Side("FRONT", 1)]);
        var e = RequirementEngine.Evaluate(Req.Snapshot(Pan, voter), [Done("PAN_ID"), Req.P("VOTER_ID", "FRONT", RequirementSideStatus.NEEDS_RECAPTURE, 1)]);
        Assert.True(e.Settled);
    }

    [Fact]
    public void A_skipped_requirement_is_reported_skipped_never_complete_and_cannot_be_captured()
    {
        var snap = Req.Snapshot(Pan, Voter());
        var progress = new[] { Done("PAN_ID"), Skipped("VOTER_ID") };
        var item = RequirementEngine.Evaluate(snap, progress).Items.Single(i => i.Requirement.Key == "VOTER_ID");
        Assert.Equal(RequirementState.SKIPPED, item.State);
        Assert.Equal("REQUIREMENT_SKIPPED", RequirementEngine.CanCapture(snap, progress, "VOTER_ID", "FRONT").Code);
    }

    [Fact]
    public void An_open_optional_that_is_half_captured_still_blocks_settlement_until_completed_or_skipped()
    {
        var voter = Req.Make("VOTER_ID", RequiredDocumentType.VOTER_ID, 2, required: false);
        var snap = Req.Snapshot(Pan, voter);
        Assert.False(RequirementEngine.Evaluate(snap, [Done("PAN_ID"), Done("VOTER_ID", "FRONT")]).Settled);
        Assert.True(RequirementEngine.CanSkip(snap, [Done("PAN_ID"), Done("VOTER_ID", "FRONT")], "VOTER_ID").Allowed);
    }

    // skip rules

    [Fact]
    public void Mandatory_requirements_cannot_be_skipped()
        => Assert.Equal("MANDATORY_CANNOT_BE_SKIPPED", RequirementEngine.CanSkip(Req.Snapshot(Pan, Voter()), [], "PAN_ID").Code);

    [Fact]
    public void Optional_requirement_can_be_skipped_before_or_after_mandatory_work()
    {
        var snap = Req.Snapshot(Pan, Voter());
        Assert.True(RequirementEngine.CanSkip(snap, [], "VOTER_ID").Allowed);
        Assert.True(RequirementEngine.CanSkip(snap, [Done("PAN_ID")], "VOTER_ID").Allowed);
    }

    [Fact]
    public void Invalid_skips_are_refused_with_specific_codes()
    {
        var snap = Req.Snapshot(Pan, Voter());
        Assert.Equal("REQUIREMENT_NOT_IN_WORKFLOW", RequirementEngine.CanSkip(snap, [], "NOPE").Code);
        Assert.Equal("REQUIREMENT_ALREADY_COMPLETE", RequirementEngine.CanSkip(snap, [Done("VOTER_ID")], "VOTER_ID").Code);
        Assert.Equal("REQUIREMENT_ALREADY_SKIPPED", RequirementEngine.CanSkip(snap, [Skipped("VOTER_ID")], "VOTER_ID").Code);
    }

    [Fact]
    public void An_optional_alternative_group_can_be_skipped_but_a_covered_member_cannot()
    {
        var aadhaar = Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 2, required: false, group: "EXTRA", sides: [Req.Side("FRONT", 1)]);
        var snap = Req.Snapshot(Pan, aadhaar, Voter(3, "EXTRA"));
        Assert.True(RequirementEngine.CanSkip(snap, [Done("PAN_ID")], "AADHAAR_ID").Allowed);
        // Once one member is complete the other is "not needed": nothing left to skip.
        Assert.Equal("ALTERNATIVE_ALREADY_CHOSEN", RequirementEngine.CanSkip(snap, [Done("PAN_ID"), Done("AADHAAR_ID")], "VOTER_ID").Code);
    }

    [Fact]
    public void A_mandatory_alternative_group_cannot_be_skipped()
    {
        var a = Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, group: "PROOF", sides: [Req.Side("FRONT", 1)]);
        var p = Req.Make("PASSPORT_ID", RequiredDocumentType.PASSPORT, 2, group: "PROOF");
        Assert.Equal("MANDATORY_CANNOT_BE_SKIPPED", RequirementEngine.CanSkip(Req.Snapshot(a, p), [], "PASSPORT_ID").Code);
    }

    // alternative groups: starting never satisfies

    private static WorkflowSnapshot Proof() => Req.Snapshot(
        Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, group: "PROOF"),
        Req.Make("PASSPORT_ID", RequiredDocumentType.PASSPORT, 2, group: "PROOF"));

    [Fact]
    public void Starting_an_alternative_does_not_lock_or_satisfy_the_group()
    {
        var snap = Proof();
        var started = new[] { Done("AADHAAR_ID") }; // front captured, back still missing
        var e = RequirementEngine.Evaluate(snap, started);
        Assert.Equal(RequirementState.IN_PROGRESS, e.Items.Single(i => i.Requirement.Key == "AADHAAR_ID").State);
        Assert.Equal(RequirementState.NOT_STARTED, e.Items.Single(i => i.Requirement.Key == "PASSPORT_ID").State);   // not "not needed"
        Assert.False(e.Satisfied);
        Assert.True(RequirementEngine.CanCapture(snap, started, "PASSPORT_ID", "INFO_PAGE").Allowed);
        Assert.True(RequirementEngine.CanCapture(snap, started, "AADHAAR_ID", "BACK").Allowed);
        Assert.Equal(new NextCapture("AADHAAR_ID", "BACK"), e.Next); // keeps asking for the document in progress
    }

    [Fact]
    public void The_screen_keeps_following_a_later_alternative_the_applicant_started()
    {
        var snap = Req.Snapshot(Req.Make("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, group: "PROOF"),
            Req.Make("DL_ID", RequiredDocumentType.DRIVING_LICENSE, 2, group: "PROOF"));
        var e = RequirementEngine.Evaluate(snap, [Done("DL_ID")]);
        Assert.Equal(new NextCapture("DL_ID", "BACK"), e.Next);
    }

    [Fact]
    public void Another_alternative_becomes_not_needed_only_after_a_member_is_complete()
    {
        var snap = Proof();
        var complete = new[] { Done("PASSPORT_ID", "INFO_PAGE") };
        var e = RequirementEngine.Evaluate(snap, complete);
        Assert.Equal(RequirementState.NOT_NEEDED, e.Items.Single(i => i.Requirement.Key == "AADHAAR_ID").State);
        Assert.Equal("ALTERNATIVE_ALREADY_CHOSEN", RequirementEngine.CanCapture(snap, complete, "AADHAAR_ID", "FRONT").Code);
    }

    [Fact]
    public void A_completed_alternative_that_later_fails_verification_reopens_the_others()
    {
        // Verification failure puts the first alternative back to NEEDS_RECAPTURE: it is no longer complete, so the group is open again.
        var snap = Proof();
        var progress = new[]
        {
            Req.P("AADHAAR_ID", "FRONT", RequirementSideStatus.NEEDS_RECAPTURE, 1), Req.P("AADHAAR_ID", "BACK", RequirementSideStatus.NEEDS_RECAPTURE, 1),
        };
        var e = RequirementEngine.Evaluate(snap, progress);
        Assert.Equal(RequirementState.NOT_STARTED, e.Items.Single(i => i.Requirement.Key == "PASSPORT_ID").State);
        Assert.True(RequirementEngine.CanCapture(snap, progress, "PASSPORT_ID", "INFO_PAGE").Allowed);
        Assert.Equal("AADHAAR_ID", e.Next!.RequirementKey); // the one needing a retake is offered first
    }
}
