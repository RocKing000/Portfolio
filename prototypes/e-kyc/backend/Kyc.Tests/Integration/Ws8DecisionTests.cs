using System.Net;
using System.Net.Http.Json;
using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Decisions;
using Kyc.API.Services.Workflow;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>Decisions D4, D5 and D7: who may decide, the second approver, and the append-only decision events.</summary>
public sealed class Ws8DecisionTests(ExceptionMechanicsFactory factory) : IClassFixture<ExceptionMechanicsFactory>
{
    private Task<HttpClient> Admin() => factory.LoginAsync("admin", KycApiFactory.AdminPassword);
    private Task<HttpClient> Operator() => factory.LoginAsync("operator", KycApiFactory.OperatorPassword);

    private async Task<Guid> PendingAsync() => (await factory.ManualReviewSessionAsync()).State.Id;

    private async Task<T> WithDb<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    private Task<List<DecisionEventRecord>> Events(Guid id) =>
        WithDb(async db => (await db.DecisionEvents.AsNoTracking().Where(e => e.KycSessionId == id).OrderBy(e => e.Id).ToListAsync())
            // Recorded assessments are events too; AssessmentTests covers those. These tests are about what staff did.
            .Where(e => e.ActorType != Kyc.API.Contracts.V1.ActorType.SYSTEM || !Enum.TryParse<Kyc.API.Contracts.V1.AssessmentType>(e.CheckType, out _)).ToList());

    private Task<KycSession> Session(Guid id) => WithDb(db => db.KycSessions.AsNoTracking().SingleAsync(s => s.Id == id));

    private Task<Guid> UserId(string name) => WithDb(db => db.Users.Where(u => u.UserName == name).Select(u => u.Id).SingleAsync());

    private static async Task<ReviewContextDto> Context(HttpClient staff, Guid id) =>
        await (await staff.GetAsync($"/api/reviews/{id}/decision")).ReadAsync<ReviewContextDto>();

    private static async Task Refused(HttpResponseMessage r, HttpStatusCode status, string expected)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == status, $"{r.StatusCode}: {body}");
        Assert.Contains(expected, body);
    }

    [Theory]
    [InlineData(ReviewAction.APPROVE)]
    [InlineData(ReviewAction.REJECT)]
    [InlineData(ReviewAction.REQUEST_EXCEPTION)]
    [InlineData(ReviewAction.APPROVE_EXCEPTION)]
    [InlineData(ReviewAction.REFUSE_EXCEPTION)]
    [InlineData(ReviewAction.REQUEST_INFO)]
    public async Task An_operator_cannot_decide_anything(ReviewAction action)
    {
        var id = await PendingAsync();
        var op = await Operator();
        var r = await op.PostAsJsonAsync($"/api/reviews/{id}/actions", new
        {
            action = action.ToString(), comment = ReviewSupport.ExceptionRationale, reasonCategory = "POLICY_EXCEPTION",
            evidenceRefs = await factory.CurrentEvidenceAsync(id), recaptureTarget = "SELFIE", applicantMessage = "Please retake it",
        });

        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Equal(ReviewStatus.PENDING, (await Session(id)).ReviewStatus);
        Assert.Empty(await Events(id));
        Assert.Equal(1, await WithDb(db => db.AdminAuditLogs.CountAsync(a => a.EntityId == id.ToString() && a.Action == "REVIEW_ACTION_REFUSED")));
    }

    [Fact]
    public async Task An_operator_examines_comments_and_recommends_without_changing_the_case()
    {
        var id = await PendingAsync();
        var op = await Operator();
        (await op.ReviewAsync(id, ReviewAction.COMMENT, "Portrait is partly covered")).EnsureSuccessStatusCode();
        await Refused(await op.ReviewAsync(id, ReviewAction.RECOMMEND_APPROVAL, "ok fine"), HttpStatusCode.BadRequest, "comment");
        (await op.ReviewAsync(id, ReviewAction.RECOMMEND_APPROVAL)).EnsureSuccessStatusCode();
        (await op.ReviewAsync(id, ReviewAction.RECOMMEND_REJECTION, category: "BIOMETRIC")).EnsureSuccessStatusCode();

        Assert.Equal((ReviewStatus.PENDING, VerificationOutcome.MANUAL_REVIEW), ((await Session(id)).ReviewStatus, (await Session(id)).Outcome));
        var events = await Events(id);
        Assert.Equal([EventType.CHECK_RECORDED, EventType.RECOMMENDATION, EventType.RECOMMENDATION], events.Select(e => e.EventType));
        var userId = (await UserId("operator")).ToString();
        Assert.All(events, e => Assert.Equal((ActorType.OPERATOR, userId), (e.ActorType, e.ActorId)));
        Assert.All(events, e => Assert.Equal(CaseState.AWAITING_REVIEW, e.ResultingState));

        var context = await Context(op, id);
        Assert.False(context.CanDecide);
        Assert.True(context.ExceptionRequired);
        Assert.Equal(3, context.Events.Count(e => e.ActorType != Kyc.API.Contracts.V1.ActorType.SYSTEM || !Enum.TryParse<Kyc.API.Contracts.V1.AssessmentType>(e.CheckType, out _)));
    }

    [Fact]
    public async Task Failed_unavailable_and_simulated_checks_are_listed_in_words_and_block_a_one_step_approval()
    {
        var id = await PendingAsync();
        var admin = await Admin();

        var context = await Context(admin, id);
        Assert.True(context is { CanDecide: true, ExceptionRequired: true, CaseState: CaseState.AWAITING_REVIEW });
        Assert.Contains(context.Blockers, b => b.Code == AutomatedApprovalGate.Simulated && b.Outcome == CheckOutcome.SIMULATED);
        Assert.Contains(context.Blockers, b => b.Code == DocumentAssurance.NoApprovedRoute && b.Outcome == CheckOutcome.UNSUPPORTED);
        Assert.DoesNotContain(context.Blockers, b => b.Outcome == CheckOutcome.PASSED);
        Assert.All(context.Blockers, b => Assert.Equal(context.Glossary[b.Code], b.Explanation));

        await Refused(await admin.ReviewAsync(id, ReviewAction.APPROVE, evidence: await factory.CurrentEvidenceAsync(id)),
            HttpStatusCode.Conflict, "EXCEPTION_REQUIRED");
        var approver = await factory.ApproverAsync();
        await Refused(await approver.ReviewAsync(id, ReviewAction.APPROVE_EXCEPTION, evidence: await factory.CurrentEvidenceAsync(id)),
            HttpStatusCode.Forbidden, "FORBIDDEN");
        Assert.Equal(ReviewStatus.PENDING, (await Session(id)).ReviewStatus);
        Assert.Empty(await Events(id));
    }

    [Fact]
    public async Task An_exception_request_needs_a_category_an_explanation_and_this_cases_current_images()
    {
        var id = await PendingAsync();
        var other = await PendingAsync();
        var admin = await Admin();
        var mine = await factory.CurrentEvidenceAsync(id);
        var theirs = await factory.CurrentEvidenceAsync(other);
        Task<HttpResponseMessage> Ask(string comment, IReadOnlyList<Guid>? refs, string? category) =>
            admin.ReviewAsync(id, ReviewAction.REQUEST_EXCEPTION, comment, refs, category);

        await Refused(await Ask(ReviewSupport.ExceptionRationale, mine, null), HttpStatusCode.BadRequest, "reasonCategory");
        await Refused(await Ask(ReviewSupport.ExceptionRationale, mine, "BECAUSE"), HttpStatusCode.BadRequest, "reasonCategory");
        await Refused(await Ask("Looks fine to me", mine, "BIOMETRIC"), HttpStatusCode.BadRequest, "comment");
        await Refused(await Ask(new string('a', 80), mine, "BIOMETRIC"), HttpStatusCode.BadRequest, "comment");
        await Refused(await Ask(ReviewSupport.ExceptionRationale, null, "BIOMETRIC"), HttpStatusCode.BadRequest, "evidenceRefs");
        await Refused(await Ask(ReviewSupport.ExceptionRationale, [Guid.NewGuid()], "BIOMETRIC"), HttpStatusCode.BadRequest, "evidenceRefs");
        await Refused(await Ask(ReviewSupport.ExceptionRationale, [mine[0], theirs[0]], "BIOMETRIC"), HttpStatusCode.BadRequest, "evidenceRefs");
        // A replaced image (the earlier selfie attempts) cannot carry an approval.
        var superseded = await WithDb(db => db.CapturedEvidence.Where(e => e.KycSessionId == id && !e.IsCurrent).Select(e => e.Id).FirstAsync());
        await Refused(await Ask(ReviewSupport.ExceptionRationale, [superseded], "BIOMETRIC"), HttpStatusCode.BadRequest, "evidenceRefs");
        Assert.Empty(await Events(id));
        Assert.Equal(ReviewStatus.PENDING, (await Session(id)).ReviewStatus);
    }

    [Fact]
    public async Task Nobody_approves_their_own_request_and_a_second_reviewer_completes_it()
    {
        var id = await PendingAsync();
        var admin = await Admin();
        (await factory.RequestExceptionAsync(admin, id)).EnsureSuccessStatusCode();
        var refs = await factory.CurrentEvidenceAsync(id);

        var context = await Context(admin, id);
        Assert.Equal(CaseState.AWAITING_SECOND_APPROVAL, context.CaseState);
        Assert.True(context.PendingException is { RequestedByYou: true, RequestedBy: "admin", ReasonCategory: ReasonCategory.POLICY_EXCEPTION });
        var queue = await (await admin.GetAsync("/api/reviews/queue?pageSize=100")).ReadAsync<PagedResult<ReviewQueueItemDto>>();
        Assert.True(queue.Items.Single(i => i.SessionId == id).AwaitingSecondApproval);
        // Still undecided: nothing is purged while the second approval is outstanding.
        Assert.False(await WithDb(db => db.CasePurges.AnyAsync(p => p.KycSessionId == id)));

        await Refused(await admin.ReviewAsync(id, ReviewAction.APPROVE_EXCEPTION, evidence: refs), HttpStatusCode.Forbidden, "FORBIDDEN");
        await Refused(await admin.ReviewAsync(id, ReviewAction.REFUSE_EXCEPTION), HttpStatusCode.Forbidden, "FORBIDDEN");
        await Refused(await factory.RequestExceptionAsync(admin, id), HttpStatusCode.Conflict, "EXCEPTION_PENDING");
        await Refused(await admin.ReviewAsync(id, ReviewAction.APPROVE, evidence: refs), HttpStatusCode.Conflict, "EXCEPTION_PENDING");

        var approver = await factory.ApproverAsync();
        Assert.False((await Context(approver, id)).PendingException!.RequestedByYou);
        await Refused(await approver.ReviewAsync(id, ReviewAction.APPROVE_EXCEPTION), HttpStatusCode.BadRequest, "evidenceRefs");
        await Refused(await approver.ReviewAsync(id, ReviewAction.APPROVE_EXCEPTION, "agreed", refs), HttpStatusCode.BadRequest, "comment");
        (await approver.ReviewAsync(id, ReviewAction.APPROVE_EXCEPTION, evidence: refs)).EnsureSuccessStatusCode();

        Assert.Equal((ReviewStatus.APPROVED, VerificationOutcome.REVIEW_APPROVED), ((await Session(id)).ReviewStatus, (await Session(id)).Outcome));
        var events = await Events(id);
        var (requesterId, approverId) = ((await UserId("admin")).ToString(), (await UserId("approver")).ToString());

        var requested = events.Single(e => e.EventType == EventType.EXCEPTION_REQUESTED);
        Assert.Equal((requesterId, CaseState.AWAITING_REVIEW, CaseState.AWAITING_SECOND_APPROVAL),
            (requested.ActorId, requested.PreviousState, requested.ResultingState));
        Assert.Equal(ReviewSupport.ExceptionRationale, requested.ReviewerComment);
        var approved = events.Single(e => e.EventType == EventType.EXCEPTION_APPROVED);
        Assert.Equal((ActorType.SECOND_APPROVER, approverId, approverId), (approved.ActorType, approved.ActorId, approved.SecondApproverId));
        var decision = events.Single(e => e.EventType == EventType.DECISION);
        Assert.Equal((requesterId, approverId, CaseState.APPROVED, ReasonCategory.POLICY_EXCEPTION),
            (decision.ActorId, decision.SecondApproverId, decision.ResultingState, decision.ReasonCategory));
        Assert.Equal(refs.Select(r => r.ToString()).Order(), decision.EvidenceRefs().Order());
        // The blockers as they stood, at the request and at the approval, none of them recorded as passed.
        var blockers = events.Where(e => e.EventType == EventType.CHECK_RECORDED && e.ActorType == ActorType.SYSTEM).ToList();
        Assert.Contains(blockers, e => e.CheckType == AutomatedApprovalGate.Simulated && e.Outcome == CheckOutcome.SIMULATED);
        Assert.All(blockers, e => Assert.NotEqual(CheckOutcome.PASSED, e.Outcome!.Value));
        Assert.All(events, e => Assert.Equal((ReviewPolicy.Version, "1"), (e.PolicyVersion, e.WorkflowVersion)));
        // The record outlives the deletion of the images that follows the decision.
        Assert.Equal(0, await WithDb(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == id && e.DeletedAt == null)));
        Assert.Equal(CaseState.APPROVED, (await Context(admin, id)).CaseState);
    }

    /// <summary>A second copy of a current document page, as a recapture or an abandoned capture would leave it.</summary>
    private Task<Guid> AddPageAsync(Guid sessionId, bool replacing, string? requirementKey = null) => WithDb(async db =>
    {
        var old = await db.CapturedEvidence.FirstAsync(e => e.KycSessionId == sessionId && e.IsCurrent && e.EvidenceType == EvidenceType.DOCUMENT_FRONT);
        var page = new CapturedEvidence
        {
            Id = Guid.NewGuid(), KycSessionId = sessionId, EvidenceType = old.EvidenceType, RequirementKey = requirementKey ?? old.RequirementKey,
            SideKey = requirementKey is null ? old.SideKey : "FRONT", StorageKey = old.StorageKey + Guid.NewGuid().ToString("N"),
            ContentType = old.ContentType, SizeBytes = old.SizeBytes, Sha256 = old.Sha256, Attempt = old.Attempt + 1,
            IsCurrent = true, CapturedAt = DateTimeOffset.UtcNow,
        };
        if (replacing)
        {
            old.IsCurrent = false;
            // On a requirement session a recapture also moves the page's progress row to the new image.
            foreach (var row in await db.SessionRequirementProgress.Where(p => p.KycSessionId == sessionId && p.CurrentEvidenceId == old.Id).ToListAsync())
                row.CurrentEvidenceId = page.Id;
        }
        db.CapturedEvidence.Add(page);
        await db.SaveChangesAsync();
        return page.Id;
    });

    [Fact]
    public async Task A_second_approval_cannot_rest_on_an_image_that_was_replaced_after_the_request()
    {
        var id = await PendingAsync();
        var admin = await Admin();
        (await factory.RequestExceptionAsync(admin, id)).EnsureSuccessStatusCode();
        await AddPageAsync(id, replacing: true);
        var approver = await factory.ApproverAsync();

        // The approver cites only current images; the requester's still include the replaced one.
        await Refused(await approver.ReviewAsync(id, ReviewAction.APPROVE_EXCEPTION, evidence: await factory.CurrentEvidenceAsync(id)),
            HttpStatusCode.Conflict, "EXCEPTION_EVIDENCE_SUPERSEDED");
        Assert.Equal(ReviewStatus.PENDING, (await Session(id)).ReviewStatus);
        Assert.DoesNotContain(await Events(id), e => e.EventType is EventType.EXCEPTION_APPROVED or EventType.DECISION);
        Assert.True(await WithDb(db => db.AdminAuditLogs.AnyAsync(a => a.EntityId == id.ToString() && a.Action == "REVIEW_ACTION_REFUSED")));

        (await approver.ReviewAsync(id, ReviewAction.REFUSE_EXCEPTION, "An image was replaced after the request")).EnsureSuccessStatusCode();
        (await factory.ApproveByExceptionAsync(admin, id)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_page_its_requirement_no_longer_holds_cannot_be_cited_for_an_approval()
    {
        var id = await PendingAsync();
        var admin = await Admin();
        // Marked current, but no requirement holds it.
        var orphan = await AddPageAsync(id, replacing: false, "DROPPED");
        await Refused(await admin.ReviewAsync(id, ReviewAction.REQUEST_EXCEPTION, ReviewSupport.ExceptionRationale,
            await factory.CurrentEvidenceAsync(id), "POLICY_EXCEPTION"), HttpStatusCode.BadRequest, "evidenceRefs");
        var held = (await factory.CurrentEvidenceAsync(id)).Where(e => e != orphan).ToList();
        (await factory.RequestExceptionAsync(admin, id, evidence: held)).EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("nothing current")]
    public async Task A_case_whose_originals_are_gone_can_be_rejected_but_never_approved(string what)
    {
        var id = await PendingAsync();
        var admin = await Admin();
        var approver = await factory.ApproverAsync();
        (await factory.RequestExceptionAsync(admin, id)).EnsureSuccessStatusCode();
        var refs = await factory.CurrentEvidenceAsync(id);
        // As the pending-retention limit (or an earlier capture being withdrawn) would leave it.
        await WithDb(async db =>
        {
            var selfie = await db.CapturedEvidence.SingleAsync(e => e.KycSessionId == id && e.IsCurrent && e.EvidenceType == EvidenceType.SELFIE);
            if (what == "deleted") selfie.DeletedAt = DateTimeOffset.UtcNow;
            else selfie.IsCurrent = false;
            return await db.SaveChangesAsync();
        });
        var left = await factory.CurrentEvidenceAsync(id);

        await Refused(await approver.ReviewAsync(id, ReviewAction.APPROVE_EXCEPTION, evidence: left),
            HttpStatusCode.Conflict, "ORIGINALS_UNAVAILABLE");
        await Refused(await admin.ReviewAsync(id, ReviewAction.APPROVE, evidence: refs), HttpStatusCode.Conflict, "EXCEPTION_PENDING");
        (await approver.ReviewAsync(id, ReviewAction.REFUSE_EXCEPTION, "The selfie is no longer available")).EnsureSuccessStatusCode();
        await Refused(await admin.ReviewAsync(id, ReviewAction.APPROVE, evidence: left), HttpStatusCode.Conflict, "ORIGINALS_UNAVAILABLE");
        await Refused(await admin.ReviewAsync(id, ReviewAction.REQUEST_EXCEPTION, ReviewSupport.ExceptionRationale, left, "POLICY_EXCEPTION"),
            HttpStatusCode.Conflict, "ORIGINALS_UNAVAILABLE");
        Assert.NotNull((await Context(admin, id)).ApprovalUnavailable);

        (await admin.RejectAsync(id)).EnsureSuccessStatusCode();
        Assert.Equal(ReviewStatus.REJECTED, (await Session(id)).ReviewStatus);
    }

    [Fact]
    public async Task A_refusal_is_recorded_and_returns_the_case_to_review()
    {
        var id = await PendingAsync();
        var admin = await Admin();
        var approver = await factory.ApproverAsync();
        (await factory.RequestExceptionAsync(admin, id)).EnsureSuccessStatusCode();
        (await approver.ReviewAsync(id, ReviewAction.REFUSE_EXCEPTION, "The two faces are too different to accept")).EnsureSuccessStatusCode();

        Assert.Equal(ReviewStatus.PENDING, (await Session(id)).ReviewStatus);
        var context = await Context(admin, id);
        Assert.True(context is { CaseState: CaseState.AWAITING_REVIEW, PendingException: null });
        var refusal = (await Events(id)).Single(e => e.EventType == EventType.EXCEPTION_REFUSED);
        Assert.Equal(((await UserId("approver")).ToString(), CaseState.AWAITING_REVIEW), (refusal.SecondApproverId, refusal.ResultingState));
        (await factory.RequestExceptionAsync(admin, id)).EnsureSuccessStatusCode(); // a new request is possible
    }

    [Fact]
    public async Task A_rejection_needs_a_category_and_a_rationale_but_no_second_approver()
    {
        var id = await PendingAsync();
        var admin = await Admin();
        await Refused(await admin.ReviewAsync(id, ReviewAction.REJECT), HttpStatusCode.BadRequest, "reasonCategory");
        await Refused(await admin.RejectAsync(id, "not ok"), HttpStatusCode.BadRequest, "comment");
        (await admin.RejectAsync(id)).EnsureSuccessStatusCode();

        Assert.Equal(ReviewStatus.REJECTED, (await Session(id)).ReviewStatus);
        var decision = (await Events(id)).Single(e => e.EventType == EventType.DECISION);
        Assert.Equal((CaseState.REJECTED, ReasonCategory.DOCUMENT_MISMATCH, null),
            (decision.ResultingState, decision.ReasonCategory, decision.SecondApproverId));
    }

    [Fact]
    public async Task With_nothing_blocking_one_reviewer_approves_with_evidence_and_no_exception_exists()
    {
        var id = await PendingAsync();
        var admin = await Admin();
        var refs = await factory.CurrentEvidenceAsync(id);
        factory.AssumeModelsApproved = true; // no real case can pass today
        try
        {
            await Refused(await factory.RequestExceptionAsync(admin, id), HttpStatusCode.Conflict, "EXCEPTION_NOT_REQUIRED");
            await Refused(await admin.ReviewAsync(id, ReviewAction.APPROVE), HttpStatusCode.BadRequest, "evidenceRefs");
            (await admin.ReviewAsync(id, ReviewAction.APPROVE, evidence: refs)).EnsureSuccessStatusCode();
        }
        finally { factory.AssumeModelsApproved = false; }
        var decision = Assert.Single(await Events(id));
        Assert.Equal((EventType.DECISION, CaseState.APPROVED), (decision.EventType, decision.ResultingState!.Value));
    }

    [Fact]
    public async Task Concurrent_requests_and_concurrent_second_approvals_apply_once()
    {
        var id = await PendingAsync();
        var admin = await Admin();
        var first = await factory.ApproverAsync();
        var second = await factory.ApproverAsync("approver2");
        var other = await factory.StaffAsync("admin2", "TEST-ADMIN2", Roles.Administrator);

        var requests = await Task.WhenAll(factory.RequestExceptionAsync(admin, id), factory.RequestExceptionAsync(other, id));
        Assert.Single(requests, r => r.IsSuccessStatusCode);
        Assert.Single(requests, r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Single(await Events(id), e => e.EventType == EventType.EXCEPTION_REQUESTED);

        // Two approvers answer at once.
        var others = new[] { first, second };
        var refs = await factory.CurrentEvidenceAsync(id);
        var approvals = await Task.WhenAll(others.Select(c => c.ReviewAsync(id, ReviewAction.APPROVE_EXCEPTION, evidence: refs)));
        Assert.Single(approvals, r => r.IsSuccessStatusCode);
        Assert.Single(approvals, r => r.StatusCode == HttpStatusCode.Conflict);
        var events = await Events(id);
        Assert.Single(events, e => e.EventType == EventType.EXCEPTION_APPROVED);
        Assert.Single(events, e => e.EventType == EventType.DECISION);
    }

    [Fact]
    public async Task Decision_events_are_append_only_and_a_correction_is_a_new_event()
    {
        var id = await PendingAsync();
        var other = await PendingAsync();
        var op = await Operator();
        (await op.ReviewAsync(id, ReviewAction.COMMENT, "first finding")).EnsureSuccessStatusCode();
        var original = Assert.Single(await Events(id));

        Task<HttpResponseMessage> Correct(Guid session, Guid eventId) => op.PostAsJsonAsync($"/api/reviews/{session}/actions",
            new { action = "COMMENT", comment = "corrected finding", correctsEventId = eventId });
        await Refused(await Correct(other, original.EventId), HttpStatusCode.BadRequest, "correctsEventId");
        (await Correct(id, original.EventId)).EnsureSuccessStatusCode();
        var events = await Events(id);
        Assert.Equal((EventType.CHECK_CORRECTED, (Guid?)original.EventId, "corrected finding"),
            (events[1].EventType, events[1].CorrectsEventId, events[1].ReviewerComment));
        Assert.Equal("first finding", events[0].ReviewerComment);

        await Assert.ThrowsAsync<InvalidOperationException>(() => WithDb(async db =>
        {
            (await db.DecisionEvents.FirstAsync(e => e.KycSessionId == id)).ReviewerComment = "rewritten";
            return await db.SaveChangesAsync();
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => WithDb(async db =>
        {
            db.DecisionEvents.Remove(await db.DecisionEvents.FirstAsync(e => e.KycSessionId == id));
            return await db.SaveChangesAsync();
        }));
        await Assert.ThrowsAsync<SqlException>(() => WithDb(db =>
            db.Database.ExecuteSqlInterpolatedAsync($"UPDATE DecisionEvents SET Explanation = 'x' WHERE KycSessionId = {id}")));
        await Assert.ThrowsAsync<SqlException>(() => WithDb(db =>
            db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM DecisionEvents WHERE KycSessionId = {id}")));
    }

    [Theory]
    [InlineData("The number 2345 6789 0124 is printed on the card")]
    [InlineData("Card reads ABCPD1234E which matches the form shown")]
    [InlineData("Licence MH12 20190012345 was compared with the picture")]
    public async Task Identification_numbers_are_refused_in_staff_text(string comment)
    {
        var id = await PendingAsync();
        await Refused(await (await Admin()).RejectAsync(id, comment), HttpStatusCode.BadRequest, "identification numbers");
        Assert.Empty(await Events(id));
        Assert.False(await WithDb(db => db.ReviewRecords.AnyAsync(r => r.KycSessionId == id)));
    }

    [Fact]
    public void Every_blocker_has_words_and_none_can_record_a_pass()
    {
        var codes = new[]
        {
            AutomatedApprovalGate.Simulated, AutomatedApprovalGate.NotPassed, AutomatedApprovalGate.NoDocumentReading,
            AutomatedApprovalGate.NoSelfie, AutomatedApprovalGate.NoPad, AutomatedApprovalGate.NoFaceMatch, AutomatedApprovalGate.PageMissing,
            DocumentAssurance.NoApprovedRoute, DocumentAssurance.NoMandatoryDocuments, DocumentAssurance.AssessmentMissing,
            DocumentAssurance.RouteNotApproved, DocumentAssurance.AssessmentPrefix + "SIMULATED", "SOMETHING_NEW",
        };
        foreach (var blocker in codes.Select(GateBlockers.Describe))
        {
            Assert.NotEqual(CheckOutcome.PASSED, blocker.Outcome);
            Assert.NotEqual(CheckOutcome.NOT_APPLICABLE, blocker.Outcome);
            Assert.False(string.IsNullOrWhiteSpace(blocker.Explanation));
        }
        Assert.Equal(CheckOutcome.SIMULATED, GateBlockers.Describe(DocumentAssurance.AssessmentPrefix + "SIMULATED").Outcome);
        Assert.Contains("SOMETHING_NEW", GateBlockers.Describe("SOMETHING_NEW").Explanation);
    }
}
