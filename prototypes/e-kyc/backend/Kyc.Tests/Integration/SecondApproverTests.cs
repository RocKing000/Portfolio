using System.Net;
using System.Net.Http.Json;
using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services;
using Kyc.API.Services.Auth;
using Kyc.API.Services.Decisions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>The second approver is a different person holding explicit authority. Synthetic fixtures only.</summary>
public sealed class SecondApproverTests(ExceptionMechanicsFactory factory) : IClassFixture<ExceptionMechanicsFactory>
{
    private Task<HttpClient> Admin() => factory.LoginAsync("admin", KycApiFactory.AdminPassword);
    private Task<HttpClient> Operator() => factory.LoginAsync("operator", KycApiFactory.OperatorPassword);
    private async Task<Guid> PendingAsync() => (await factory.ManualReviewSessionAsync()).State.Id;

    private async Task<T> With<T>(Func<IServiceProvider, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider);
    }

    private Task<T> WithDb<T>(Func<KycDbContext, Task<T>> f) => With(p => f(p.GetRequiredService<KycDbContext>()));

    private Task Provision(Func<StaffProvisioning, Task> f) => With(async p =>
    {
        await f(ActivatorUtilities.CreateInstance<StaffProvisioning>(p));
        return true;
    });

    private Task<List<DecisionEventRecord>> Events(Guid id) =>
        WithDb(async db => (await db.DecisionEvents.AsNoTracking().Where(e => e.KycSessionId == id).OrderBy(e => e.Id).ToListAsync())
            .Where(e => e.ActorType != Kyc.API.Contracts.V1.ActorType.SYSTEM || !Enum.TryParse<Kyc.API.Contracts.V1.AssessmentType>(e.CheckType, out _)).ToList());

    private Task<ReviewStatus> Status(Guid id) => WithDb(db => db.KycSessions.Where(s => s.Id == id).Select(s => s.ReviewStatus).SingleAsync());

    private static async Task<ReviewContextDto> Context(HttpClient staff, Guid id) =>
        await (await staff.GetAsync($"/api/reviews/{id}/decision")).ReadAsync<ReviewContextDto>();

    private static async Task Refused(HttpResponseMessage r, HttpStatusCode status, string expected)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == status, $"{r.StatusCode}: {body}");
        Assert.Contains(expected, body);
    }

    /// <summary>A case with an exception requested by the administrator.</summary>
    private async Task<(Guid Id, HttpClient Admin, IReadOnlyList<Guid> Refs)> RequestedAsync()
    {
        await factory.ApproverAsync(); // also records the administrator's staff reference
        var id = await PendingAsync();
        var admin = await Admin();
        (await factory.RequestExceptionAsync(admin, id)).EnsureSuccessStatusCode();
        return (id, admin, await factory.CurrentEvidenceAsync(id));
    }

    private static Task<HttpResponseMessage> Approve(HttpClient staff, Guid id, IReadOnlyList<Guid> refs) =>
        staff.ReviewAsync(id, ReviewAction.APPROVE_EXCEPTION, evidence: refs);

    private Task<bool> Refusal(Guid id, string code) => WithDb(db => db.AdminAuditLogs.AnyAsync(a =>
        a.EntityId == id.ToString() && a.Action == "REVIEW_ACTION_REFUSED" && a.NewValue!.Contains(code)));

    [Fact]
    public async Task An_account_revoked_disabled_or_without_the_role_cannot_approve()
    {
        var (id, _, refs) = await RequestedAsync();

        // Revoked through provisioning: the signed-in token stops working, and a new sign-in carries no authority.
        var revoked = await factory.ApproverAsync("revoked");
        await Provision(s => s.RevokeAsync("revoked", "test", default));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Approve(revoked, id, refs)).StatusCode);
        var again = await factory.LoginAsync("revoked", KycApiFactory.AdminPassword);
        Assert.Equal(HttpStatusCode.Forbidden, (await Approve(again, id, refs)).StatusCode);

        // Role removed while the token still claims it: the database decides.
        var stale = await factory.ApproverAsync("stale");
        await WithDb(async db =>
        {
            db.UserRoles.RemoveRange(db.UserRoles.Where(r => r.User.UserName == "stale"));
            return await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Forbidden, (await Approve(stale, id, refs)).StatusCode);

        var disabled = await factory.ApproverAsync("disabled");
        await WithDb(async db =>
        {
            (await db.Users.SingleAsync(u => u.UserName == "disabled")).IsActive = false;
            return await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Unauthorized, (await Approve(disabled, id, refs)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Approve(factory.CreateClient(), id, refs)).StatusCode);
        Assert.Equal(ReviewStatus.PENDING, await Status(id));
        Assert.DoesNotContain(await Events(id), e => e.EventType is EventType.EXCEPTION_APPROVED or EventType.DECISION);
    }

    [Fact]
    public async Task Nobody_approves_their_own_exception_even_with_the_authority_or_a_second_account()
    {
        await factory.ApproverAsync();
        var both = await factory.StaffAsync("both", "EMP-7", Roles.Administrator, Roles.IndependentApprover);
        var alsoThem = await factory.StaffAsync("alsothem", "emp-7", Roles.IndependentApprover);
        var id = await PendingAsync();
        (await factory.RequestExceptionAsync(both, id)).EnsureSuccessStatusCode();
        var refs = await factory.CurrentEvidenceAsync(id);

        await Refused(await Approve(both, id, refs), HttpStatusCode.Conflict, ApproverAuthority.SameAccount);
        await Refused(await both.ReviewAsync(id, ReviewAction.REFUSE_EXCEPTION), HttpStatusCode.Conflict, ApproverAuthority.SameAccount);
        await Refused(await Approve(alsoThem, id, refs), HttpStatusCode.Conflict, ApproverAuthority.SamePerson);
        Assert.False((await Context(alsoThem, id)).CanSecondApprove);
        Assert.True(await Refusal(id, ApproverAuthority.SamePerson));
        Assert.Equal(ReviewStatus.PENDING, await Status(id));

        var independent = await factory.ApproverAsync();
        Assert.True((await Context(independent, id)).CanSecondApprove);
        (await Approve(independent, id, refs)).EnsureSuccessStatusCode();
        Assert.Equal(ReviewStatus.APPROVED, await Status(id));
    }

    [Fact]
    public async Task Independence_that_cannot_be_established_is_refused_until_the_reference_is_recorded()
    {
        await factory.ApproverAsync();
        var requester = await factory.StaffAsync("unreferenced", null, Roles.Administrator);
        var id = await PendingAsync();
        (await factory.RequestExceptionAsync(requester, id)).EnsureSuccessStatusCode();
        var refs = await factory.CurrentEvidenceAsync(id);
        var approver = await factory.ApproverAsync();

        await Refused(await Approve(approver, id, refs), HttpStatusCode.Conflict, ApproverAuthority.IdentityUnknown);
        var context = await Context(approver, id);
        Assert.False(context.CanSecondApprove);
        Assert.False(context.EligibleApproverExists);
        Assert.Contains("staff reference", context.SecondApprovalBlockedReason);

        var nameless = await factory.StaffAsync("nameless", null, Roles.IndependentApprover);
        await Provision(s => s.SetPersonAsync("unreferenced", "EMP-20", "test", default));
        await Refused(await Approve(nameless, id, refs), HttpStatusCode.Conflict, ApproverAuthority.IdentityUnknown);
        (await Approve(approver, id, refs)).EnsureSuccessStatusCode();

        // Written once: neither provisioning nor anything else rewrites who an account belongs to.
        await Assert.ThrowsAsync<StaffProvisioningException>(() => Provision(s => s.SetPersonAsync("unreferenced", "EMP-21", "test", default)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => WithDb(async db =>
        {
            (await db.Users.SingleAsync(u => u.UserName == "unreferenced")).PersonReference = "EMP-21";
            return await db.SaveChangesAsync();
        }));
    }

    [Fact]
    public async Task With_no_eligible_approver_the_case_stays_pending_through_timeouts_and_retention()
    {
        var (id, admin, refs) = await RequestedAsync();
        var later = new FakeClock(DateTimeOffset.UtcNow.AddDays(400));
        await With(p => ActivatorUtilities.CreateInstance<SessionExpiryJob>(p, (TimeProvider)later).RunOnceAsync(default));
        Assert.Equal(ReviewStatus.PENDING, await Status(id));
        await With(p => ActivatorUtilities.CreateInstance<PendingOriginalsService>(p, (TimeProvider)later).RunDueAsync(default));

        Assert.Equal(ReviewStatus.PENDING, await Status(id));
        var events = await Events(id);
        Assert.NotNull(DecisionLog.PendingIn(events));
        Assert.DoesNotContain(events, e => e.EventType is EventType.EXCEPTION_APPROVED or EventType.EXCEPTION_REFUSED or EventType.DECISION);
        // Once the originals are gone it can only be refused or rejected.
        await Refused(await Approve(await factory.ApproverAsync(), id, refs), HttpStatusCode.Conflict, "ORIGINALS_UNAVAILABLE");
        (await admin.RejectAsync(id)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_check_that_stops_passing_after_the_request_cannot_be_approved_over()
    {
        var (id, _, refs) = await RequestedAsync();
        var approver = await factory.ApproverAsync();
        factory.ExtraBlocker = "NEW_FAILURE";
        try { await Refused(await Approve(approver, id, refs), HttpStatusCode.Conflict, "EXCEPTION_CHECKS_CHANGED"); }
        finally { factory.ExtraBlocker = null; }
        Assert.Equal(ReviewStatus.PENDING, await Status(id));
    }

    [Fact]
    public async Task An_expired_licence_cannot_be_approved_by_any_second_approver()
    {
        var (id, _, refs) = await RequestedAsync();
        await WithDb(async db =>
        {
            var reading = await db.DocumentOcrResults.SingleAsync(r => r.KycSessionId == id && r.IsCurrent);
            reading.DocumentType = "DRIVING_LICENSE";
            reading.ExpiryStatus = "EXPIRED";
            return await db.SaveChangesAsync();
        });
        await Refused(await Approve(await factory.ApproverAsync(), id, refs), HttpStatusCode.Conflict, "DOCUMENT_EXPIRED");
        Assert.Equal(ReviewStatus.PENDING, await Status(id));
    }

    [Fact]
    public async Task An_approver_only_account_reaches_only_the_cases_that_need_it()
    {
        var (id, _, refs) = await RequestedAsync();
        var other = await PendingAsync();
        var approver = await factory.ApproverAsync();

        var queue = await (await approver.GetAsync("/api/reviews/queue?pageSize=100")).ReadAsync<PagedResult<ReviewQueueItemDto>>();
        Assert.Contains(queue.Items, i => i.SessionId == id);
        Assert.All(queue.Items, i => Assert.True(i.AwaitingSecondApproval));
        Assert.DoesNotContain(queue.Items, i => i.SessionId == other);

        foreach (var url in new[] { $"/api/admin/sessions/{id}", $"/api/admin/sessions/{id}/ocr", $"/api/admin/sessions/{id}/evidence/{refs[0]}",
            $"/api/reviews/{id}", $"/api/reviews/{id}/decision" })
            Assert.Equal(HttpStatusCode.OK, (await approver.GetAsync(url)).StatusCode);

        foreach (var url in new[] { $"/api/admin/sessions/{other}", $"/api/admin/sessions/{other}/ocr", $"/api/reviews/{other}",
            $"/api/reviews/{other}/decision", "/api/admin/dashboard", "/api/admin/sessions", "/api/admin/audit-logs", "/api/reviews/ageing",
            "/api/workflows/definitions", "/api/admin/tasks", "/api/admin/shadow-quality/summary" })
        {
            var status = (await approver.GetAsync(url)).StatusCode;
            Assert.True(status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, $"{url}: {status}");
        }

        await Refused(await approver.ReviewAsync(other, ReviewAction.COMMENT, "A note on another case"), HttpStatusCode.Forbidden, "FORBIDDEN");
        foreach (var action in new[] { ReviewAction.APPROVE, ReviewAction.REJECT, ReviewAction.REQUEST_EXCEPTION,
            ReviewAction.CANCEL_EXCEPTION, ReviewAction.RECOMMEND_APPROVAL })
            Assert.Equal(HttpStatusCode.Forbidden, (await approver.ReviewAsync(id, action, ReviewSupport.ExceptionRationale, refs, "POLICY_EXCEPTION")).StatusCode);

        // It may still see how a case it answered ended.
        (await Approve(approver, id, refs)).EnsureSuccessStatusCode();
        Assert.Equal(CaseState.APPROVED, (await Context(approver, id)).CaseState);
        Assert.Equal(HttpStatusCode.OK, (await approver.GetAsync($"/api/admin/sessions/{id}")).StatusCode);
    }

    [Fact]
    public async Task Only_the_requester_withdraws_and_a_rejection_records_the_end_of_an_open_request()
    {
        var (id, admin, _) = await RequestedAsync();
        var other = await factory.StaffAsync("admin3", "EMP-30", Roles.Administrator);
        await Refused(await other.ReviewAsync(id, ReviewAction.CANCEL_EXCEPTION), HttpStatusCode.Conflict, "NOT_THE_REQUESTER");
        (await admin.ReviewAsync(id, ReviewAction.CANCEL_EXCEPTION, "Requested before the images were all examined")).EnsureSuccessStatusCode();

        Assert.Equal(CaseState.AWAITING_REVIEW, (await Context(admin, id)).CaseState);
        var events = await Events(id);
        var request = events.Single(e => e.EventType == EventType.EXCEPTION_REQUESTED);
        var cancelled = events.Single(e => e.EventType == EventType.EXCEPTION_CANCELLED);
        Assert.Equal((request.EventId, request.EventId, CaseState.AWAITING_REVIEW), (request.ExceptionId, cancelled.ExceptionId, cancelled.ResultingState));
        await Refused(await admin.ReviewAsync(id, ReviewAction.CANCEL_EXCEPTION), HttpStatusCode.Conflict, "NO_EXCEPTION_PENDING");

        (await factory.RequestExceptionAsync(admin, id)).EnsureSuccessStatusCode();
        (await other.RejectAsync(id)).EnsureSuccessStatusCode();
        events = await Events(id);
        var second = events.Last(e => e.EventType == EventType.EXCEPTION_REQUESTED);
        Assert.Contains(events, e => e.EventType == EventType.EXCEPTION_CANCELLED && e.ExceptionId == second.EventId);
        Assert.Equal(ReviewStatus.REJECTED, await Status(id));
    }

    [Fact]
    public async Task Both_people_and_the_exception_are_in_the_append_only_record_and_grants_are_audited()
    {
        var (id, _, refs) = await RequestedAsync();
        (await Approve(await factory.ApproverAsync(), id, refs)).EnsureSuccessStatusCode();

        var events = await Events(id);
        var request = events.Single(e => e.EventType == EventType.EXCEPTION_REQUESTED);
        var approved = events.Single(e => e.EventType == EventType.EXCEPTION_APPROVED);
        var decision = events.Single(e => e.EventType == EventType.DECISION);
        Assert.All(new[] { request, approved, decision }, e => Assert.Equal((request.EventId, "review-policy/3"), (e.ExceptionId!.Value, e.PolicyVersion)));
        Assert.Equal(request.EventId.ToString(), approved.ToContract().ExceptionId);
        Assert.NotEqual(request.ReviewerComment, approved.ReviewerComment);
        Assert.Equal((CaseState.AWAITING_SECOND_APPROVAL, CaseState.APPROVED), (decision.PreviousState, decision.ResultingState));

        var audit = await WithDb(db => db.AdminAuditLogs.SingleAsync(a => a.EntityId == id.ToString() && a.Action == "REVIEW_APPROVE_EXCEPTION"));
        foreach (var expected in new[] { request.EventId.ToString(), request.ActorId!, approved.ActorId!, "TEST-ADMIN", "TEST-APPROVER", "review-policy/3" })
            Assert.Contains(expected, audit.NewValue);
        Assert.Contains("AWAITING_SECOND_APPROVAL", audit.PreviousValue);

        // Grants and revocations are audited, and the audit log cannot be rewritten.
        await factory.StaffAsync("tobegranted", "EMP-40", Roles.Administrator);
        await Provision(s => s.GrantAsync("tobegranted", "host:test", default));
        await Provision(s => s.RevokeAsync("tobegranted", "host:test", default));
        var userId = (await WithDb(db => db.Users.Where(u => u.UserName == "tobegranted").Select(u => u.Id).SingleAsync())).ToString();
        Assert.Equal(["APPROVER_AUTHORITY_GRANTED", "APPROVER_AUTHORITY_REVOKED"],
            await WithDb(db => db.AdminAuditLogs.Where(a => a.EntityId == userId).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => WithDb(async db =>
        {
            db.AdminAuditLogs.Remove(await db.AdminAuditLogs.FirstAsync(a => a.EntityId == userId));
            return await db.SaveChangesAsync();
        }));
    }

    [Fact]
    public async Task Provisioning_needs_a_reference_never_combines_with_operator_and_has_no_default_password()
    {
        await factory.StaffAsync("plain", null, Roles.Administrator);
        await Assert.ThrowsAsync<StaffProvisioningException>(() => Provision(s => s.GrantAsync("plain", "test", default)));
        await Provision(s => s.SetPersonAsync("operator", "EMP-50", "test", default));
        await Assert.ThrowsAsync<StaffProvisioningException>(() => Provision(s => s.GrantAsync("operator", "test", default)));
        await Assert.ThrowsAsync<StaffProvisioningException>(() => Provision(s => s.CreateApproverAsync("x y", "X", "EMP-51", "test", default)));

        var output = new StringWriter();
        Assert.Equal(0, await StaffCommand.RunAsync(factory.Services, ["create-approver", "second.person", "EMP-52", "Second Person"], output));
        var password = output.ToString().Split("not stored): ")[1].Trim();
        var login = await factory.LoginAsync("second.person", password);
        Assert.Equal(["IndependentApprover"], (await (await login.GetAsync("/api/auth/me")).ReadAsync<UserDto>()).Roles);
        Assert.Equal(1, await StaffCommand.RunAsync(factory.Services, ["create-approver", "second.person", "EMP-53", "Again"], new StringWriter()));
        Assert.Equal(2, await StaffCommand.RunAsync(factory.Services, [], new StringWriter()));
        // The operator recommends but holds no approval authority.
        var (id, _, refs) = await RequestedAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await Approve(await Operator(), id, refs)).StatusCode);
    }

    [Fact]
    public async Task Disabling_and_resetting_end_sessions_and_the_last_administrator_cannot_be_disabled()
    {
        var output = new StringWriter();
        Assert.Equal(0, await StaffCommand.RunAsync(factory.Services, ["create-user", "review.two", "reviewer", "EMP-60", "Reviewer Two"], output));
        var first = output.ToString().Split("not stored): ")[1].Trim();
        var session = await factory.LoginAsync("review.two", first);

        await Provision(s => s.DisableAsync("review.two", "test", default));
        Assert.Equal(HttpStatusCode.Unauthorized, (await session.GetAsync("/api/auth/me")).StatusCode);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => factory.LoginAsync("review.two", first));

        await Provision(s => s.EnableAsync("review.two", "test", default));
        var again = await factory.LoginAsync("review.two", first);
        var reset = new StringWriter();
        Assert.Equal(0, await StaffCommand.RunAsync(factory.Services, ["reset-password", "review.two"], reset));
        Assert.Equal(HttpStatusCode.Unauthorized, (await again.GetAsync("/api/auth/me")).StatusCode);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => factory.LoginAsync("review.two", first));
        await factory.LoginAsync("review.two", reset.ToString().Split("not stored): ")[1].Trim());

        var actions = await WithDb(db => db.AdminAuditLogs.Where(a => a.Action.StartsWith("STAFF_")).Select(a => a.Action).ToListAsync());
        Assert.Contains("STAFF_ACCOUNT_DISABLED", actions);
        Assert.Contains("STAFF_PASSWORD_RESET", actions);

        var administrators = await WithDb(db => db.Users
            .Where(u => u.IsActive && u.UserRoles.Any(r => r.Role.Name == Roles.Administrator)).Select(u => u.UserName).ToListAsync());
        foreach (var name in administrators.Skip(1)) await Provision(s => s.DisableAsync(name, "test", default));
        await Assert.ThrowsAsync<StaffProvisioningException>(() => Provision(s => s.DisableAsync(administrators[0], "test", default)));
        foreach (var name in administrators.Skip(1)) await Provision(s => s.EnableAsync(name, "test", default));
    }

    [Fact]
    public async Task A_routine_decision_needs_no_second_approver()
    {
        var id = await PendingAsync();
        var admin = await Admin();
        factory.AssumeModelsApproved = true; // no real case can pass today
        try { (await admin.ReviewAsync(id, ReviewAction.APPROVE, evidence: await factory.CurrentEvidenceAsync(id))).EnsureSuccessStatusCode(); }
        finally { factory.AssumeModelsApproved = false; }
        Assert.Equal(ReviewStatus.APPROVED, await Status(id));
        Assert.Null(Assert.Single(await Events(id)).ExceptionId);
    }
}
