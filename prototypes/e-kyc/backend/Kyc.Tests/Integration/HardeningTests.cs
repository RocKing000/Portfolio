using System.Net;
using System.Net.Http.Json;
using System.Text;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kyc.Tests.Integration;

/// <summary>Phase 1.1: manual review, evidence encryption / retention / deletion, session expiry.</summary>
public class HardeningTests(RetainedEvidenceFactory factory) : IClassFixture<RetainedEvidenceFactory>
{
    private Task<HttpClient> Admin() => factory.LoginAsync("admin", KycApiFactory.AdminPassword);
    private Task<HttpClient> Operator() => factory.LoginAsync("operator", KycApiFactory.OperatorPassword);

    private static object Act(ReviewAction action, string comment = "Checked the evidence of this case carefully", RecaptureTarget? target = null, string? message = null) =>
        new
        {
            action = action.ToString(), comment, recaptureTarget = target?.ToString(), applicantMessage = message,
            reasonCategory = action == ReviewAction.REJECT ? "DOCUMENT_MISMATCH" : null,
        };

    private async Task<T> WithDb<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    // manual review

    [Fact]
    public async Task Reviewers_see_the_queue_and_two_of_them_approve_with_mandatory_rationales()
    {
        var (state, applicant) = await factory.ManualReviewSessionAsync();
        Assert.Equal(ReviewStatus.PENDING, state.ReviewStatus);
        var reviewer = await Admin();

        var queue = await (await reviewer.GetAsync("/api/reviews/queue")).ReadAsync<PagedResult<ReviewQueueItemDto>>();
        var item = Assert.Single(queue.Items, i => i.SessionId == state.Id);
        Assert.Equal(1, item.Round);
        Assert.Contains(item.Reasons, r => r.StartsWith("BIOMETRIC_VERIFICATION"));

        // The detail view gives the reviewer extracted data and evidence to inspect.
        var detail = await (await reviewer.GetAsync($"/api/admin/sessions/{state.Id}")).ReadAsync<AdminSessionDetailDto>();
        Assert.NotEmpty(detail.Result.ExtractedFields);
        Assert.Equal(3, detail.Evidence.Count(e => e.IsCurrent));
        Assert.True(detail.Retention.OnHold);

        var noComment = await factory.ApproveByExceptionAsync(reviewer, state.Id, " ");
        Assert.Equal(HttpStatusCode.BadRequest, noComment.StatusCode);

        var ok = await factory.ApproveByExceptionAsync(reviewer, state.Id);
        ok.EnsureSuccessStatusCode();
        var record = await ok.ReadAsync<ReviewRecordDto>();
        Assert.Equal(SessionStatus.MANUAL_REVIEW, record.StatusBefore);
        Assert.Equal(SessionStatus.COMPLETED, record.StatusAfter);
        Assert.Equal(VerificationOutcome.REVIEW_APPROVED, record.OutcomeAfter);
        Assert.Equal("approver", record.ReviewerName);

        // Applicant sees the reviewed (still DEMO) outcome.
        var applicantView = await (await applicant.GetAsync($"/api/kyc/sessions/{state.Id}")).ReadAsync<SessionStateDto>();
        Assert.Equal(VerificationOutcome.REVIEW_APPROVED, applicantView.Outcome);
        Assert.Equal(ReviewStatus.APPROVED, applicantView.ReviewStatus);
        Assert.True(applicantView.IsDemo);
        var result = await (await applicant.GetAsync($"/api/kyc/sessions/{state.Id}/result")).ReadAsync<KycResultDto>();
        Assert.True(result.IsDemo);
        Assert.Contains("NOT an identity verification", result.Disclaimer);

        // A decided session cannot be decided again, and leaves the queue.
        var again = await reviewer.PostAsJsonAsync($"/api/reviews/{state.Id}/actions", Act(ReviewAction.REJECT));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        var after = await (await reviewer.GetAsync("/api/reviews/queue")).ReadAsync<PagedResult<ReviewQueueItemDto>>();
        Assert.DoesNotContain(after.Items, i => i.SessionId == state.Id);

        var events = await (await applicant.GetAsync($"/api/kyc/sessions/{state.Id}/events")).ReadAsync<List<SessionEventDto>>();
        Assert.Contains(events, e => e.EventType == KycEventType.REVIEW_APPROVED);
        var audit = await (await (await Admin()).GetAsync("/api/admin/audit-logs?entityType=KycSession&pageSize=200")).ReadAsync<PagedResult<AuditLogDto>>();
        Assert.Contains(audit.Items, a => a.Action == "REVIEW_APPROVE_EXCEPTION" && a.EntityId == state.Id.ToString() && a.UserName == "approver");
    }

    [Fact]
    public async Task Reviewer_rejects_and_comments_without_changing_state()
    {
        var (state, _) = await factory.ManualReviewSessionAsync();
        var reviewer = await Admin();

        var note = await (await reviewer.PostAsJsonAsync($"/api/reviews/{state.Id}/actions", Act(ReviewAction.COMMENT, "Waiting for a second opinion")))
            .ReadAsync<ReviewRecordDto>();
        Assert.Equal(SessionStatus.MANUAL_REVIEW, note.StatusAfter);

        (await reviewer.PostAsJsonAsync($"/api/reviews/{state.Id}/actions", Act(ReviewAction.REJECT, "Portrait clearly differs from the selfie"))).EnsureSuccessStatusCode();
        var history = await (await reviewer.GetAsync($"/api/reviews/{state.Id}")).ReadAsync<List<ReviewRecordDto>>();
        Assert.Equal([ReviewAction.COMMENT, ReviewAction.REJECT], history.Select(h => h.Action));
        Assert.Equal(VerificationOutcome.REVIEW_REJECTED, history[1].OutcomeAfter);

        // Comments remain possible after the decision (they never change the outcome).
        (await reviewer.PostAsJsonAsync($"/api/reviews/{state.Id}/actions", Act(ReviewAction.COMMENT, "Escalated to compliance"))).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Request_info_reopens_capture_for_the_applicant_and_returns_to_queue()
    {
        var (state, applicant) = await factory.ManualReviewSessionAsync();
        var reviewer = await Admin();

        var missing = await reviewer.PostAsJsonAsync($"/api/reviews/{state.Id}/actions", Act(ReviewAction.REQUEST_INFO));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode); // target + applicant message required

        (await reviewer.PostAsJsonAsync($"/api/reviews/{state.Id}/actions",
            Act(ReviewAction.REQUEST_INFO, "Selfie too dark to compare", RecaptureTarget.SELFIE, "Please retake your selfie facing a window"))).EnsureSuccessStatusCode();

        var reopened = await (await applicant.GetAsync($"/api/kyc/sessions/{state.Id}")).ReadAsync<SessionStateDto>();
        Assert.Equal(SessionStatus.IN_PROGRESS, reopened.Status);
        Assert.Equal(ReviewStatus.INFO_REQUESTED, reopened.ReviewStatus);
        Assert.Equal(EvidenceType.SELFIE, reopened.ExpectedCapture);
        Assert.Contains("facing a window", reopened.StatusMessage);
        Assert.DoesNotContain("too dark", reopened.StatusMessage); // internal comment is not shown to the applicant
        Assert.Null(reopened.StationDeadline);

        // While the applicant is away, a decision is not possible.
        Assert.Equal(HttpStatusCode.Conflict, (await reviewer.PostAsJsonAsync($"/api/reviews/{state.Id}/actions", Act(ReviewAction.APPROVE))).StatusCode);

        var back = await (await applicant.CaptureAsync(state.Id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();
        Assert.Equal(SessionStatus.MANUAL_REVIEW, back.Status);
        Assert.Equal(ReviewStatus.PENDING, back.ReviewStatus);

        var queue = await (await reviewer.GetAsync("/api/reviews/queue")).ReadAsync<PagedResult<ReviewQueueItemDto>>();
        Assert.Equal(2, Assert.Single(queue.Items, i => i.SessionId == state.Id).Round);

        var detail = await (await reviewer.GetAsync($"/api/admin/sessions/{state.Id}")).ReadAsync<AdminSessionDetailDto>();
        Assert.Contains(detail.Evidence, e => e.EvidenceType == EvidenceType.SELFIE && !e.IsCurrent); // earlier selfies kept for comparison
        Assert.Single(detail.Evidence, e => e.EvidenceType == EvidenceType.SELFIE && e.IsCurrent);
        Assert.Single(detail.ReviewHistory);
        (await factory.ApproveByExceptionAsync(reviewer, state.Id)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Concurrent_decisions_cannot_both_apply()
    {
        var (state, _) = await factory.ManualReviewSessionAsync();
        var a = await factory.ApproverAsync();
        var b = await Admin();
        (await factory.RequestExceptionAsync(b, state.Id)).EnsureSuccessStatusCode();
        var refs = await factory.CurrentEvidenceAsync(state.Id);
        var results = await Task.WhenAll(
            a.ReviewAsync(state.Id, ReviewAction.APPROVE_EXCEPTION, evidence: refs),
            b.PostAsJsonAsync($"/api/reviews/{state.Id}/actions", Act(ReviewAction.REJECT)));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.Conflict);
        var decisions = await WithDb(db => db.ReviewRecords.CountAsync(r => r.KycSessionId == state.Id
            && (r.Action == ReviewAction.APPROVE_EXCEPTION || r.Action == ReviewAction.REJECT)));
        Assert.Equal(1, decisions);
    }

    [Fact]
    public async Task Review_and_audit_trails_are_append_only()
    {
        var (state, _) = await factory.ManualReviewSessionAsync();
        (await (await Operator()).PostAsJsonAsync($"/api/reviews/{state.Id}/actions", Act(ReviewAction.COMMENT, "first note"))).EnsureSuccessStatusCode();

        // Application layer refuses.
        await Assert.ThrowsAsync<InvalidOperationException>(() => WithDb(async db =>
        {
            var r = await db.ReviewRecords.FirstAsync(x => x.KycSessionId == state.Id);
            r.Comment = "rewritten";
            return await db.SaveChangesAsync();
        }));
        // Database refuses, even for raw SQL.
        await Assert.ThrowsAsync<SqlException>(() => WithDb(db =>
            db.Database.ExecuteSqlInterpolatedAsync($"UPDATE ReviewRecords SET Comment = 'x' WHERE KycSessionId = {state.Id}")));
        await Assert.ThrowsAsync<SqlException>(() => WithDb(db =>
            db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM ReviewRecords WHERE KycSessionId = {state.Id}")));
        await Assert.ThrowsAsync<SqlException>(() => WithDb(db => db.Database.ExecuteSqlRawAsync("DELETE FROM AdminAuditLogs")));
        Assert.Equal("first note", await WithDb(db => db.ReviewRecords.Where(x => x.KycSessionId == state.Id).Select(x => x.Comment).FirstAsync()));
    }

    [Fact]
    public async Task Applicants_and_anonymous_callers_cannot_review()
    {
        var (state, applicant) = await factory.ManualReviewSessionAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync("/api/reviews/queue")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await applicant.PostAsJsonAsync($"/api/reviews/{state.Id}/actions", Act(ReviewAction.APPROVE))).StatusCode);
    }

    // evidence security

    [Fact]
    public async Task Evidence_is_encrypted_at_rest_and_served_decrypted_with_audit()
    {
        var (state, _, front) = await factory.CompletedSessionAsync();
        var evidence = await WithDb(db => db.CapturedEvidence.AsNoTracking()
            .SingleAsync(e => e.KycSessionId == state.Id && e.EvidenceType == EvidenceType.DOCUMENT_FRONT));

        var onDisk = await File.ReadAllBytesAsync(Path.Combine(factory.StoragePath, evidence.StorageKey));
        Assert.Equal("EKYCENC1", Encoding.ASCII.GetString(onDisk, 0, 8));
        Assert.False(ContainsSequence(onDisk, front.AsSpan(16, 64).ToArray()), "plaintext must not appear on disk");
        Assert.EndsWith(".enc", evidence.StorageKey);

        var admin = await Admin();
        var served = await admin.GetAsync($"/api/admin/sessions/{state.Id}/evidence/{evidence.Id}");
        served.EnsureSuccessStatusCode();
        Assert.Equal(front, await served.Content.ReadAsByteArrayAsync());
        Assert.Contains("no-store", served.Headers.CacheControl!.ToString());

        // Tampering is detected and audited; the image is not served.
        onDisk[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(Path.Combine(factory.StoragePath, evidence.StorageKey), onDisk);
        var tampered = await admin.GetAsync($"/api/admin/sessions/{state.Id}/evidence/{evidence.Id}");
        Assert.Equal(HttpStatusCode.InternalServerError, tampered.StatusCode);
        Assert.Contains("EVIDENCE_UNAVAILABLE", await tampered.Content.ReadAsStringAsync());

        var detail = await (await admin.GetAsync($"/api/admin/sessions/{state.Id}")).ReadAsync<AdminSessionDetailDto>();
        Assert.Contains(detail.EvidenceAccessLog, a => a.Action == "EVIDENCE_VIEWED" && a.UserName == "admin");
        Assert.Contains(detail.EvidenceAccessLog, a => a.Action == "EVIDENCE_ACCESS_FAILED");
        // The API never exposes storage keys or paths.
        Assert.DoesNotContain(evidence.StorageKey, await (await admin.GetAsync($"/api/admin/sessions/{state.Id}")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Legacy_plaintext_evidence_is_encrypted_by_the_migrator_and_never_served_in_plaintext()
    {
        var (state, _, _) = await factory.CompletedSessionAsync();
        var evidence = await WithDb(db => db.CapturedEvidence.AsNoTracking()
            .SingleAsync(e => e.KycSessionId == state.Id && e.EvidenceType == EvidenceType.SELFIE));
        var plain = ApiHelpers.Jpeg(3000);
        await File.WriteAllBytesAsync(Path.Combine(factory.StoragePath, evidence.StorageKey), plain); // simulate a Phase 1 file

        var admin = await Admin();
        Assert.Equal(HttpStatusCode.InternalServerError,
            (await admin.GetAsync($"/api/admin/sessions/{state.Id}/evidence/{evidence.Id}")).StatusCode); // plaintext refused

        using (var scope = factory.Services.CreateScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<EvidenceEncryptionMigrator>().RunAsync(default) >= 1);

        var onDisk = await File.ReadAllBytesAsync(Path.Combine(factory.StoragePath, evidence.StorageKey));
        Assert.Equal("EKYCENC1", Encoding.ASCII.GetString(onDisk, 0, 8));
        using var scope2 = factory.Services.CreateScope();
        Assert.Equal(plain, await scope2.ServiceProvider.GetRequiredService<IEvidenceStorage>().ReadAsync(evidence.StorageKey));
    }

    [Fact]
    public async Task Controlled_deletion_is_admin_only_requires_reason_respects_holds_and_is_audited()
    {
        var admin = await Admin();
        var op = await Operator();

        // Hold: session awaiting review.
        var (review, _) = await factory.ManualReviewSessionAsync();
        var held = await admin.PostAsJsonAsync($"/api/admin/sessions/{review.Id}/evidence/deletions", new { reason = "Applicant request" });
        Assert.Equal(HttpStatusCode.Conflict, held.StatusCode);
        Assert.Contains("EVIDENCE_ON_HOLD", await held.Content.ReadAsStringAsync());

        var (state, _, _) = await factory.CompletedSessionAsync();
        var url = $"/api/admin/sessions/{state.Id}/evidence/deletions";
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync(url, new { reason = "Applicant request" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(url, new { reason = "x" })).StatusCode);

        var keys = await WithDb(db => db.CapturedEvidence.Where(e => e.KycSessionId == state.Id).Select(e => new { e.Id, e.StorageKey }).ToListAsync());
        var res = await (await admin.PostAsJsonAsync(url, new { reason = "Data subject erasure request #123" })).ReadAsync<DeleteEvidenceResponse>();
        Assert.Equal(keys.Count, res.Deleted);
        Assert.All(keys, k => Assert.False(File.Exists(Path.Combine(factory.StoragePath, k.StorageKey))));

        var detail = await (await admin.GetAsync($"/api/admin/sessions/{state.Id}")).ReadAsync<AdminSessionDetailDto>();
        Assert.All(detail.Evidence, e =>
        {
            Assert.NotNull(e.DeletedAt);
            Assert.Equal("admin", e.DeletedBy);
            Assert.Equal("Data subject erasure request #123", e.DeletionReason);
        });
        Assert.Equal(keys.Count, detail.EvidenceAccessLog.Count(a => a.Action == "EVIDENCE_DELETED"));
        Assert.Contains(detail.Events, e => e.EventType == KycEventType.EVIDENCE_DELETED);

        var gone = await admin.GetAsync($"/api/admin/sessions/{state.Id}/evidence/{keys[0].Id}");
        Assert.Equal(HttpStatusCode.Gone, gone.StatusCode);
        Assert.Contains("EVIDENCE_DELETED", await gone.Content.ReadAsStringAsync());

        // Idempotent: nothing left to delete.
        Assert.Equal(0, (await (await admin.PostAsJsonAsync(url, new { reason = "Second attempt" })).ReadAsync<DeleteEvidenceResponse>()).Deleted);
    }

    [Fact]
    public async Task Retention_purges_finished_sessions_and_keeps_sessions_on_hold()
    {
        var (done, _, _) = await factory.CompletedSessionAsync();
        var (review, _) = await factory.ManualReviewSessionAsync();

        int purged;
        using (var scope = factory.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var clock = new FakeClock(DateTimeOffset.UtcNow.AddDays(31));
            var job = RetentionJobs.Create(sp, new RetentionOptions { EvidenceRetentionDays = 30 }, clock);
            purged = await job.RunOnceAsync(default);
        }
        Assert.True(purged >= 3);

        var doneEvidence = await WithDb(db => db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == done.Id).ToListAsync());
        Assert.All(doneEvidence, e => Assert.Equal("system:retention", e.DeletedBy));
        Assert.All(doneEvidence, e => Assert.False(File.Exists(Path.Combine(factory.StoragePath, e.StorageKey))));
        var reviewEvidence = await WithDb(db => db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == review.Id).ToListAsync());
        Assert.All(reviewEvidence, e => Assert.Null(e.DeletedAt)); // on hold: awaiting review
        Assert.True(await WithDb(db => db.AdminAuditLogs.AnyAsync(a => a.Action == "EVIDENCE_PURGED" && a.UserName == "system:retention")));
    }

    // session expiry

    [Fact]
    public async Task Expiry_job_expires_idle_sessions_persists_and_blocks_further_actions()
    {
        var (created, createdClient) = await factory.NewSessionAsync();
        var (started, startedClient) = await factory.NewSessionAsync();
        (await startedClient.PostAsJsonAsync($"/api/kyc/sessions/{started.Id}/start", new { })).EnsureSuccessStatusCode();
        var (reopened, _) = await factory.ManualReviewSessionAsync();
        (await (await Admin()).PostAsJsonAsync($"/api/reviews/{reopened.Id}/actions",
            Act(ReviewAction.REQUEST_INFO, "Need document again", RecaptureTarget.DOCUMENT, "Please capture your document again"))).EnsureSuccessStatusCode();
        var (done, _, _) = await factory.CompletedSessionAsync();

        Task<int> Sweep(TimeSpan ahead)
        {
            var sp = factory.Services;
            var job = new SessionExpiryJob(sp.GetRequiredService<IServiceScopeFactory>(), Options.Create(new SessionExpiryOptions
            {
                IdleTimeoutMinutes = 30, InfoRequestIdleTimeoutHours = 72, MaxLifetimeHours = 24,
            }), new FakeClock(DateTimeOffset.UtcNow.Add(ahead)), NullLogger<SessionExpiryJob>.Instance);
            return job.RunOnceAsync(default);
        }

        Assert.True(await Sweep(TimeSpan.FromMinutes(31)) >= 2);

        var c = await (await createdClient.GetAsync($"/api/kyc/sessions/{created.Id}")).ReadAsync<SessionStateDto>();
        var s = await (await startedClient.GetAsync($"/api/kyc/sessions/{started.Id}")).ReadAsync<SessionStateDto>();
        Assert.Equal(SessionStatus.EXPIRED, c.Status);
        Assert.Equal(SessionStatus.EXPIRED, s.Status);
        Assert.Equal(VerificationOutcome.EXPIRED, s.Outcome);
        Assert.True(s.IsTerminal);
        Assert.Contains("expired", s.StatusMessage, StringComparison.OrdinalIgnoreCase);
        var blocked = await startedClient.CaptureAsync(started.Id, EvidenceType.DOCUMENT_FRONT);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Contains("SESSION_CLOSED", await blocked.Content.ReadAsStringAsync());
        var events = await (await startedClient.GetAsync($"/api/kyc/sessions/{started.Id}/events")).ReadAsync<List<SessionEventDto>>();
        Assert.Contains(events, e => e.EventType == KycEventType.SESSION_EXPIRED);

        // Reopened-for-information and finished sessions are untouched by the short idle timeout.
        Assert.Equal(SessionStatus.IN_PROGRESS, (await WithDb(db => db.KycSessions.AsNoTracking().SingleAsync(x => x.Id == reopened.Id))).Status);
        Assert.Equal(SessionStatus.COMPLETED, (await WithDb(db => db.KycSessions.AsNoTracking().SingleAsync(x => x.Id == done.Id))).Status);

        await Sweep(TimeSpan.FromHours(73));
        Assert.Equal(SessionStatus.EXPIRED, (await WithDb(db => db.KycSessions.AsNoTracking().SingleAsync(x => x.Id == reopened.Id))).Status);
        Assert.Equal(SessionStatus.COMPLETED, (await WithDb(db => db.KycSessions.AsNoTracking().SingleAsync(x => x.Id == done.Id))).Status);

        var admin = await Admin();
        var expiredList = await (await admin.GetAsync("/api/admin/sessions?status=EXPIRED")).ReadAsync<PagedResult<AdminSessionSummaryDto>>();
        Assert.Contains(expiredList.Items, i => i.Id == started.Id);
        var dash = await (await admin.GetAsync("/api/admin/dashboard")).ReadAsync<DashboardDto>();
        Assert.True(dash.Expired >= 3);
    }

    [Fact]
    public async Task Active_sessions_are_not_expired()
    {
        var (fresh, client) = await factory.NewSessionAsync();
        var job = new SessionExpiryJob(factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new SessionExpiryOptions { IdleTimeoutMinutes = 30 }), new FakeClock(DateTimeOffset.UtcNow.AddMinutes(5)),
            NullLogger<SessionExpiryJob>.Instance);
        await job.RunOnceAsync(default);
        Assert.Equal(SessionStatus.CREATED, (await (await client.GetAsync($"/api/kyc/sessions/{fresh.Id}")).ReadAsync<SessionStateDto>()).Status);
    }

    private static bool ContainsSequence(byte[] haystack, byte[] needle) =>
        haystack.AsSpan().IndexOf(needle) >= 0;
}
