using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services;
using Kyc.API.Services.FaceMatch;
using Kyc.API.Services.Liveness;
using Kyc.API.Services.Workflow;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Kyc.Tests.Integration;

/// <summary>As shipped: face matching on, no model approved, no threshold, no document type excused from a portrait.</summary>
public sealed class FaceMatchShippedFactory : KycApiFactory
{
    protected override bool RoutingOpened => true; // the route-replacement journeys run on a routed version
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["FaceMatch:Enabled"] = "true",
        ["FaceMatch:AssessmentTimeoutSeconds"] = "2",
    };
}

/// <summary>TEST-ONLY model id and threshold, to exercise the pass / below-threshold paths. No such model or number exists.</summary>
public class FaceMatchGatedFactory : KycApiFactory
{
    /// <summary>These tests are about how results route a case; the approval gate has its own tests.</summary>
    public FaceMatchGatedFactory() => AssumeModelsApproved = true;
    /// <summary>A passed case is purged at once in the product; the re-run and altered-evidence tests need its images.</summary>
    protected override bool PurgeOnDecision => false;
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["FaceMatch:Enabled"] = "true",
        ["FaceMatch:AssessmentTimeoutSeconds"] = "2",
        ["FaceMatch:ApprovedModelId"] = "fake-embedder",
        ["FaceMatch:CalibratedThreshold"] = "0.40",
        ["FaceMatch:ThresholdEvaluationId"] = "EVAL-TEST-ONLY",
        ["FaceMatch:NoPortraitDocumentTypes:0"] = "VOTER_ID",
        ["Biometrics:AllowMockFaceMatch"] = "false",
    };
}

public sealed class FaceMatchWithLivenessFactory : FaceMatchGatedFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings =>
        new Dictionary<string, string?>(base.ExtraSettings) { ["Liveness:Enabled"] = "true" };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(TestPad.Approve); // the fake PAD model these tests report
    }
}

/// <summary>Shared journey helpers. The processing service is a fake: these tests prove the workflow, never matching accuracy.</summary>
public abstract class FaceMatchJourney(KycApiFactory factory)
{
    protected KycApiFactory Factory => factory;
    protected FakeProcessingClient Fake => factory.Processing;

    protected void Reset(bool embedder = true)
    {
        Fake.Outcome = "SUCCESS";
        Fake.ResetAnalyze();
        Fake.ResetFaceMatch();
        Fake.ResetLiveness();
        Fake.AnalyzeDocumentType = "PAN";
        Fake.FmEmbedderAvailable = embedder;
    }

    protected async Task<(Guid Id, HttpClient Client)> StartAsync()
    {
        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        return (state.Id, client);
    }

    protected static async Task<SessionStateDto> SelfieAsync(HttpClient c, Guid id) =>
        await (await c.CaptureAsync(id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();

    /// <summary>The single-document journey up to (not including) the selfie.</summary>
    protected async Task<(Guid Id, HttpClient Client)> SingleAtSelfieAsync()
    {
        var (id, client) = await StartAsync();
        (await client.CaptureAsync(id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(id, EvidenceType.DOCUMENT_BACK)).EnsureSuccessStatusCode();
        return (id, client);
    }

    protected async Task<T> Db<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    protected Task<List<FaceComparison>> Comparisons(Guid id) =>
        Db(db => db.FaceComparisons.AsNoTracking().Where(c => c.KycSessionId == id && c.IsCurrent).OrderBy(c => c.DocumentKey).ToListAsync());

    protected static async Task<CheckResultDto> FaceMatchResultAsync(HttpClient c, Guid id) =>
        (await c.GetFromJsonAsync<KycResultDto>($"/api/kyc/sessions/{id}/result", ApiHelpers.Json))!.FaceMatch!;

    // multi-document sessions

    protected static RequirementInput R(string key, RequiredDocumentType type, int order, bool required = true) =>
        new(key, key, type, required, order, null, null, null, null, true, 2, null, null, null,
            (type == RequiredDocumentType.PASSPORT ? new[] { "INFO_PAGE", "ADDRESS_PAGE" } : type == RequiredDocumentType.AADHAAR ? ["FRONT", "BACK"] : ["FRONT"])
                .Select((k, i) => new RequirementSideInput(k, k, null, i + 1, true)).ToList());

    protected async Task<HttpClient> UseAsync(params RequirementInput[] requirements)
    {
        Fake.AnalyzeFollowHint = true;
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var code = "FM_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var draft = await (await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(code, $"Face match {code}", "test"))).ReadAsync<WorkflowVersionDto>();
        (await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/requirements", new SetRequirementsRequest(requirements), ApiHelpers.Json)).EnsureSuccessStatusCode();
        var published = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null))).ReadAsync<WorkflowVersionDto>();
        (await admin.PostAsync($"/api/workflows/definitions/{published.WorkflowDefinitionId}/default", null)).EnsureSuccessStatusCode();
        return admin;
    }

    protected static async Task RestoreDefaultAsync(HttpClient admin)
    {
        var definitions = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>();
        var seeded = definitions.Single(d => d.Code == ApiHelpers.SeededDefault);
        if (!seeded.IsDefault) (await admin.PostAsync($"/api/workflows/definitions/{seeded.Id}/default", null)).EnsureSuccessStatusCode();
    }

    protected static async Task CaptureSideAsync(HttpClient c, Guid id, string requirement, string side)
    {
        var form = new MultipartFormDataContent { { new StringContent("0"), "expectedAttempt" } };
        var file = new ByteArrayContent(ApiHelpers.Jpeg());
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "capture.jpg");
        var r = await c.PostAsync($"/api/kyc/sessions/{id}/requirements/{requirement}/sides/{side}/capture", form);
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
    }

    protected static readonly RequirementInput[] ThreeDocuments =
        [R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1), R("PAN_ID", RequiredDocumentType.PAN, 2), R("PASSPORT_ID", RequiredDocumentType.PASSPORT, 3)];

    /// <summary>Aadhaar (front, back), PAN, passport (bio-data page, address page) captured; waiting for the selfie.</summary>
    protected async Task<(Guid Id, HttpClient Client)> ThreeAtSelfieAsync()
    {
        var (id, client) = await StartAsync();
        await CaptureSideAsync(client, id, "AADHAAR_ID", "FRONT");
        await CaptureSideAsync(client, id, "AADHAAR_ID", "BACK");
        await CaptureSideAsync(client, id, "PAN_ID", "FRONT");
        await CaptureSideAsync(client, id, "PASSPORT_ID", "INFO_PAGE");
        await CaptureSideAsync(client, id, "PASSPORT_ID", "ADDRESS_PAGE");
        return (id, client);
    }
}

public class FaceMatchShippedTests(FaceMatchShippedFactory factory) : FaceMatchJourney(factory), IClassFixture<FaceMatchShippedFactory>
{
    [Fact]
    public void The_shipped_configuration_names_no_model_no_threshold_and_no_excused_document()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Kyc.slnx"))) dir = dir.Parent;
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "Kyc.API", "appsettings.json")));
        var o = json.RootElement.GetProperty("FaceMatch");
        Assert.True(o.GetProperty("Enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, o.GetProperty("ApprovedModelId").ValueKind);
        Assert.Equal(JsonValueKind.Null, o.GetProperty("CalibratedThreshold").ValueKind);
        Assert.Equal(JsonValueKind.Null, o.GetProperty("ThresholdEvaluationId").ValueKind);
        Assert.Equal(0, o.GetProperty("NoPortraitDocumentTypes").GetArrayLength());
    }

    [Fact]
    public async Task Without_a_model_nothing_has_a_score_and_a_person_decides()
    {
        Reset(embedder: false);
        var (id, client) = await SingleAtSelfieAsync();
        Assert.Equal(SessionStatus.MANUAL_REVIEW, (await SelfieAsync(client, id)).Status);
        var row = Assert.Single(await Comparisons(id));
        Assert.Equal(("UNAVAILABLE", "MODEL_UNAVAILABLE"), (row.Outcome, row.ReasonCode));
        Assert.Null(row.Score);
        Assert.Null(row.Threshold);
        Assert.Null(row.IdempotencyKey); // re-evaluated once a model exists
        var result = await FaceMatchResultAsync(client, id);
        Assert.Equal((CheckStatus.WARNING, "UNAVAILABLE"), (result.Status, result.OutcomeCode));
        Assert.Null(result.Score);
    }

    [Fact]
    public async Task A_model_nobody_approved_cannot_pass_however_high_it_scores()
    {
        Reset();
        Fake.FmSimilarity = 0.99;
        var (id, client) = await SingleAtSelfieAsync();
        Assert.Equal(SessionStatus.MANUAL_REVIEW, (await SelfieAsync(client, id)).Status);
        var row = Assert.Single(await Comparisons(id));
        Assert.Equal(("UNAVAILABLE", "MODEL_NOT_APPROVED"), (row.Outcome, row.ReasonCode));
        Assert.Null(row.Score);
    }
}

public class FaceMatchGatedTests(FaceMatchGatedFactory factory) : FaceMatchJourney(factory), IClassFixture<FaceMatchGatedFactory>
{
    // every document, one by one

    [Fact]
    public async Task Each_document_portrait_is_compared_on_its_own_with_the_same_selfie_and_the_address_page_is_not_a_comparison()
    {
        Reset();
        var admin = await UseAsync(ThreeDocuments);
        try
        {
            var (id, client) = await ThreeAtSelfieAsync();
            var done = await SelfieAsync(client, id);
            Assert.Equal(SessionStatus.COMPLETED, done.Status);

            var rows = await Comparisons(id);
            Assert.Equal(["AADHAAR_ID", "PAN_ID", "PASSPORT_ID"], rows.Select(r => r.DocumentKey));
            Assert.Equal(["AADHAAR", "PAN", "PASSPORT"], rows.Select(r => r.DocumentType));
            var evidence = await Db(db => db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == id).ToListAsync());
            var selfie = evidence.Single(e => e.EvidenceType == EvidenceType.SELFIE);
            Assert.All(rows, r =>
            {
                Assert.Equal(("PASSED", "AT_OR_ABOVE_THRESHOLD"), (r.Outcome, r.ReasonCode));
                Assert.Equal((0.9, 0.40, "EVAL-TEST-ONLY", "fake-embedder", "0"), (r.Score, r.Threshold, r.ThresholdVersion, r.ModelId, r.ModelVersion));
                Assert.Equal("face-match-outcome/2.0", r.ContractVersion);
                Assert.Equal((selfie.Id, selfie.Sha256), (r.SelfieEvidenceId, r.SelfieEvidenceSha256));
                var source = evidence.Single(e => e.Id == r.DocumentEvidenceId);
                Assert.Equal((r.DocumentKey, source.Sha256), (source.RequirementKey, r.DocumentEvidenceSha256));
                Assert.NotNull(r.PortraitId);
            });
            var address = evidence.Single(e => e.RequirementKey == "PASSPORT_ID" && e.SideKey == "ADDRESS_PAGE");
            Assert.DoesNotContain(rows, r => r.DocumentEvidenceId == address.Id);
            // Three comparisons, each of ONE page against the selfie.
            Assert.Equal(3, Fake.FaceMatchRequests.Count(r => r.Selfie && r.Pages == 1));
        }
        finally { await RestoreDefaultAsync(admin); }
    }

    [Theory]
    [InlineData(0.40, "PASSED", "COMPLETED")]
    [InlineData(0.399, "BELOW_THRESHOLD", "MANUAL_REVIEW")]
    [InlineData(-0.2, "BELOW_THRESHOLD", "MANUAL_REVIEW")]
    public async Task The_minimum_passes_and_anything_below_goes_to_a_person_never_to_rejection(double similarity, string outcome, string status)
    {
        Reset();
        Fake.FmSimilarity = similarity;
        var (id, client) = await SingleAtSelfieAsync();
        Assert.Equal(status, (await SelfieAsync(client, id)).Status.ToString());
        Assert.Equal(outcome, Assert.Single(await Comparisons(id)).Outcome);
    }

    [Fact]
    public async Task One_document_below_the_minimum_sends_the_case_to_review_and_is_identified()
    {
        Reset();
        Fake.FmSimilarityByType["PAN"] = 0.1;
        var admin = await UseAsync(ThreeDocuments);
        try
        {
            var (id, client) = await ThreeAtSelfieAsync();
            Assert.Equal(SessionStatus.MANUAL_REVIEW, (await SelfieAsync(client, id)).Status);
            var rows = await Comparisons(id);
            Assert.Equal(["PASSED", "BELOW_THRESHOLD", "PASSED"], rows.Select(r => r.Outcome));
            Assert.Equal("NO_MATCH", (await FaceMatchResultAsync(client, id)).OutcomeCode);
        }
        finally { await RestoreDefaultAsync(admin); }
    }

    [Fact]
    public async Task A_technical_failure_on_one_document_does_not_hide_the_others_and_never_passes()
    {
        Reset();
        var admin = await UseAsync(ThreeDocuments);
        try
        {
            var (id, client) = await ThreeAtSelfieAsync();
            Fake.FmModeByType["AADHAAR"] = "UNAVAILABLE";
            Assert.Equal(SessionStatus.MANUAL_REVIEW, (await SelfieAsync(client, id)).Status);
            var rows = await Comparisons(id);
            Assert.Equal(["UNAVAILABLE", "PASSED", "PASSED"], rows.Select(r => r.Outcome));
            Assert.Equal("SERVICE_UNAVAILABLE", rows[0].ReasonCode);
            Assert.Null(rows[0].Score);
            Assert.Null(rows[0].IdempotencyKey);
            Assert.Equal("PROCESSING_ERROR", (await FaceMatchResultAsync(client, id)).OutcomeCode);
        }
        finally { await RestoreDefaultAsync(admin); }
    }

    [Fact]
    public async Task An_optional_document_with_a_portrait_is_compared_and_a_skipped_one_is_not()
    {
        Reset();
        var admin = await UseAsync(R("PAN_ID", RequiredDocumentType.PAN, 1), R("DL_ID", RequiredDocumentType.DRIVING_LICENSE, 2, required: false),
            R("SPARE_ID", RequiredDocumentType.PASSPORT, 3, required: false));
        try
        {
            var (id, client) = await StartAsync();
            await CaptureSideAsync(client, id, "PAN_ID", "FRONT");
            await CaptureSideAsync(client, id, "DL_ID", "FRONT");
            (await client.PostAsync($"/api/kyc/sessions/{id}/requirements/SPARE_ID/skip", null)).EnsureSuccessStatusCode();
            await SelfieAsync(client, id);
            Assert.Equal(["DL_ID", "PAN_ID"], (await Comparisons(id)).Select(r => r.DocumentKey));
        }
        finally { await RestoreDefaultAsync(admin); }
    }

    [Fact]
    public async Task A_missing_portrait_goes_to_review_unless_that_document_type_has_an_approved_exception()
    {
        Reset();
        var admin = await UseAsync(R("PAN_ID", RequiredDocumentType.PAN, 1), R("VOTER", RequiredDocumentType.VOTER_ID, 2));
        try
        {
            Fake.FmModeByType["PAN"] = "PORTRAIT_NOT_FOUND";
            var (id, client) = await StartAsync();
            await CaptureSideAsync(client, id, "PAN_ID", "FRONT");
            await CaptureSideAsync(client, id, "VOTER", "FRONT");
            Assert.Equal(SessionStatus.MANUAL_REVIEW, (await SelfieAsync(client, id)).Status);
            var rows = await Comparisons(id);
            Assert.Equal(("NO_PORTRAIT", "PORTRAIT_NOT_FOUND"), (rows[0].Outcome, rows[0].ReasonCode));

            // The same absence on a type with the (test-only) approved exception does not block.
            Reset();
            Fake.AnalyzeFollowHint = true;
            Fake.FmModeByType["VOTER_ID"] = "PORTRAIT_NOT_FOUND";
            (id, client) = await StartAsync();
            await CaptureSideAsync(client, id, "PAN_ID", "FRONT");
            await CaptureSideAsync(client, id, "VOTER", "FRONT");
            Assert.Equal(SessionStatus.COMPLETED, (await SelfieAsync(client, id)).Status);
            Assert.Equal(["PASSED", "NOT_APPLICABLE"], (await Comparisons(id)).Select(r => r.Outcome));
        }
        finally { await RestoreDefaultAsync(admin); }
    }

    // the passport address page is never a portrait target

    [Fact]
    public async Task A_passport_without_a_portrait_on_its_bio_data_page_is_not_searched_on_the_address_page()
    {
        Reset();
        var admin = await UseAsync(R("PASSPORT_ID", RequiredDocumentType.PASSPORT, 1));
        try
        {
            var (id, client) = await StartAsync();
            Fake.FmModeByType["PASSPORT"] = "PORTRAIT_NOT_FOUND";
            await CaptureSideAsync(client, id, "PASSPORT_ID", "INFO_PAGE");
            await CaptureSideAsync(client, id, "PASSPORT_ID", "ADDRESS_PAGE");
            Assert.Equal(SessionStatus.MANUAL_REVIEW, (await SelfieAsync(client, id)).Status);
            var row = Assert.Single(await Comparisons(id));
            Assert.Equal(("NO_PORTRAIT", "PORTRAIT_NOT_FOUND"), (row.Outcome, row.ReasonCode));
            Assert.All(Fake.FaceMatchRequests, r => Assert.Equal(1, r.Pages));
            var events = await client.GetFromJsonAsync<List<SessionEventDto>>($"/api/kyc/sessions/{id}/events", ApiHelpers.Json);
            Assert.DoesNotContain(events!.Where(e => e.EventType == KycEventType.FACE_MATCH_EVIDENCE_READ),
                e => e.Data!.Value.GetProperty("evidenceType").GetString() == "DOCUMENT_BACK");
        }
        finally { await RestoreDefaultAsync(admin); }
    }

    [Theory]
    [InlineData("PASSPORT", 1)]
    [InlineData("UNKNOWN", 1)] // the service could not say what it is: it might be a passport
    [InlineData("PAN", 2)]
    public async Task A_single_document_session_sends_a_back_page_only_for_a_card_known_not_to_be_a_passport(string type, int pages)
    {
        Reset();
        var (id, client) = await SingleAtSelfieAsync();
        await Db(db => db.DocumentOcrResults.Where(r => r.KycSessionId == id).ExecuteUpdateAsync(u => u.SetProperty(r => r.DocumentType, type)));
        (await client.PostAsync($"/api/kyc/sessions/{id}/face-match/prepare", null)).EnsureSuccessStatusCode();
        // The pages already measured while the document was read are not sent again when the type has not changed.
        Assert.Equal(pages, Fake.FaceMatchRequests[^1].Pages);
    }

    // nothing that went wrong can pass

    [Theory]
    [InlineData("PORTRAIT_BLURRY", "INCONCLUSIVE", "PORTRAIT_QUALITY_LOW")]
    [InlineData("MULTIPLE_PORTRAITS", "INCONCLUSIVE", "MULTIPLE_PORTRAIT_FACES")]
    [InlineData("SELFIE_NO_FACE", "INCONCLUSIVE", "FACE_NOT_FOUND")]
    [InlineData("SELFIE_MULTIPLE", "INCONCLUSIVE", "MULTIPLE_SELFIE_FACES")]
    [InlineData("SELFIE_BLURRY", "INCONCLUSIVE", "SELFIE_QUALITY_LOW")]
    [InlineData("UNAVAILABLE", "UNAVAILABLE", "SERVICE_UNAVAILABLE")]
    [InlineData("HANG", "UNAVAILABLE", "SERVICE_UNAVAILABLE")]
    [InlineData("CRASH", "UNAVAILABLE", "SERVICE_UNAVAILABLE")]
    [InlineData("REJECT", "UNAVAILABLE", "IMAGE_UNREADABLE")]
    [InlineData("WRONG_HASH", "UNAVAILABLE", "INVALID_RESPONSE")]
    public async Task Every_failure_is_recorded_with_its_reason_and_goes_to_a_person(string mode, string outcome, string reason)
    {
        Reset();
        Fake.FmMode = mode;
        var (id, client) = await SingleAtSelfieAsync();
        Assert.Equal(SessionStatus.MANUAL_REVIEW, (await SelfieAsync(client, id)).Status);
        var row = Assert.Single(await Comparisons(id));
        Assert.Equal((outcome, reason), (row.Outcome, row.ReasonCode));
        Assert.Null(row.Score);
        Assert.Null(row.IdempotencyKey);
    }

    [Theory]
    [InlineData(7.0)]
    [InlineData(double.NaN)]
    public async Task A_number_that_is_not_a_similarity_is_not_a_score(double similarity)
    {
        Reset();
        Fake.FmSimilarity = similarity;
        var (id, client) = await SingleAtSelfieAsync();
        Assert.Equal(SessionStatus.MANUAL_REVIEW, (await SelfieAsync(client, id)).Status);
        var row = Assert.Single(await Comparisons(id));
        Assert.Equal(("UNAVAILABLE", "SCORE_UNAVAILABLE"), (row.Outcome, row.ReasonCode));
    }

    [Fact]
    public async Task A_temporary_failure_is_retried_once()
    {
        Reset();
        var (id, client) = await SingleAtSelfieAsync();
        Fake.FmFailuresBeforeSuccess = 1;
        Assert.Equal(SessionStatus.COMPLETED, (await SelfieAsync(client, id)).Status);
        Assert.Equal(2, Fake.FaceComparisonCalls);
    }

    // preparation, repeats and restarts

    [Fact]
    public async Task Portraits_prepared_during_the_selfie_step_are_reused_and_preparation_decides_nothing()
    {
        Reset();
        var admin = await UseAsync(ThreeDocuments);
        try
        {
            var (id, client) = await ThreeAtSelfieAsync();
            var url = $"/api/kyc/sessions/{id}/face-match/prepare";
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync(url, null)).StatusCode);
            (await client.PostAsync(url, null)).EnsureSuccessStatusCode(); // repeated request: nothing is measured twice
            Assert.Equal(3, Fake.FaceMatchCalls);
            Assert.Equal(0, Fake.FaceComparisonCalls);
            Assert.Empty(await Comparisons(id));
            Assert.Equal(3, await Db(db => db.DocumentPortraits.CountAsync(p => p.KycSessionId == id)));

            // A new request scope (as after a restart) finds the saved portraits and only compares.
            await SelfieAsync(client, id);
            Assert.Equal(6, Fake.FaceMatchCalls);
            Assert.Equal(3, Fake.FaceComparisonCalls);
            Assert.Equal(3, await Db(db => db.DocumentPortraits.CountAsync(p => p.KycSessionId == id)));
        }
        finally { await RestoreDefaultAsync(admin); }
    }

    [Fact]
    public async Task A_failed_preparation_loses_nothing_and_comparison_measures_again()
    {
        Reset();
        Fake.FmMode = "UNAVAILABLE";
        var (id, client) = await SingleAtSelfieAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/kyc/sessions/{id}/face-match/prepare", null)).StatusCode);
        // The failure is on record as a failure, and nothing is recorded as found or not found.
        Assert.Equal("FAILED", await Db(db => db.DocumentPortraits.Where(p => p.KycSessionId == id).Select(p => p.Status).SingleAsync()));
        Fake.FmMode = "OK";
        Assert.Equal(SessionStatus.COMPLETED, (await SelfieAsync(client, id)).Status);
    }

    [Fact]
    public async Task Preparation_needs_the_session_token_and_the_selfie_step()
    {
        Reset();
        var (id, client) = await StartAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/kyc/sessions/{id}/face-match/prepare", null)).StatusCode);
        var stranger = Factory.CreateClient();
        Assert.False((await stranger.PostAsync($"/api/kyc/sessions/{id}/face-match/prepare", null)).IsSuccessStatusCode);
        Assert.Equal(0, Fake.FaceMatchCalls);
    }

    private async Task<FaceMatchRun> RerunAsync(Guid id, Func<KycDbContext, Task>? mutate = null)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        if (mutate is not null) await mutate(db);
        db.ChangeTracker.Clear();
        var repo = scope.ServiceProvider.GetRequiredService<IKycSessionRepository>();
        var session = (await repo.GetAsync(id))!;
        var runtime = KycSessionService.LoadRuntime(session, TimeProvider.System);
        var ctx = new StationExecutionContext(session, runtime, (_, _) => Task.FromResult<byte[]?>(null), "SUCCESS", TimeProvider.System,
            (t, ct) => repo.GetCurrentEvidenceAsync(id, t, ct));
        var run = await scope.ServiceProvider.GetRequiredService<FaceMatchService>().RunAsync(ctx, "rerun", default);
        await db.SaveChangesAsync();
        return run;
    }

    private async Task<Guid> PassedSessionAsync()
    {
        Reset();
        var (id, client) = await SingleAtSelfieAsync();
        await SelfieAsync(client, id);
        return id;
    }

    [Fact]
    public async Task The_same_images_under_the_same_rules_are_not_compared_twice()
    {
        var id = await PassedSessionAsync();
        var first = Assert.Single(await Comparisons(id));
        var calls = Fake.FaceMatchCalls;
        var run = await RerunAsync(id);
        Assert.Equal(FaceMatchOutcome.MATCH, run.Outcome);
        Assert.Equal(calls, Fake.FaceMatchCalls);
        Assert.Equal(first.Id, Assert.Single(await Comparisons(id)).Id);
        Assert.Equal(1, await Db(db => db.FaceComparisons.CountAsync(c => c.KycSessionId == id)));
    }

    [Theory]
    [InlineData("SELFIE_DELETED")]
    [InlineData("DOCUMENT_TAMPERED")]
    [InlineData("OTHER_SESSION")]
    public async Task Evidence_that_is_gone_altered_or_not_this_sessions_is_never_sent_or_passed(string kind)
    {
        var other = await PassedSessionAsync();
        var id = await PassedSessionAsync();
        var calls = Fake.FaceMatchCalls;
        var run = await RerunAsync(id, async db =>
        {
            await db.FaceComparisons.Where(c => c.KycSessionId == id).ExecuteDeleteAsync();
            await db.DocumentPortraits.Where(p => p.KycSessionId == id).ExecuteDeleteAsync();
            var mine = db.CapturedEvidence.Where(e => e.KycSessionId == id);
            if (kind == "SELFIE_DELETED") await mine.Where(e => e.EvidenceType == EvidenceType.SELFIE).ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, DateTimeOffset.UtcNow));
            if (kind == "DOCUMENT_TAMPERED") await mine.Where(e => e.EvidenceType != EvidenceType.SELFIE).ExecuteUpdateAsync(u => u.SetProperty(e => e.Sha256, new string('A', 64)));
            if (kind == "OTHER_SESSION")
            {
                // This session's records pointed at the other session's stored files.
                var theirs = await db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == other && e.EvidenceType != EvidenceType.SELFIE).ToListAsync();
                foreach (var e in theirs)
                    await db.CapturedEvidence.Where(x => x.KycSessionId == id && x.EvidenceType == e.EvidenceType)
                        .ExecuteUpdateAsync(u => u.SetProperty(x => x.StorageKey, e.StorageKey));
            }
        });
        Assert.NotEqual(FaceMatchOutcome.MATCH, run.Outcome);
        Assert.NotEmpty(run.Comparisons);
        Assert.All(run.Comparisons, c => Assert.Equal(("UNAVAILABLE", "EVIDENCE_UNAVAILABLE"), (c.Outcome, c.ReasonCode)));
        Assert.Equal(calls, Fake.FaceMatchCalls);
    }

    [Fact]
    public async Task A_changed_threshold_version_is_a_new_comparison_and_the_old_one_is_kept_as_history()
    {
        var id = await PassedSessionAsync();
        var options = Factory.Services.GetRequiredService<IOptions<FaceMatchOptions>>().Value;
        var before = options.ThresholdEvaluationId;
        try
        {
            options.ThresholdEvaluationId = "EVAL-TEST-ONLY-2";
            await RerunAsync(id);
            var all = await Db(db => db.FaceComparisons.AsNoTracking().Where(c => c.KycSessionId == id).OrderBy(c => c.CreatedAt).ToListAsync());
            Assert.Equal(["EVAL-TEST-ONLY", "EVAL-TEST-ONLY-2"], all.Select(c => c.ThresholdVersion));
            Assert.Equal([false, true], all.Select(c => c.IsCurrent));
        }
        finally { options.ThresholdEvaluationId = before; }
    }

    // privacy, audit and review

    [Fact]
    public async Task Evidence_reads_are_audited_and_no_score_reaches_the_applicant_or_the_logs()
    {
        Reset();
        Fake.FmSimilarity = 0.123456;
        var (id, client) = await SingleAtSelfieAsync();
        await SelfieAsync(client, id);
        var events = await client.GetFromJsonAsync<List<SessionEventDto>>($"/api/kyc/sessions/{id}/events", ApiHelpers.Json);
        var reads = events!.Where(e => e.EventType == KycEventType.FACE_MATCH_EVIDENCE_READ).ToList();
        Assert.Equal(["DOCUMENT_BACK", "DOCUMENT_FRONT", "SELFIE"],
            reads.Select(r => r.Data!.Value.GetProperty("evidenceType").GetString()!).Distinct().Order());
        Assert.All(reads, r => Assert.Equal("READ", r.Data!.Value.GetProperty("result").GetString()));
        var outputs = await client.GetStringAsync($"/api/kyc/sessions/{id}/result")
            + await client.GetStringAsync($"/api/kyc/sessions/{id}/events") + Factory.Logs.All;
        Assert.DoesNotContain("0.123456", outputs);
        // No column can hold an image, crop, landmark or embedding.
        var columns = typeof(FaceComparison).GetProperties().Concat(typeof(DocumentPortrait).GetProperties()).Select(p => p.Name.ToLowerInvariant());
        Assert.DoesNotContain(columns, n => n.Contains("embedding") || n.Contains("crop") || n.Contains("landmark") || n.Contains("image") || n.Contains("bytes"));
    }

    [Fact]
    public async Task The_reviewer_sees_each_documents_status_without_scores_and_must_comment_to_decide()
    {
        Reset();
        Fake.FmSimilarityByType["PAN"] = 0.123456;
        var admin = await UseAsync(ThreeDocuments);
        try
        {
            var (id, client) = await ThreeAtSelfieAsync();
            await SelfieAsync(client, id);
            var body = await admin.GetStringAsync($"/api/admin/sessions/{id}");
            var detail = JsonSerializer.Deserialize<AdminSessionDetailDto>(body, ApiHelpers.Json)!;
            Assert.Equal(["PASSED", "BELOW_THRESHOLD", "PASSED"], detail.Biometrics!.FaceComparisons.Select(c => c.Outcome));
            Assert.All(detail.Biometrics.FaceComparisons, c => Assert.Equal("FOUND", c.PortraitStatus));
            Assert.Null(detail.Biometrics.Pad); // no liveness attempt in this journey
            Assert.DoesNotContain("0.123456", body);

            var silent = await admin.PostAsJsonAsync($"/api/reviews/{id}/actions", new { action = "APPROVE", comment = " " });
            Assert.Equal(HttpStatusCode.BadRequest, silent.StatusCode);
            (await admin.ReviewAsync(id, ReviewAction.APPROVE, evidence: await factory.CurrentEvidenceAsync(id))).EnsureSuccessStatusCode();
            var audit = await Db(db => db.AdminAuditLogs.AsNoTracking().SingleAsync(a => a.Action == "BIOMETRIC_REVIEW_OUTCOME" && a.EntityId == id.ToString()));
            Assert.Contains("APPROVE", audit.NewValue);
            Assert.Contains("BELOW_THRESHOLD", audit.NewValue);
            Assert.Contains("EVAL-TEST-ONLY", audit.NewValue);
            Assert.DoesNotContain("0.123456", audit.NewValue);
            // The machine result is not rewritten by the decision.
            Assert.Equal(["PASSED", "BELOW_THRESHOLD", "PASSED"], (await Comparisons(id)).Select(r => r.Outcome));
        }
        finally { await RestoreDefaultAsync(admin); }
    }
}

public class FaceMatchWithLivenessTests(FaceMatchWithLivenessFactory factory) : FaceMatchJourney(factory), IClassFixture<FaceMatchWithLivenessFactory>
{
    [Theory]
    [InlineData(false, 0.0, null)] // no PAD model
    [InlineData(true, 0.5, 0.5)]   // below the PAD minimum
    [InlineData(true, 0.05, 0.05)] // far below it: internally an attack classification, which staff are not shown
    public async Task A_face_match_never_overrides_liveness_or_pad_and_the_pad_audit_fields_are_kept(bool pad, double score, double? recorded)
    {
        Reset();
        var (id, client) = await SingleAtSelfieAsync();
        factory.Processing.PadAvailable = pad;
        factory.Processing.PadScore = score;
        var challenge = await (await client.PostAsync($"/api/kyc/sessions/{id}/liveness/challenge", null)).ReadAsync<LivenessChallengeDto>();
        var form = new MultipartFormDataContent();
        for (var i = 0; i < 6; i++)
        {
            var frame = new ByteArrayContent(ApiHelpers.Jpeg(3000 + i));
            frame.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            form.Add(frame, "frames", $"f{i}.jpg");
        }
        var submitted = await client.PostAsync($"/api/kyc/sessions/{id}/liveness/challenge/{challenge.ChallengeId}/frames", form);
        Assert.True(submitted.IsSuccessStatusCode, await submitted.Content.ReadAsStringAsync());

        Assert.Equal("PASSED", Assert.Single(await Comparisons(id)).Outcome);
        var state = await client.GetFromJsonAsync<SessionStateDto>($"/api/kyc/sessions/{id}", ApiHelpers.Json);
        Assert.Equal(SessionStatus.MANUAL_REVIEW, state!.Status);
        var attempt = await Db(db => db.LivenessAttempts.AsNoTracking().SingleAsync(a => a.KycSessionId == id));
        Assert.Equal((recorded, 0.8, "pad-minimum-unvalidated-1"), (attempt.PadScore, attempt.PadMinimum!.Value, attempt.PadThresholdVersion));
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var body = await admin.GetStringAsync($"/api/admin/sessions/{id}");
        var detail = JsonSerializer.Deserialize<AdminSessionDetailDto>(body, ApiHelpers.Json)!;
        Assert.Equal((recorded, 0.8), (detail.Biometrics!.Pad!.AchievedScore, detail.Biometrics.Pad.MinimumScore));
        Assert.DoesNotContain("SPOOF", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SPOOF", await admin.GetStringAsync("/api/reviews/queue?status=PENDING"), StringComparison.OrdinalIgnoreCase);
    }
}
