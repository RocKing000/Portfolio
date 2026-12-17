using System.Net;
using System.Net.Http.Json;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Models;
using Kyc.API.Services.Ocr;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>
/// Approved rule R1: an expired driving licence is never accepted. Through the real API, workflow, review service and
/// database (LocalDB); the processing service is the in-process fake, which reports expiry like the real one.
/// </summary>
[Collection("ocr")]
public class DlExpiryTests(KycApiFactory factory) : IClassFixture<KycApiFactory>, IAsyncLifetime
{
    // Legacy compatibility set: this class's subject is the single-document station path (decision D6 keeps it for stored cases).
    public Task InitializeAsync() => factory.UseLegacyWorkflowAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private const string Licence = "DRIVING_LICENSE";
    private static DateOnly Today => FakeProcessingClient.TodayInIndia();
    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd");

    private Task<HttpClient> Admin() => factory.LoginAsync("admin", KycApiFactory.AdminPassword);

    private async Task<T> WithDb<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    private void Reset(string? validTill, string type = Licence, string action = "PROCEED", string? expiryOverride = null)
    {
        factory.AssumeModelsApproved = true; // what follows a pass is under test; the gate has its own tests
        var p = factory.Processing;
        p.Outcome = "SUCCESS";
        p.AnalyzeDocumentType = type;
        p.AnalyzeAction = action;
        p.AnalyzeRejectReason = null;
        p.AnalyzeFullAadhaarVisible = false;
        p.UnavailableOnNextFraud = false;
        p.AnalyzeDlValidTill = validTill;
        p.AnalyzeExpiryOverride = expiryOverride;
    }

    /// <summary>Captures the document (front + back) and, once past document verification, the selfie.</summary>
    private async Task<(SessionStateDto State, HttpClient Client)> RunAsync(int maxDocumentAttempts = 1)
    {
        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        var s = state;
        for (var i = 0; i < maxDocumentAttempts; i++)
        {
            s = await (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).ReadAsync<SessionStateDto>();
            if (s.ExpectedCapture == EvidenceType.DOCUMENT_BACK)
                s = await (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).ReadAsync<SessionStateDto>();
            if (s.ExpectedCapture != EvidenceType.DOCUMENT_FRONT) break;
        }
        if (s.ExpectedCapture == EvidenceType.SELFIE)
            s = await (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();
        return (s, client);
    }

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient reviewer, Guid id, DateOnly? expiry = null) =>
        reviewer.PostAsJsonAsync($"/api/reviews/{id}/actions", new
        {
            action = "APPROVE", comment = "Checked the licence image against the extracted data",
            documentExpiryDate = expiry is { } d ? Iso(d) : null,
        });

    private Task<int> AuditCountAsync(string action, Guid sessionId) =>
        WithDb(db => db.AdminAuditLogs.CountAsync(a => a.Action == action && a.NewValue!.Contains(sessionId.ToString())));

    private Task<Kyc.API.Entities.DocumentOcrResult> CurrentResultAsync(Guid sessionId) =>
        WithDb(db => db.DocumentOcrResults.AsNoTracking().SingleAsync(r => r.KycSessionId == sessionId && r.IsCurrent));

    // decision rules through the workflow

    [Fact]
    public async Task Valid_licence_passes_and_the_expiry_decision_is_stored_and_audited()
    {
        Reset(Iso(Today.AddYears(10)));
        var (s, client) = await RunAsync();
        Assert.Equal(SessionStatus.COMPLETED, s.Status);
        var ocr = await (await client.GetAsync($"/api/kyc/sessions/{s.Id}/ocr")).ReadAsync<OcrResultDto>();
        Assert.Equal("VALID", ocr.ExpiryStatus);
        Assert.Equal("EXPIRY_VALID", ocr.ExpiryCode);
        Assert.Equal("Asia/Kolkata", ocr.ExpiryTimeZone);
        Assert.Equal(Iso(Today), ocr.ExpiryEvaluatedOn);

        var row = await CurrentResultAsync(s.Id);
        // Decision D1: the pass is final, so the date read from the licence is gone; the judgement on it stays.
        Assert.Null(row.ExpiryDate);
        Assert.Equal("VALID", row.ExpiryStatus);
        Assert.Equal("OCR", row.ExpiryDecidedBy);
        Assert.Equal(1, await AuditCountAsync("DOCUMENT_EXPIRY_CHECKED", s.Id));
        var events = await client.GetStringAsync($"/api/kyc/sessions/{s.Id}/events");
        Assert.Contains("DOCUMENT_EXPIRY_CHECKED", events);
    }

    [Fact]
    public async Task Licence_expired_yesterday_fails_with_an_expiry_message_not_an_ocr_failure()
    {
        Reset(Iso(Today.AddDays(-1)));
        var (s, client) = await RunAsync();
        Assert.Equal(StationKey.DOCUMENT_CAPTURE, s.CurrentStation);
        Assert.Contains("has expired", s.StatusMessage);
        Assert.DoesNotContain("could not be read", s.StatusMessage);

        var ocr = await (await client.GetAsync($"/api/kyc/sessions/{s.Id}/ocr")).ReadAsync<OcrResultDto>();
        Assert.Equal("REJECT", ocr.RecommendedAction);
        Assert.Equal("EXPIRED", ocr.ExpiryStatus);
        Assert.Equal(["DOCUMENT_EXPIRED"], ocr.RejectReasons);
        Assert.Contains(ocr.Guidance, g => g.Contains("has expired and cannot be accepted"));
        var result = await (await client.GetAsync($"/api/kyc/sessions/{s.Id}/result")).ReadAsync<KycResultDto>();
        Assert.Contains(result.Checks, c => c.CheckType == CheckType.OCR && c.Status == CheckStatus.FAILED);
    }

    [Fact]
    public async Task Licence_expiring_today_is_valid_through_the_day()
    {
        Reset(Iso(Today));
        var (s, client) = await RunAsync();
        Assert.Equal(SessionStatus.COMPLETED, s.Status);
        var ocr = await (await client.GetAsync($"/api/kyc/sessions/{s.Id}/ocr")).ReadAsync<OcrResultDto>();
        Assert.Equal("VALID", ocr.ExpiryStatus);
        Assert.Equal("EXPIRES_TODAY", ocr.ExpiryCode);
    }

    [Fact]
    public async Task Missing_validity_date_asks_for_a_recapture_and_is_not_reported_as_expired()
    {
        Reset(validTill: null);
        var (s, client) = await RunAsync();
        Assert.Equal(StationKey.DOCUMENT_CAPTURE, s.CurrentStation);
        Assert.Contains("could not be read", s.StatusMessage);
        Assert.DoesNotContain("expired", s.StatusMessage);
        var ocr = await (await client.GetAsync($"/api/kyc/sessions/{s.Id}/ocr")).ReadAsync<OcrResultDto>();
        Assert.Equal("RETRY", ocr.RecommendedAction);
        Assert.Equal("UNRESOLVED", ocr.ExpiryStatus);
        Assert.Empty(ocr.RejectReasons);
    }

    [Theory]
    [InlineData("UNRESOLVED:EXPIRY_DATE_AMBIGUOUS")]
    [InlineData("UNRESOLVED:EXPIRY_DATE_INVALID")]
    public async Task Ambiguous_or_invalid_date_goes_to_review_where_it_can_only_be_rejected(string decision)
    {
        Reset(Iso(Today.AddYears(5)), expiryOverride: decision);
        var (s, _) = await RunAsync();
        Assert.Equal(SessionStatus.MANUAL_REVIEW, s.Status);
        var admin = await Admin();

        var r = await ApproveAsync(admin, s.Id);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("EXPIRY_RESOLUTION_REQUIRED", await r.Content.ReadAsStringAsync());
        Assert.Equal(1, await AuditCountAsync("REVIEW_APPROVAL_BLOCKED", s.Id));
        Assert.Equal(ReviewStatus.PENDING, await WithDb(db => db.KycSessions.Where(x => x.Id == s.Id).Select(x => x.ReviewStatus).SingleAsync()));

        (await admin.RejectAsync(s.Id, "The validity date cannot be read")).EnsureSuccessStatusCode();
        Assert.Equal("UNRESOLVED", (await CurrentResultAsync(s.Id)).ExpiryStatus);
    }

    [Theory]
    [InlineData("APPROVE")]
    [InlineData("REJECT")]
    [InlineData("COMMENT")]
    public async Task A_reviewer_cannot_enter_an_expiry_date_through_any_action(string action)
    {
        Reset(Iso(Today.AddYears(5)), expiryOverride: "UNRESOLVED:EXPIRY_DATE_AMBIGUOUS");
        var (s, _) = await RunAsync();
        var admin = await Admin();
        var before = await CurrentResultAsync(s.Id);

        foreach (var entered in new[] { Today.AddDays(-1), Today, Today.AddYears(3) })
        {
            var r = await admin.PostAsJsonAsync($"/api/reviews/{s.Id}/actions",
                new { action, comment = "Read the date from the image", documentExpiryDate = Iso(entered) });
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Contains("documentExpiryDate", await r.Content.ReadAsStringAsync());
        }
        var after = await CurrentResultAsync(s.Id);
        Assert.Equal((before.ExpiryStatus, before.ExpiryCode, before.ExpiryDate, before.ExpiryDecidedBy),
            (after.ExpiryStatus, after.ExpiryCode, after.ExpiryDate, after.ExpiryDecidedBy));
        Assert.Equal(0, await WithDb(db => db.ReviewRecords.CountAsync(x => x.KycSessionId == s.Id)));
        Assert.Equal(ReviewStatus.PENDING, await WithDb(db => db.KycSessions.Where(x => x.Id == s.Id).Select(x => x.ReviewStatus).SingleAsync()));
    }

    [Fact]
    public async Task Expired_licence_routed_to_review_after_retries_can_never_be_approved()
    {
        // Test 9: the station fails on every attempt; after the retry limit the station's failure action sends the
        // session to manual review. Approval must still be impossible.
        Reset(Iso(Today.AddDays(-1)));
        var logStart = factory.Logs.Lines.Count;
        var (s, client) = await RunAsync(maxDocumentAttempts: 5);
        Assert.Equal(SessionStatus.MANUAL_REVIEW, s.Status);
        Assert.Equal(3, await WithDb(db => db.DocumentOcrResults.CountAsync(r => r.KycSessionId == s.Id && r.ExpiryStatus == "EXPIRED")));

        var admin = await Admin();
        var blocked = await ApproveAsync(admin, s.Id);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Contains("DOCUMENT_EXPIRED", await blocked.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await ApproveAsync(admin, s.Id, Today.AddYears(2))).StatusCode);
        var session = await WithDb(db => db.KycSessions.AsNoTracking().SingleAsync(x => x.Id == s.Id));
        Assert.Equal(ReviewStatus.PENDING, session.ReviewStatus);
        Assert.Equal(SessionStatus.MANUAL_REVIEW, session.Status);
        Assert.NotEqual(VerificationOutcome.DEMO_PASSED, session.Outcome);
        Assert.NotEqual(VerificationOutcome.REVIEW_APPROVED, session.Outcome);
        Assert.Equal(0, await WithDb(db => db.ReviewRecords.CountAsync(x => x.KycSessionId == s.Id && x.Action == ReviewAction.APPROVE)));
        Assert.Equal(3, await AuditCountAsync("DOCUMENT_EXPIRY_CHECKED", s.Id));

        // Nothing about this decision exposes the licence number.
        var full = FakeProcessingClient.FullIdentifiers[Licence];
        var bodies = new[]
        {
            await client.GetStringAsync($"/api/kyc/sessions/{s.Id}/ocr"),
            await admin.GetStringAsync($"/api/admin/sessions/{s.Id}/ocr"),
            await admin.GetStringAsync("/api/admin/audit-logs?pageSize=200"),
            string.Join("\n", factory.Logs.Lines.Skip(logStart)),
        };
        foreach (var b in bodies) Assert.DoesNotContain(MaskingPolicyService.Normalise(full), MaskingPolicyService.Normalise(b));
    }

    [Fact]
    public async Task Expired_licence_recaptured_unreadably_still_cannot_be_approved()
    {
        // First attempt: established expired. Second attempt (same licence, e.g. with glare): unresolved -> review.
        Reset(Iso(Today.AddDays(-30)));
        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT);
        var s = await (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).ReadAsync<SessionStateDto>();
        Assert.Contains("has expired", s.StatusMessage);

        factory.Processing.AnalyzeExpiryOverride = "UNRESOLVED:EXPIRY_UNCERTAIN";
        await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT);
        s = await (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).ReadAsync<SessionStateDto>();
        if (s.ExpectedCapture == EvidenceType.SELFIE)
            s = await (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();
        Assert.Equal(SessionStatus.MANUAL_REVIEW, s.Status);

        var r = await ApproveAsync(await Admin(), s.Id);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("DOCUMENT_EXPIRED", await r.Content.ReadAsStringAsync());
        Assert.True(await WithDb(db => db.AdminAuditLogs.AnyAsync(a => a.Action == "REVIEW_APPROVAL_BLOCKED"
            && a.NewValue!.Contains("EXPIRED_LICENCE_PRESENTED_AGAIN") && a.NewValue.Contains(s.Id.ToString()))));
    }

    [Fact]
    public async Task Valid_licence_that_expires_while_waiting_for_review_is_blocked_on_approval()
    {
        Reset(Iso(Today.AddYears(1)));
        factory.Processing.Outcome = "LOW_FACE"; // the face match sends the session to review; the licence itself is valid
        var (s, client) = await RunAsync();
        for (var i = 0; i < 4 && s.ExpectedCapture == EvidenceType.SELFIE; i++) // face-match retries, then review
            s = await (await client.CaptureAsync(s.Id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();
        Assert.Equal(SessionStatus.MANUAL_REVIEW, s.Status);
        Assert.Equal("VALID", (await CurrentResultAsync(s.Id)).ExpiryStatus);

        // Simulate the passage of time: the stored validity date is now in the past.
        await WithDb(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE DocumentOcrResults SET ExpiryDate = {Today.AddDays(-1).ToDateTime(TimeOnly.MinValue)} WHERE KycSessionId = {s.Id} AND IsCurrent = 1"));

        var r = await ApproveAsync(await Admin(), s.Id);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("DOCUMENT_EXPIRED", await r.Content.ReadAsStringAsync());
        var row = await CurrentResultAsync(s.Id);
        Assert.Equal("EXPIRED", row.ExpiryStatus);
        Assert.Equal("system:document-expiry", row.ExpiryDecidedBy);
    }

    [Fact]
    public async Task Database_refuses_to_change_an_expired_status()
    {
        Reset(Iso(Today.AddDays(-1)));
        var (s, _) = await RunAsync();
        await Assert.ThrowsAsync<SqlException>(() => WithDb(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE DocumentOcrResults SET ExpiryStatus = 'VALID' WHERE KycSessionId = {s.Id}")));
        await Assert.ThrowsAsync<SqlException>(() => WithDb(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE DocumentOcrResults SET ExpiryDate = '2099-01-01' WHERE KycSessionId = {s.Id}")));
        Assert.Equal("EXPIRED", (await WithDb(db => db.DocumentOcrResults.AsNoTracking().SingleAsync(r => r.KycSessionId == s.Id))).ExpiryStatus);
        // Other columns of the row can still change (e.g. it stops being the current result).
        await WithDb(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE DocumentOcrResults SET IsCurrent = 0 WHERE KycSessionId = {s.Id}"));
    }

    [Fact]
    public async Task Licence_without_an_expiry_decision_is_never_passed_automatically()
    {
        // An older processing service (catalogue v1) returns no expiry decision: the API treats it as unresolved.
        Reset(Iso(Today.AddYears(5)));
        factory.Processing.AnalyzeExpiryOverride = null;
        var original = factory.Processing.AnalyzeDocumentType;
        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        factory.Processing.SuppressExpiry = true;
        try
        {
            await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT);
            var s = await (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).ReadAsync<SessionStateDto>();
            if (s.ExpectedCapture == EvidenceType.SELFIE)
                s = await (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();
            Assert.Equal(SessionStatus.MANUAL_REVIEW, s.Status);
            var row = await CurrentResultAsync(s.Id);
            Assert.Equal("UNRESOLVED", row.ExpiryStatus);
            Assert.Equal("EXPIRY_NOT_EVALUATED", row.ExpiryCode);
            var r = await ApproveAsync(await Admin(), s.Id);
            Assert.Contains("EXPIRY_RESOLUTION_REQUIRED", await r.Content.ReadAsStringAsync());
        }
        finally
        {
            factory.Processing.SuppressExpiry = false;
            factory.Processing.AnalyzeDocumentType = original;
        }
    }

    // the other four document types are unaffected

    [Theory]
    [InlineData("AADHAAR")]
    [InlineData("PAN")]
    [InlineData("PASSPORT")]
    [InlineData("VOTER_ID")]
    public async Task Other_document_types_have_no_expiry_decision_and_can_be_approved_by_a_reviewer(string type)
    {
        Reset(validTill: null, type: type, action: "MANUAL_REVIEW");
        var (s, client) = await RunAsync();
        Assert.Equal(SessionStatus.MANUAL_REVIEW, s.Status);
        var ocr = await (await client.GetAsync($"/api/kyc/sessions/{s.Id}/ocr")).ReadAsync<OcrResultDto>();
        Assert.Null(ocr.ExpiryStatus);
        Assert.Empty(ocr.RejectReasons);
        Assert.Equal(0, await AuditCountAsync("DOCUMENT_EXPIRY_CHECKED", s.Id));
        // This factory stands in approved models, so nothing blocks and one reviewer decides.
        var approved = await (await Admin()).ReviewAsync(s.Id, ReviewAction.APPROVE, evidence: await factory.CurrentEvidenceAsync(s.Id));
        Assert.True(approved.IsSuccessStatusCode, await approved.Content.ReadAsStringAsync());
    }
}
