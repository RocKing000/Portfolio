using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.DTOs.Processing;
using Kyc.API.Models;
using Kyc.API.Services;
using Kyc.API.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kyc.Tests.Integration;

internal static class Ws1
{
    public static Type Response(string name) => name switch
    {
        "detect" => typeof(DocumentDetectionResponse), "analyze" => typeof(DocumentAnalyzeResponse),
        "qr" => typeof(QrBarcodeResponse), "fraud" => typeof(FraudDetectionResponse),
        "face" => typeof(FaceDetectionResponse), "liveness" => typeof(LivenessResponse),
        _ => throw new ArgumentException(name),
    };

    public static void Reset(FakeProcessingClient p)
    {
        p.NoAnswer.Clear();
        p.ResetAnalyze();
        p.Outcome = "SUCCESS";
        p.AnalyzeDocumentType = "PAN";
        p.AnalyzeAction = "PROCEED";
        p.UnavailableOnNextFraud = false;
    }

    public static async Task<T> Db<T>(this KycApiFactory factory, Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    public static async Task<SessionStateDto> OkState(this HttpResponseMessage r)
    {
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return await r.ReadAsync<SessionStateDto>();
    }

    public static StationStatus Status(this SessionStateDto s, StationKey key) => s.Stations.Single(x => x.Key == key).Status;

    /// <summary>The check was recorded as not performed: inconclusive, never passed, never failed.</summary>
    public static async Task AssertNotPerformed(this KycApiFactory factory, Guid id, CheckType type)
    {
        var results = await factory.Db(db => db.VerificationResults.AsNoTracking()
            .Where(r => r.KycSessionId == id && r.CheckType == type && r.IsCurrent).ToListAsync());
        Assert.Equal(CheckStatus.INCONCLUSIVE, Assert.Single(results).Status);
    }

    public static async Task AssertNothingDecidedOrDeleted(this KycApiFactory factory, Guid id)
    {
        Assert.Equal(0, await factory.Db(db => db.CasePurges.CountAsync(p => p.KycSessionId == id)));
        Assert.Equal(0, await factory.Db(db => db.ExpiredEvidencePurges.CountAsync(p => p.KycSessionId == id)));
        Assert.Equal(0, await factory.Db(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == id && e.DeletedAt != null)));
        var outcome = await factory.Db(db => db.KycSessions.Where(s => s.Id == id).Select(s => s.Outcome).SingleAsync());
        Assert.False(FinalDecision.IsFinal(outcome));
        Assert.NotEqual(VerificationOutcome.DEMO_FAILED, outcome);
    }
}

/// <summary>D3 and D7 over the real API on the legacy (seeded default) path.</summary>
public class Ws1ExceptionApiTests : IClassFixture<KycApiFactory>
{
    private readonly KycApiFactory factory;

    public Ws1ExceptionApiTests(KycApiFactory factory)
    {
        this.factory = factory;
        Ws1.Reset(factory.Processing);
    }

    private async Task<(Guid Id, HttpClient Client, SessionStateDto State)> DocumentsAsync()
    {
        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        var after = await (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).OkState();
        return (state.Id, client, after);
    }

    [Theory]
    [InlineData("detect", "UNAVAILABLE", CheckType.DOCUMENT_DETECTION)]
    [InlineData("detect", "FAILED", CheckType.DOCUMENT_DETECTION)]
    [InlineData("analyze", "UNAVAILABLE", CheckType.OCR)]
    [InlineData("analyze", "UNSUPPORTED", CheckType.OCR)]
    [InlineData("qr", "UNSUPPORTED", CheckType.QR_BARCODE)]
    [InlineData("fraud", "UNAVAILABLE", CheckType.FRAUD_DETECTION)]
    [InlineData("fraud", "FAILED", CheckType.FRAUD_DETECTION)]
    public async Task A_document_check_without_an_answer_goes_to_a_person_without_a_retake(string response, string status, CheckType check)
    {
        factory.Processing.NoAnswer[Ws1.Response(response)] = status;
        var (id, _, state) = await DocumentsAsync();

        Assert.Equal(StationStatus.MANUAL_REVIEW, state.Status(StationKey.DOCUMENT_VERIFICATION));
        Assert.Equal((StationKey.SELFIE_CAPTURE, true), (state.CurrentStation, state.ManualReviewRequired));
        Assert.Equal(0, state.Stations.Single(s => s.Key == StationKey.DOCUMENT_VERIFICATION).RetriesUsed);
        await factory.AssertNotPerformed(id, check);
        if (response == "analyze")
            Assert.Equal(0, await factory.Db(db => db.DocumentOcrResults.CountAsync(r => r.KycSessionId == id)));
        await factory.AssertNothingDecidedOrDeleted(id);
    }

    [Theory]
    [InlineData("face", "UNAVAILABLE", CheckType.FACE_DETECTION)]
    [InlineData("liveness", "UNSUPPORTED", CheckType.LIVENESS)]
    [InlineData("liveness", "FAILED", CheckType.LIVENESS)]
    public async Task A_biometric_check_without_an_answer_goes_to_a_person_without_a_retake(string response, string status, CheckType check)
    {
        factory.Processing.NoAnswer[Ws1.Response(response)] = status;
        var (id, client, _) = await DocumentsAsync();
        var state = await (await client.CaptureAsync(id, EvidenceType.SELFIE)).OkState();

        Assert.Equal((SessionStatus.MANUAL_REVIEW, StationStatus.MANUAL_REVIEW), (state.Status, state.Status(StationKey.BIOMETRIC_VERIFICATION)));
        await factory.AssertNotPerformed(id, check);
        await factory.AssertNothingDecidedOrDeleted(id);
    }

    [Fact]
    public async Task A_selfie_timeout_is_queued_for_review_keeps_everything_and_cannot_be_approved()
    {
        var (id, client, _) = await DocumentsAsync();
        await factory.Db(async db =>
        {
            var session = await db.KycSessions.SingleAsync(s => s.Id == id);
            var progress = JsonNode.Parse(session.StationProgressJson)!.AsArray();
            var selfie = progress.Single(p => p!["key"]!.ToString() is "SELFIE_CAPTURE" or "4")!;
            selfie["startedAt"] = DateTimeOffset.UtcNow.AddSeconds(-3600);
            selfie["retriesUsed"] = 2;
            session.StationProgressJson = progress.ToJsonString();
            return await db.SaveChangesAsync();
        });

        var state = await (await client.GetAsync($"/api/kyc/sessions/{id}")).OkState();
        Assert.Equal((SessionStatus.MANUAL_REVIEW, VerificationOutcome.MANUAL_REVIEW, ReviewStatus.PENDING),
            (state.Status, state.Outcome, state.ReviewStatus));
        await factory.AssertNothingDecidedOrDeleted(id);

        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        // Not even the exception route with a second approver (D4) gets past a step that never ran or could not be read.
        var approve = await factory.ApproveByExceptionAsync(admin, id);
        Assert.Equal(HttpStatusCode.Conflict, approve.StatusCode);
        Assert.Contains("ORIGINALS_UNAVAILABLE", await approve.Content.ReadAsStringAsync());
        await factory.AssertNothingDecidedOrDeleted(id);
    }

    [Fact]
    public async Task An_outage_followed_by_inactivity_is_a_review_case_not_an_expired_one()
    {
        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        factory.Processing.Outcome = "UNAVAILABLE";
        var waiting = await (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).OkState();
        Assert.Equal((SessionStatus.IN_PROGRESS, true), (waiting.Status, waiting.ProcessingPending));

        var sp = factory.Services;
        await new SessionExpiryJob(sp.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new SessionExpiryOptions { IdleTimeoutMinutes = 30 }), new FakeClock(DateTimeOffset.UtcNow.AddMinutes(31)),
            NullLogger<SessionExpiryJob>.Instance).RunOnceAsync(default);

        var after = await (await client.GetAsync($"/api/kyc/sessions/{state.Id}")).OkState();
        Assert.Equal((SessionStatus.MANUAL_REVIEW, ReviewStatus.PENDING), (after.Status, after.ReviewStatus));
        await factory.AssertNothingDecidedOrDeleted(state.Id);
    }
}

/// <summary>D7 over the real API on the requirements-driven path. Its own host: it changes the default workflow.</summary>
public class Ws1RequirementExceptionApiTests : IClassFixture<KycApiFactory>
{
    private readonly KycApiFactory factory;

    public Ws1RequirementExceptionApiTests(KycApiFactory factory)
    {
        this.factory = factory;
        Ws1.Reset(factory.Processing);
    }

    private async Task<(Guid Id, HttpClient Client)> SessionAsync(RequiredDocumentType type, params string[] sides)
    {
        factory.Processing.AnalyzeFollowHint = true;
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var code = "WS1_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var draft = await (await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(code, $"WS1 {code}", "test"))).ReadAsync<WorkflowVersionDto>();
        var requirement = new RequirementInput("DOC", "Document", type, true, 1, null, null, null, null, true, 2, null, null, null,
            sides.Select((s, i) => new RequirementSideInput(s, s, null, i + 1, true)).ToList());
        (await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/requirements", new SetRequirementsRequest([requirement]), ApiHelpers.Json)).EnsureSuccessStatusCode();
        var published = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null))).ReadAsync<WorkflowVersionDto>();
        (await admin.PostAsync($"/api/workflows/definitions/{published.WorkflowDefinitionId}/default", null)).EnsureSuccessStatusCode();

        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        return (state.Id, client);
    }

    private static async Task<HttpResponseMessage> Cap(HttpClient c, Guid id, string side)
    {
        var file = new ByteArrayContent(ApiHelpers.Jpeg());
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        var form = new MultipartFormDataContent { { new StringContent("0"), "expectedAttempt" }, { file, "file", "capture.jpg" } };
        var r = await c.PostAsync($"/api/kyc/sessions/{id}/requirements/DOC/sides/{side}/capture", form);
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return r;
    }

    private static async Task<SessionStateDto> State(HttpClient c, Guid id) => await (await c.GetAsync($"/api/kyc/sessions/{id}")).OkState();

    private static async Task<RequirementItemDto> Item(HttpClient c, Guid id) =>
        (await (await c.GetAsync($"/api/kyc/sessions/{id}/requirements")).ReadAsync<RequirementsOverviewDto>()).Requirements.Single();

    [Theory]
    [InlineData("detect", "UNAVAILABLE", CheckType.DOCUMENT_DETECTION, "DOCUMENT_DETECTION_NOT_PERFORMED")]
    [InlineData("fraud", "UNSUPPORTED", CheckType.FRAUD_DETECTION, "FRAUD_CHECK_NOT_PERFORMED")]
    [InlineData("fraud", "FAILED", CheckType.FRAUD_DETECTION, "FRAUD_CHECK_NOT_PERFORMED")]
    public async Task A_check_without_an_answer_holds_the_requirement_for_a_person(string response, string status, CheckType check, string code)
    {
        factory.Processing.NoAnswer[Ws1.Response(response)] = status;
        var (id, client) = await SessionAsync(RequiredDocumentType.PAN, "FRONT");
        await Cap(client, id, "FRONT");

        var state = await State(client, id);
        Assert.Equal((StationStatus.MANUAL_REVIEW, StationKey.SELFIE_CAPTURE), (state.Status(StationKey.DOCUMENT_VERIFICATION), state.CurrentStation));
        var item = await Item(client, id);
        Assert.Equal("MANUAL_REVIEW", item.ProcessingStatus);
        Assert.Contains(code, item.ProcessingReasons!);
        await factory.AssertNotPerformed(id, check);
        await factory.AssertNothingDecidedOrDeleted(id);
    }

    [Theory]
    [InlineData("UNAVAILABLE")]
    [InlineData("UNSUPPORTED")]
    public async Task An_unread_licence_is_unverified_is_not_retaken_and_cannot_be_approved(string status)
    {
        factory.Processing.NoAnswer[typeof(DocumentAnalyzeResponse)] = status;
        var (id, client) = await SessionAsync(RequiredDocumentType.DRIVING_LICENSE, "FRONT", "BACK");
        await Cap(client, id, "FRONT");
        await Cap(client, id, "BACK");

        var state = await State(client, id);
        Assert.Equal((StationKey.SELFIE_CAPTURE, true), (state.CurrentStation, state.ManualReviewRequired));
        Assert.Equal("MANUAL_REVIEW", (await Item(client, id)).ProcessingStatus);
        Assert.Equal(0, await factory.Db(db => db.DocumentOcrResults.CountAsync(r => r.KycSessionId == id)));
        await factory.AssertNotPerformed(id, CheckType.OCR);

        (await client.CaptureAsync(id, EvidenceType.SELFIE)).EnsureSuccessStatusCode();
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        // Not even the exception route with a second approver (D4) gets past a step that never ran or could not be read.
        var approve = await factory.ApproveByExceptionAsync(admin, id);
        Assert.Equal(HttpStatusCode.Conflict, approve.StatusCode);
        Assert.Contains("LICENCE_EXPIRY_UNRESOLVED", await approve.Content.ReadAsStringAsync());
        await factory.AssertNothingDecidedOrDeleted(id);
    }

    [Fact]
    public async Task A_missing_detection_answer_is_not_forgotten_when_a_later_outage_forces_a_retry()
    {
        factory.Processing.NoAnswer[typeof(DocumentDetectionResponse)] = "UNAVAILABLE";
        factory.Processing.UnavailableOnNextFraud = true;
        var (id, client) = await SessionAsync(RequiredDocumentType.PAN, "FRONT");
        await Cap(client, id, "FRONT");

        (await client.PostAsync($"/api/kyc/sessions/{id}/process", null)).EnsureSuccessStatusCode();
        Assert.Equal("MANUAL_REVIEW", (await Item(client, id)).ProcessingStatus);
        await factory.AssertNotPerformed(id, CheckType.DOCUMENT_DETECTION);
    }

    [Fact]
    public async Task A_check_that_was_unavailable_is_run_again_and_not_skipped_because_the_reading_is_reused()
    {
        factory.Processing.UnavailableOnNextFraud = true;
        var (id, client) = await SessionAsync(RequiredDocumentType.PAN, "FRONT");
        await Cap(client, id, "FRONT");
        Assert.True((await State(client, id)).ProcessingPending);

        var state = await (await client.PostAsync($"/api/kyc/sessions/{id}/process", null)).OkState();
        Assert.Equal(StationKey.SELFIE_CAPTURE, state.CurrentStation);
        Assert.Equal(1, factory.Processing.AnalyzeCalls);
        Assert.Equal(1, await factory.Db(db => db.VerificationResults.CountAsync(r => r.KycSessionId == id && r.CheckType == CheckType.FRAUD_DETECTION)));
    }
}
