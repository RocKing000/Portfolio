using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services;
using Kyc.API.Services.Ocr;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kyc.Tests.Integration;

/// <summary>
/// OCR MVP rules through the real API and database (processing service faked at the contract level, all data synthetic):
/// full text encrypted, authorised views only, human review ends with Approve or Reject, and the final decision purges images,
/// unmasked text and stored identifiers while masked text and results stay.
/// </summary>
public class OcrMvpTests(ExceptionMechanicsFactory factory) : IClassFixture<ExceptionMechanicsFactory>, IAsyncLifetime
{
    // Legacy compatibility set: this class's subject is the single-document station path (decision D6 keeps it for stored cases).
    public Task InitializeAsync() => factory.UseLegacyWorkflowAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private const string Pan = "ABCPD1234E";

    private Task<HttpClient> Admin() => factory.LoginAsync("admin", KycApiFactory.AdminPassword);
    private Task<HttpClient> Operator() => factory.LoginAsync("operator", KycApiFactory.OperatorPassword);

    private async Task<T> WithDb<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    private async Task<(Guid Id, HttpClient Applicant)> SessionAsync(string action)
    {
        var p = factory.Processing;
        p.Outcome = "SUCCESS";
        p.AnalyzeDocumentType = "PAN";
        p.AnalyzeAction = action;
        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).EnsureSuccessStatusCode();
        return (state.Id, client);
    }

    private async Task<(Guid Id, HttpClient Applicant)> PendingReviewAsync()
    {
        var s = await SessionAsync("MANUAL_REVIEW");
        Assert.Equal(ReviewStatus.PENDING, await WithDb(db => db.KycSessions.Where(x => x.Id == s.Id).Select(x => x.ReviewStatus).SingleAsync()));
        return s;
    }

    private static async Task<OcrResultDto> ResultAsync(HttpClient staff, Guid sessionId) =>
        (await (await staff.GetAsync($"/api/admin/sessions/{sessionId}/ocr")).ReadAsync<List<OcrResultDto>>()).Single();

    private Task<HttpResponseMessage> DecideAsync(HttpClient staff, Guid id, ReviewAction action, string comment = ReviewSupport.ExceptionRationale) =>
        action switch
        {
            ReviewAction.APPROVE => factory.ApproveByExceptionAsync(staff, id, comment),
            ReviewAction.REJECT => staff.RejectAsync(id, comment),
            _ => staff.ReviewAsync(id, action, comment),
        };

    private static Task<HttpResponseMessage> RevealAsync(HttpClient staff, Guid id, Guid resultId) =>
        staff.PostAsJsonAsync($"/api/admin/sessions/{id}/ocr/{resultId}/text/unmask", new { reason = "Checking the reading for review" });

    private Task<(int Images, int UnmaskedText, int MaskedText, int Identifiers)> CountsAsync(Guid id) => WithDb(async db => (
        await db.CapturedEvidence.CountAsync(e => e.KycSessionId == id && e.DeletedAt == null),
        await db.DocumentOcrTexts.CountAsync(t => t.KycSessionId == id && t.UnmaskedCiphertext != null),
        await db.DocumentOcrTexts.CountAsync(t => t.KycSessionId == id),
        await db.RestrictedIdentifiers.CountAsync(x => x.KycSessionId == id)));

    [Fact]
    public async Task Full_text_is_stored_encrypted_and_shown_only_to_authorised_staff()
    {
        var logStart = factory.Logs.Lines.Count;
        var (id, applicant) = await PendingReviewAsync();
        var admin = await Admin();
        var ocr = await ResultAsync(admin, id);
        Assert.True(ocr is { HasText: true, CanUnmaskText: true, RegistryVersion: not null });
        var field = ocr.Fields.Single(f => f.Name == "panNumber");
        Assert.Equal(("identity.pan_number", "AMBIGUOUS", "OCR"), (field.CanonicalKey, field.Status, field.Source));

        var maskedResponse = await admin.GetAsync($"/api/admin/sessions/{id}/ocr/{ocr.Id}/text");
        Assert.True(maskedResponse.Headers.CacheControl!.NoStore);
        var masked = await maskedResponse.ReadAsync<OcrTextDto>();
        Assert.False(masked.Unmasked);
        Assert.Equal(["FRONT", "BACK"], masked.Pages.Select(p => p.Side));
        Assert.DoesNotContain(Pan, JsonSerializer.Serialize(masked));
        Assert.Contains("SAMPLE PERSON", masked.Pages[0].Lines.Select(l => l.Text));

        // Operators see the masked form but may not reveal.
        var op = await Operator();
        Assert.False((await ResultAsync(op, id)).CanUnmaskText);
        Assert.Equal(HttpStatusCode.Forbidden, (await RevealAsync(op, id, ocr.Id)).StatusCode);

        var full = await (await RevealAsync(admin, id, ocr.Id)).ReadAsync<OcrTextDto>();
        Assert.True(full.Unmasked);
        Assert.Contains(Pan, full.Pages[0].Lines.Select(l => l.Text));

        // The applicant has no text, no candidates and no route to either.
        var own = await (await applicant.GetAsync($"/api/kyc/sessions/{id}/ocr")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(Pan, own);
        Assert.Contains("\"hasText\":false", own);
        Assert.Equal(HttpStatusCode.Unauthorized, (await applicant.GetAsync($"/api/admin/sessions/{id}/ocr/{ocr.Id}/text")).StatusCode);

        // Neither the database columns nor logs, events or audit records hold the readable value.
        var row = await WithDb(db => db.DocumentOcrTexts.AsNoTracking().SingleAsync(t => t.KycSessionId == id));
        Assert.DoesNotContain(Pan, System.Text.Encoding.UTF8.GetString(row.UnmaskedCiphertext!));
        var records = await WithDb(async db => string.Join("\n", await db.AdminAuditLogs.Select(a => a.NewValue ?? "").ToListAsync())
            + string.Join("\n", await db.KycSessionEvents.Where(e => e.KycSessionId == id).Select(e => (e.DataJson ?? "") + e.Message).ToListAsync()));
        Assert.DoesNotContain(Pan, records);
        Assert.DoesNotContain(Pan, string.Join("\n", factory.Logs.Lines.Skip(logStart)));
        Assert.Equal(1, await WithDb(db => db.AdminAuditLogs.CountAsync(a => a.EntityId == ocr.Id.ToString() && a.Action == "OCR_TEXT_UNMASKED")));
    }

    [Theory]
    [InlineData(ReviewAction.APPROVE)]
    [InlineData(ReviewAction.REJECT)]
    public async Task A_final_decision_purges_raw_material_and_every_personal_value(ReviewAction decision)
    {
        var (id, _) = await PendingReviewAsync();
        var admin = await Admin();
        var before = await ResultAsync(admin, id);
        var counts = await CountsAsync(id);
        Assert.True(counts is { Images: > 0, UnmaskedText: 1, MaskedText: 1, Identifiers: 1 });

        // A comment is required either way, and a note alone purges nothing.
        Assert.Equal(HttpStatusCode.BadRequest, (await DecideAsync(admin, id, decision, "")).StatusCode);
        (await DecideAsync(admin, id, ReviewAction.COMMENT, "Looking at it")).EnsureSuccessStatusCode();
        Assert.Equal(counts, await CountsAsync(id));

        (await DecideAsync(admin, id, decision)).EnsureSuccessStatusCode();
        Assert.Equal((0, 0, 0, 0), await CountsAsync(id));

        // Decision D1: what was read and how it was judged stays; the values and the text do not.
        var after = await ResultAsync(admin, id);
        Assert.Equal(before.Fields.Select(f => (f.Name, f.Status, f.ValidationStatus)),
            after.Fields.Select(f => (f.Name, f.Status, f.ValidationStatus)));
        Assert.All(after.Fields, f => Assert.Null(f.Value));
        Assert.True(after is { HasText: false, CanUnmaskText: false, CanUnmask: false });
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/admin/sessions/{id}/ocr/{after.Id}/text")).StatusCode);
        Assert.False((await RevealAsync(admin, id, after.Id)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task Pending_cases_keep_everything_even_past_the_retention_period()
    {
        var (id, _) = await PendingReviewAsync();
        var counts = await CountsAsync(id);
        using var scope = factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var job = RetentionJobs.Create(sp, new RetentionOptions { EvidenceRetentionDays = 30 }, new FakeClock(DateTimeOffset.UtcNow.AddDays(90)));
        await job.RunOnceAsync(default);
        Assert.Equal(counts, await CountsAsync(id));
    }

    [Fact]
    public async Task An_automated_pass_is_a_final_decision_and_purges_the_raw_material()
    {
        factory.AssumeModelsApproved = true; // no real case can pass today; this is the rule for one that does
        Guid id;
        try { (id, _) = await SessionAsync("PROCEED"); }
        finally { factory.AssumeModelsApproved = false; }
        Assert.Equal((0, 0, 0, 0), await CountsAsync(id));
        var purge = await WithDb(db => db.CasePurges.AsNoTracking().SingleAsync(x => x.KycSessionId == id));
        Assert.Equal((CasePurgeStatus.COMPLETED, VerificationOutcome.DEMO_PASSED, 3), (purge.Status, purge.Trigger, purge.ImagesDeleted));
    }

    [Fact]
    public async Task Sessions_created_before_the_rule_are_not_purged_by_a_decision()
    {
        var (id, _) = await PendingReviewAsync();
        await WithDb(db => db.KycSessions.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.RawPurgeOnDecision, false)));
        var counts = await CountsAsync(id);
        (await DecideAsync(await Admin(), id, ReviewAction.APPROVE)).EnsureSuccessStatusCode();
        Assert.Equal(counts, await CountsAsync(id));
    }

    [Fact]
    public async Task Request_for_information_is_refused_unless_enabled()
    {
        using var strict = new ApproveRejectOnlyFactory();
        var (state, _) = await strict.ManualReviewSessionAsync();
        var admin = await strict.LoginAsync("admin", KycApiFactory.AdminPassword);
        var r = await admin.PostAsJsonAsync($"/api/reviews/{state.Id}/actions",
            new { action = "REQUEST_INFO", comment = "Please recapture", recaptureTarget = "SELFIE", applicantMessage = "Take it again" });
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("REQUEST_INFO_DISABLED", await r.Content.ReadAsStringAsync());
        Assert.False(new ReviewOptions().AllowRequestInfo); // the shipped default
    }

    private sealed class ApproveRejectOnlyFactory : KycApiFactory
    {
        protected override bool ExceptionsUnrestricted => true;

        protected override IReadOnlyDictionary<string, string?> ExtraSettings =>
            new Dictionary<string, string?> { ["Review:AllowRequestInfo"] = "false" };
    }
}
