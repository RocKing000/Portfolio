using System.Net.Http.Json;
using Kyc.API.Contracts.V1;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services;
using Kyc.API.Services.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>
/// Owner decision D21: one of Aadhaar, PAN or passport; the photograph on it is located when the document is read; the face
/// comparison is a separate question that stays unavailable with no approved matcher. The processing service is a fake, so
/// these prove the workflow, the records and the boundary, never extraction or matching accuracy.
/// </summary>
public class PortraitBoundaryTests(FaceMatchShippedFactory factory) : FaceMatchJourney(factory), IClassFixture<FaceMatchShippedFactory>
{
    private static readonly Dictionary<string, string[]> Sides = new()
    {
        ["AADHAAR_ID"] = ["FRONT", "BACK"], ["PAN_ID"] = ["FRONT"], ["PASSPORT_ID"] = ["INFO_PAGE", "ADDRESS_PAGE"],
    };

    /// <summary>Makes the seeded one-document workflow the default for one test and restores it afterwards.</summary>
    private async Task<HttpClient> UseOneDocumentAsync()
    {
        Fake.AnalyzeFollowHint = true;
        var admin = await Factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var definitions = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>();
        var choice = definitions.Single(d => d.Code == DefaultWorkflow.OneDocumentCode);
        if (!choice.IsDefault) (await admin.PostAsync($"/api/workflows/definitions/{choice.Id}/default", null)).EnsureSuccessStatusCode();
        return admin;
    }

    private async Task<(Guid Id, HttpClient Client)> DocumentReadAsync(string requirement)
    {
        var (id, client) = await StartAsync();
        foreach (var side in Sides[requirement]) await CaptureSideAsync(client, id, requirement, side);
        return (id, client);
    }

    private Task<List<DocumentPortrait>> Portraits(Guid id) =>
        Db(db => db.DocumentPortraits.AsNoTracking().Where(p => p.KycSessionId == id).ToListAsync());

    private static async Task<List<AssessmentResult>> Assessments(HttpClient staff, Guid id) =>
        (await (await staff.GetAsync($"/api/reviews/{id}/assessments")).ReadAsync<CaseAssessmentsDto>()).Items.Select(i => i.Assessment).ToList();

    private static AssessmentResult Of(List<AssessmentResult> items, AssessmentType type) => Assert.Single(items, a => a.AssessmentType == type);

    [Fact]
    public async Task The_one_document_workflow_is_seeded_published_and_is_the_default_when_so_configured()
    {
        var admin = await Factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var definitions = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>();
        // The test host seeds with Seed:DefaultWorkflow = ONE_IDENTITY_DOCUMENT; the old workflow stays published for stored cases.
        Assert.True(definitions.Single(d => d.Code == DefaultWorkflow.OneDocumentCode).IsDefault);
        Assert.False(definitions.Single(d => d.Code == DefaultWorkflow.Code).IsDefault);
        var requirements = DefaultWorkflow.OneDocumentRequirements;
        Assert.Equal(["AADHAAR", "PAN", "PASSPORT"], requirements.Select(r => r.DocumentType.ToString()));
        Assert.All(requirements, r => Assert.Equal((true, DefaultWorkflow.OneDocumentGroup), (r.IsRequired, r.AlternativeGroup)));
    }

    [Theory]
    [InlineData("AADHAAR_ID", "AADHAAR", DocumentKind.AADHAAR, PageKey.FRONT)]
    [InlineData("PAN_ID", "PAN", DocumentKind.PAN, PageKey.FRONT)]
    [InlineData("PASSPORT_ID", "PASSPORT", DocumentKind.PASSPORT, PageKey.INFO_PAGE)]
    public async Task One_document_is_enough_and_its_photograph_is_located_before_the_selfie_and_compared_only_as_far_as_possible(
        string requirement, string type, DocumentKind kind, PageKey page)
    {
        Reset(embedder: false);
        var admin = await UseOneDocumentAsync();
        try
        {
            var (id, client) = await DocumentReadAsync(requirement);

            var portrait = Assert.Single(await Portraits(id)); // located at the reading step, with no selfie yet
            Assert.Equal((requirement, type, "FOUND", "PORTRAIT_FOUND"), (portrait.DocumentKey, portrait.DocumentType, portrait.Status, portrait.ReasonCode));
            Assert.Equal("portrait-profiles/1+test", portrait.ConfigurationVersion);
            Assert.Equal("0.1,0.3,0.2,0.4", portrait.Region);
            Assert.NotNull(portrait.PortraitEvidenceId);
            Assert.Contains(portrait.PortraitEvidenceId!.Value, portrait.Pages());
            Assert.False(string.IsNullOrEmpty(portrait.CorrelationId));
            Assert.All(Fake.FaceMatchRequests, r => Assert.False(r.Selfie));

            var done = await SelfieAsync(client, id);
            Assert.Equal(SessionStatus.MANUAL_REVIEW, done.Status);

            var items = await Assessments(admin, id);
            var extraction = Of(items, AssessmentType.PORTRAIT_EXTRACTION);
            Assert.Equal((CheckOutcome.INCONCLUSIVE, "PORTRAIT_FOUND_METHOD_NOT_APPROVED", kind), (extraction.Outcome, extraction.ReasonCode, extraction.DocumentKind!.Value));
            var match = Of(items, AssessmentType.FACE_MATCH);
            Assert.Equal((CheckOutcome.UNAVAILABLE, "MODEL_UNAVAILABLE"), (match.Outcome, match.ReasonCode));
            Assert.Null(match.ProviderRef);

            var evidence = await Factory.CurrentEvidenceAsync(id);
            var inputs = match.PortraitInputs!;
            Assert.Equal(portrait.Id.ToString(), inputs.PortraitRef);
            Assert.Equal(portrait.PortraitEvidenceId.ToString(), inputs.SourceEvidenceRef);
            Assert.Equal(page, inputs.SourcePageKey);
            Assert.Equal(portrait.ConfigurationVersion, inputs.ExtractionConfigurationVersion);
            Assert.Contains(Guid.Parse(inputs.SelfieEvidenceRef!), evidence);
            Assert.NotEqual(inputs.SelfieEvidenceRef, inputs.SourceEvidenceRef);
            Assert.False(string.IsNullOrEmpty(match.CorrelationId));
            Assert.DoesNotContain(items, a => a.AssessmentType is AssessmentType.FACE_MATCH or AssessmentType.PORTRAIT_EXTRACTION
                && a.Outcome is CheckOutcome.PASSED or CheckOutcome.SIMULATED);
            Assert.DoesNotContain(items, a => a.RequirementKey is not null && a.RequirementKey != requirement);

            // Reviewer view keeps the photograph and the comparison apart.
            var review = await (await admin.GetAsync($"/api/reviews/{id}/decision")).ReadAsync<ReviewContextDto>();
            Assert.Contains("ASSESSMENT_FACE_MATCH_UNAVAILABLE", review.Blockers.Select(b => b.Code));

            // Nothing that leaves the portrait table names where the face is, let alone what it looks like.
            var logged = await Db(async db => string.Join('\n',
                (await db.KycSessionEvents.Where(e => e.KycSessionId == id).Select(e => e.DataJson ?? "").ToListAsync())
                .Concat(await db.AssessmentRecords.Where(r => r.KycSessionId == id).Select(r => r.InputsJson ?? "").ToListAsync())));
            Assert.DoesNotContain("0.1,0.3", logged);
            Assert.DoesNotContain(portrait.PortraitEvidenceSha256!, logged, StringComparison.OrdinalIgnoreCase);
        }
        finally { await RestoreDefaultAsync(admin); }
    }

    [Theory]
    [InlineData("PORTRAIT_NOT_FOUND", "NOT_FOUND", CheckOutcome.INCONCLUSIVE, "PORTRAIT_NOT_FOUND", "NO_PORTRAIT")]
    [InlineData("MULTIPLE_PORTRAITS", "MULTIPLE_FACES", CheckOutcome.INCONCLUSIVE, "MULTIPLE_PORTRAIT_FACES", "INCONCLUSIVE")]
    [InlineData("PORTRAIT_BLURRY", "POOR_QUALITY", CheckOutcome.INCONCLUSIVE, "PORTRAIT_QUALITY_LOW", "INCONCLUSIVE")]
    [InlineData("OUTSIDE_REGION", "UNSUPPORTED_LAYOUT", CheckOutcome.UNSUPPORTED, "PORTRAIT_LAYOUT_UNSUPPORTED", "INCONCLUSIVE")]
    [InlineData("REJECT", "UNREADABLE", CheckOutcome.INCONCLUSIVE, "IMAGE_UNREADABLE", null)]
    [InlineData("UNAVAILABLE", "FAILED", CheckOutcome.UNAVAILABLE, "SERVICE_UNAVAILABLE", null)]
    public async Task Every_way_of_not_getting_a_usable_photograph_is_named_and_none_is_replaced_or_passed(
        string mode, string status, CheckOutcome outcome, string reason, string? comparison)
    {
        Reset(embedder: false);
        var admin = await UseOneDocumentAsync();
        try
        {
            Fake.FmMode = mode;
            var (id, client) = await DocumentReadAsync("PAN_ID");
            var portrait = Assert.Single(await Portraits(id));
            Assert.Equal(status, portrait.Status);
            if (status != "POOR_QUALITY") Assert.Null(portrait.PortraitEvidenceId);
            Assert.Single(portrait.Pages());

            Assert.Equal(SessionStatus.MANUAL_REVIEW, (await SelfieAsync(client, id)).Status);
            var items = await Assessments(admin, id);
            var extraction = Of(items, AssessmentType.PORTRAIT_EXTRACTION);
            Assert.Equal((outcome, reason), (extraction.Outcome, extraction.ReasonCode));
            Assert.False(string.IsNullOrWhiteSpace(extraction.Explanation));
            var row = Assert.Single(await Comparisons(id));
            if (comparison is not null) Assert.Equal(comparison, row.Outcome);
            Assert.NotEqual("PASSED", row.Outcome);
            Assert.NotEqual(CheckOutcome.PASSED, Of(items, AssessmentType.FACE_MATCH).Outcome);
        }
        finally { await RestoreDefaultAsync(admin); }
    }

    [Fact]
    public async Task A_failed_extraction_is_tried_again_and_the_retry_replaces_the_failure()
    {
        Reset(embedder: false);
        var admin = await UseOneDocumentAsync();
        try
        {
            Fake.FmMode = "UNAVAILABLE";
            var (id, client) = await DocumentReadAsync("PAN_ID");
            var failed = Assert.Single(await Portraits(id));
            Fake.FmMode = "OK";
            await SelfieAsync(client, id);
            var retried = Assert.Single(await Portraits(id));
            Assert.Equal((failed.Id, "FOUND"), (retried.Id, retried.Status));
        }
        finally { await RestoreDefaultAsync(admin); }
    }

    [Fact]
    public async Task A_high_similarity_from_a_model_nobody_approved_approves_nothing()
    {
        Reset();
        Fake.FmSimilarity = 0.99;
        var admin = await UseOneDocumentAsync();
        try
        {
            var (id, client) = await DocumentReadAsync("PAN_ID");
            Assert.Equal(SessionStatus.MANUAL_REVIEW, (await SelfieAsync(client, id)).Status);
            var match = Of(await Assessments(admin, id), AssessmentType.FACE_MATCH);
            Assert.Equal((CheckOutcome.UNAVAILABLE, "MODEL_NOT_APPROVED"), (match.Outcome, match.ReasonCode));
            var approve = await admin.ReviewAsync(id, ReviewAction.APPROVE, evidence: await Factory.CurrentEvidenceAsync(id));
            Assert.False(approve.IsSuccessStatusCode);
        }
        finally { await RestoreDefaultAsync(admin); }
    }

    [Fact]
    public async Task A_final_decision_removes_the_location_and_hashes_of_the_photograph()
    {
        Reset(embedder: false);
        var admin = await UseOneDocumentAsync();
        try
        {
            var (id, client) = await DocumentReadAsync("PASSPORT_ID");
            await SelfieAsync(client, id);
            var records = await Db(db => db.AssessmentRecords.CountAsync(r => r.KycSessionId == id));
            (await admin.RejectAsync(id)).EnsureSuccessStatusCode();
            using (var scope = Factory.Services.CreateScope())
                await scope.ServiceProvider.GetRequiredService<CasePurgeService>().RunDueAsync(default);

            var portrait = Assert.Single(await Portraits(id));
            Assert.Null(portrait.Region);
            Assert.Null(portrait.PortraitEvidenceSha256);
            Assert.Equal("", portrait.SourceKey);
            Assert.True(await Db(db => db.AssessmentRecords.CountAsync(r => r.KycSessionId == id)) >= records);
        }
        finally { await RestoreDefaultAsync(admin); }
    }
}
