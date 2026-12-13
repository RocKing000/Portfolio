using System.Net;
using System.Net.Http.Json;
using Kyc.API.DTOs;
using Kyc.API.Models;
using Microsoft.EntityFrameworkCore;

namespace Kyc.Tests.Integration;

/// <summary>Assisted capture, exhausted attempts and review routing for requirement sessions.</summary>
public partial class RequirementCaptureTests
{
    private static readonly Dictionary<string, string> Assisted = new() { ["captureMethod"] = "ASSISTED_REVIEW" };

    /// <summary>One-step approval: only the licence rule is expected to answer it, since other checks need two reviewers.</summary>
    private static Task<HttpResponseMessage> Approve(HttpClient staff, Guid id) => staff.ReviewAsync(id, ReviewAction.APPROVE);

    [Fact]
    public async Task Asking_a_person_stores_the_picture_unread_and_can_only_end_in_review()
    {
        var admin = await AdminAsync();
        await UseWorkflowAsync(admin, R("PAN_DOC", RequiredDocumentType.PAN, 1));
        try
        {
            var (state, client) = await StartedAsync();
            // Whatever the check finds, a request for a person is accepted and nothing is retried.
            factory.Processing.CaptureIssues = ["BLURRY", "NO_DOCUMENT_TEXT"];
            var r = await OkAsync(await CapReqAsync(client, state.Id, "PAN_DOC", "FRONT", 0, extra: Assisted));
            factory.Processing.CaptureIssues = [];

            Assert.True(r.Session.ManualReviewRequired);
            Assert.Equal(StationKey.SELFIE_CAPTURE, r.Session.CurrentStation);
            var item = r.Requirements.Requirements.Single();
            Assert.Equal(("UNVERIFIED", "MANUAL_REVIEW"), (item.State, item.ProcessingStatus));
            Assert.Equal("ASSISTED_CAPTURE", item.Sides[0].LastReasonCode);

            (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).EnsureSuccessStatusCode();
            var final = await (await client.GetAsync($"/api/kyc/sessions/{state.Id}")).ReadAsync<SessionStateDto>();
            if (final.Status == SessionStatus.IN_PROGRESS)
                final = await (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/process", new { })).ReadAsync<SessionStateDto>();
            Assert.Equal(SessionStatus.MANUAL_REVIEW, final.Status);
            await WithDbAsync(async db =>
            {
                Assert.Equal(0, await db.DocumentOcrResults.CountAsync(x => x.KycSessionId == state.Id)); // nothing was read or inferred
                Assert.Equal(1, await db.CapturedEvidence.CountAsync(e => e.KycSessionId == state.Id && e.RequirementKey == "PAN_DOC" && e.DeletedAt == null));
                var asked = await db.KycSessionEvents.SingleAsync(e => e.KycSessionId == state.Id && e.EventType == KycEventType.ASSISTED_REVIEW_REQUESTED);
                Assert.Contains("BLURRY", asked.DataJson);
                return 0;
            });
            // A reviewer decides, and must say why.
            var staff = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
            Assert.Equal(HttpStatusCode.BadRequest, (await factory.ApproveByExceptionAsync(staff, state.Id, "")).StatusCode);
            // A mandatory page its requirement no longer holds: nothing to approve until it is there again.
            Task<Guid?> Hold(Guid? evidenceId) => WithDbAsync(async db =>
            {
                var row = await db.SessionRequirementProgress.SingleAsync(p => p.KycSessionId == state.Id && p.RequirementKey == "PAN_DOC");
                var was = row.CurrentEvidenceId;
                row.CurrentEvidenceId = evidenceId;
                await db.SaveChangesAsync();
                return was;
            });
            var page = await Hold(null);
            var refused = await factory.ApproveByExceptionAsync(staff, state.Id);
            Assert.Contains("ORIGINALS_UNAVAILABLE", await refused.Content.ReadAsStringAsync());
            await Hold(page);
            (await factory.ApproveByExceptionAsync(staff, state.Id)).EnsureSuccessStatusCode();
        }
        finally { factory.Processing.CaptureIssues = []; await ResetAsync(admin); }
    }

    [Fact]
    public async Task An_assisted_document_satisfies_its_alternative_group_without_asking_for_another()
    {
        var admin = await AdminAsync();
        await UseWorkflowAsync(admin, R("PAN_DOC", RequiredDocumentType.PAN, 1, "ID"), R("VOTER_DOC", RequiredDocumentType.VOTER_ID, 2, "ID"));
        try
        {
            var (state, client) = await StartedAsync();
            var r = await OkAsync(await CapReqAsync(client, state.Id, "PAN_DOC", "FRONT", 0, extra: Assisted));
            Assert.Equal(StationKey.SELFIE_CAPTURE, r.Session.CurrentStation);
            Assert.Equal(["UNVERIFIED", "NOT_NEEDED"], r.Requirements.Requirements.Select(x => x.State));
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Exhausting_one_document_offers_the_alternative_but_still_sends_the_case_to_a_person()
    {
        var admin = await AdminAsync();
        await UseWorkflowAsync(admin, R("PAN_DOC", RequiredDocumentType.PAN, 1, "ID", max: 1, recapture: false),
            R("VOTER_DOC", RequiredDocumentType.VOTER_ID, 2, "ID", max: 1, recapture: false));
        try
        {
            var (state, client) = await StartedAsync();
            factory.Processing.Outcome = "FAILURE";
            var r = await OkAsync(await CapReqAsync(client, state.Id, "PAN_DOC", "FRONT", 0));
            factory.Processing.Outcome = "SUCCESS";
            Assert.False(r.Session.IsTerminal);
            Assert.True(r.Session.ManualReviewRequired);
            Assert.Equal("VOTER_DOC", r.Requirements.Next!.RequirementKey);

            factory.Processing.Outcome = "FAILURE";
            await OkAsync(await CapReqAsync(client, state.Id, "VOTER_DOC", "FRONT", 0));
            r = await OkAsync(await CapReqAsync(client, state.Id, "VOTER_DOC", "BACK", 0));
            factory.Processing.Outcome = "SUCCESS";
            Assert.False(r.Session.IsTerminal);
            Assert.Contains(r.Requirements.Requirements, x => x.State == "UNVERIFIED");
        }
        finally { factory.Processing.Outcome = "SUCCESS"; await ResetAsync(admin); }
    }

    [Fact]
    public async Task A_licence_that_was_never_read_cannot_be_approved_only_rejected()
    {
        var admin = await AdminAsync();
        await UseWorkflowAsync(admin, R("DL_DOC", RequiredDocumentType.DRIVING_LICENSE, 1, sides: ["FRONT"]));
        try
        {
            var (state, client) = await StartedAsync();
            await OkAsync(await CapReqAsync(client, state.Id, "DL_DOC", "FRONT", 0, extra: Assisted));
            (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).EnsureSuccessStatusCode();
            var staff = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
            Assert.Equal("LICENCE_EXPIRY_UNRESOLVED", await ErrorCodeAsync(await Approve(staff, state.Id), HttpStatusCode.Conflict));
            (await staff.RejectAsync(state.Id, "The licence expiry cannot be read")).EnsureSuccessStatusCode();
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task An_unknown_capture_method_cannot_be_used_to_skip_checks()
    {
        var admin = await AdminAsync();
        await UseWorkflowAsync(admin, R("PAN_DOC", RequiredDocumentType.PAN, 1));
        try
        {
            var (state, client) = await StartedAsync();
            var r = await CapReqAsync(client, state.Id, "PAN_DOC", "FRONT", 0, extra: new Dictionary<string, string> { ["captureMethod"] = "APPROVED" });
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            // The file itself is validated on the assisted route too.
            var bad = await CapReqAsync(client, state.Id, "PAN_DOC", "FRONT", 0, bytes: [1, 2, 3, 4], extra: Assisted);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }
        finally { await ResetAsync(admin); }
    }
}
