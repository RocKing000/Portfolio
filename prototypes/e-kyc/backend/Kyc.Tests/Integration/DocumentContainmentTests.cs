using System.Net.Http.Json;
using System.Text.Json;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services;
using Kyc.API.Services.Workflow;
using Kyc.API.Validators;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>
/// P0 containment: a document is never counted as proven without a page-by-page pass from an approved route, and none exists.
/// All data is synthetic; nothing here says anything about authenticity.
/// </summary>
public sealed class DocumentContainmentTests(KycApiFactory factory) : IClassFixture<KycApiFactory>
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static RequirementSnapshot Requirement(string key, RequiredDocumentType type, params string[] sides) => new(
        key, key, type, true, 1, null, null, null, null, true, 2, type.ToString(), [], "STANDARD",
        sides.Select((s, i) => new RequirementSideSnapshot(s, s, null, i + 1, true)).ToList());

    /// <summary>Captures the given sides of a requirement and records a clean, real PROCEED reading over them.</summary>
    private static DocumentOcrResult Supply(KycDbContext db, Guid session, RequirementSnapshot requirement, params string[] sides)
    {
        var evidence = sides.Select(_ => Guid.NewGuid()).ToList();
        for (var i = 0; i < sides.Length; i++)
            db.SessionRequirementProgress.Add(new SessionRequirementProgress
            {
                Id = Guid.NewGuid(), KycSessionId = session, RequirementKey = requirement.Key, SideKey = sides[i],
                ExpectedDocumentType = requirement.DocumentType.ToString(), CurrentEvidenceId = evidence[i], Status = RequirementSideStatus.CAPTURED,
            });
        var reading = new DocumentOcrResult
        {
            Id = Guid.NewGuid(), KycSessionId = session, RequirementKey = requirement.Key, FrontEvidenceId = evidence[0],
            BackEvidenceId = evidence.Count > 1 ? evidence[1] : null, DocumentType = requirement.DocumentType.ToString(),
            RecommendedAction = "PROCEED", Engine = "synthetic", EngineVersion = "1", SchemaVersion = "s", CatalogueVersion = "c",
            MaskingPolicyVersion = "m", CreatedAt = DateTimeOffset.UtcNow,
        };
        db.DocumentOcrResults.Add(reading);
        return reading;
    }

    private async Task<IReadOnlyList<string>> BlockersAsync(IReadOnlyList<RequirementSnapshot> requirements, Action<KycDbContext, Guid> supply)
    {
        var (state, _) = await factory.NewSessionAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var session = db.KycSessions.Single(s => s.Id == state.Id);
        var snapshot = JsonSerializer.Deserialize<WorkflowSnapshot>(session.ConfigurationSnapshotJson, Web)!;
        session.ConfigurationSnapshotJson = JsonSerializer.Serialize(snapshot with { Requirements = requirements }, Web);
        supply(db, state.Id); // tracked only; nothing is saved
        return await scope.ServiceProvider.GetRequiredService<AutomatedApprovalGate>().BlockersAsync(state.Id, default);
    }

    private static readonly RequirementSnapshot Pan = Requirement("PAN_ID", RequiredDocumentType.PAN, "FRONT");
    private static readonly RequirementSnapshot Aadhaar = Requirement("AADHAAR_ID", RequiredDocumentType.AADHAAR, "FRONT", "BACK");

    [Fact]
    public async Task Every_document_read_and_present_is_still_blocked_because_no_route_assesses_it()
    {
        var blockers = await BlockersAsync([Pan, Aadhaar], (db, id) =>
        {
            Supply(db, id, Pan, "FRONT");
            Supply(db, id, Aadhaar, "FRONT", "BACK");
        });
        Assert.Contains(DocumentAssurance.NoApprovedRoute, blockers);
        Assert.Contains(DocumentAssurance.AssessmentMissing, blockers);
        Assert.DoesNotContain(AutomatedApprovalGate.PageMissing, blockers);
        Assert.DoesNotContain(DocumentAssurance.NoMandatoryDocuments, blockers);
    }

    [Fact]
    public async Task One_reading_does_not_satisfy_a_second_mandatory_document()
    {
        var blockers = await BlockersAsync([Pan, Aadhaar], (db, id) => Supply(db, id, Pan, "FRONT"));
        Assert.Contains(AutomatedApprovalGate.NoDocumentReading, blockers);
        Assert.Contains(AutomatedApprovalGate.PageMissing, blockers);
    }

    [Theory]
    [InlineData(RequiredDocumentType.AADHAAR, "FRONT")]
    [InlineData(RequiredDocumentType.PASSPORT, "INFO_PAGE")]
    public async Task An_older_snapshot_listing_one_page_still_needs_the_second(RequiredDocumentType type, string side)
    {
        var requirement = Requirement("DOC", type, side);
        var blockers = await BlockersAsync([requirement], (db, id) => Supply(db, id, requirement, side));
        Assert.Contains(AutomatedApprovalGate.PageMissing, blockers);
    }

    [Fact]
    public async Task A_reading_the_processing_service_held_for_review_is_not_a_document_reading()
    {
        // As for PAN-like text, or an address page that could not be identified or linked.
        var blockers = await BlockersAsync([Pan], (db, id) => Supply(db, id, Pan, "FRONT").RecommendedAction = "MANUAL_REVIEW");
        Assert.Contains(AutomatedApprovalGate.NoDocumentReading, blockers);
    }

    [Theory]
    [InlineData("CHECK_DIGITS_VALID", SessionStatus.COMPLETED)]
    [InlineData("CHECK_DIGITS_FAILED", SessionStatus.MANUAL_REVIEW)]
    [InlineData("NOT_READ", SessionStatus.MANUAL_REVIEW)]
    public async Task A_passport_without_validated_check_digits_goes_to_a_person_whatever_was_recommended(string mrz, SessionStatus expected)
    {
        ApiHelpers.Use("PASSPORT_ID");
        (factory.Processing.AnalyzeDocumentType, factory.Processing.AnalyzeMrzStatus) = ("PASSPORT", mrz);
        factory.AssumeModelsApproved = true; // the stand-in gate: only the document rule itself can hold the case
        try
        {
            var (state, client) = await factory.NewSessionAsync();
            (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
            (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
            (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).EnsureSuccessStatusCode();
            var done = await (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();
            Assert.Equal(expected, done.Status);
        }
        finally
        {
            (factory.Processing.AnalyzeDocumentType, factory.Processing.AnalyzeMrzStatus) = ("PAN", "CHECK_DIGITS_VALID");
            factory.AssumeModelsApproved = false;
        }
    }

    [Fact]
    public void An_empty_route_list_blocks_and_never_means_nothing_to_check()
    {
        Assert.Equal([DocumentAssurance.NoApprovedRoute, DocumentAssurance.NoMandatoryDocuments],
            DocumentAssurance.Blockers([], [], ApprovedDocumentRoutes.None));
        var page = new RequiredPage("PAN_ID", "PAN", "FRONT");
        // A claimed PASS from a route nobody approved counts for nothing.
        Assert.Equal([DocumentAssurance.NoApprovedRoute, DocumentAssurance.RouteNotApproved],
            DocumentAssurance.Blockers([page], [new("PAN_ID", "FRONT", "unreviewed", AssessmentStatus.PASS)], ApprovedDocumentRoutes.None));
    }

    [Theory]
    [InlineData(AssessmentStatus.FAIL)]
    [InlineData(AssessmentStatus.INCONCLUSIVE)]
    [InlineData(AssessmentStatus.UNAVAILABLE)]
    [InlineData(AssessmentStatus.UNSUPPORTED)]
    [InlineData(AssessmentStatus.SIMULATED)]
    [InlineData(AssessmentStatus.SKIPPED)]
    public void Anything_but_an_explicit_pass_is_its_own_blocker(AssessmentStatus status)
    {
        var page = new RequiredPage("PAN_ID", "PAN", "FRONT");
        var blockers = DocumentAssurance.Blockers([page], [new("PAN_ID", "FRONT", "unreviewed", status)], ApprovedDocumentRoutes.None);
        Assert.Contains(DocumentAssurance.AssessmentPrefix + status, blockers);
    }

    [Fact]
    public void An_assessment_of_one_page_does_not_cover_another()
    {
        var blockers = DocumentAssurance.Blockers(
            [new("AADHAAR_ID", "AADHAAR", "FRONT"), new("AADHAAR_ID", "AADHAAR", "BACK")],
            [new("AADHAAR_ID", "FRONT", "unreviewed", AssessmentStatus.PASS)], ApprovedDocumentRoutes.None);
        Assert.Contains(DocumentAssurance.AssessmentMissing, blockers);
    }

    [Theory]
    [InlineData("PASSPORT", true, "CHECK_DIGITS_VALID", false, "")]
    [InlineData("PASSPORT", true, "CHECK_DIGITS_FAILED", false, "MRZ_NOT_VALIDATED")]
    [InlineData("PASSPORT", true, "NOT_READ", false, "MRZ_NOT_VALIDATED")]
    [InlineData("PASSPORT", true, null, false, "MRZ_NOT_VALIDATED")]
    [InlineData("PASSPORT", false, "CHECK_DIGITS_VALID", false, "ADDRESS_PAGE_NOT_CAPTURED")]
    [InlineData("AADHAAR", false, null, false, "AADHAAR_BACK_NOT_CAPTURED")]
    [InlineData("PAN", false, null, true, "SIMULATED_READING")]
    public void A_reading_that_cannot_stand_alone_is_held_for_a_person(string type, bool back, string? mrz, bool mock, string expected)
    {
        var reading = new DocumentOcrResult
        {
            DocumentType = type, BackEvidenceId = back ? Guid.NewGuid() : null, IsMock = mock, RecommendedAction = "PROCEED",
            Engine = "synthetic", EngineVersion = "1", SchemaVersion = "s", CatalogueVersion = "c", MaskingPolicyVersion = "m",
        };
        if (mrz is not null)
            reading.Fields.Add(new DocumentOcrField
            {
                FieldName = "mrzStatus", Label = "MRZ", DisplayValue = mrz, Sensitivity = "DOCUMENT_META", Band = "HIGH", ValidationStatus = "VALID",
            });
        Assert.Equal(expected, string.Join(",", DocumentAssurance.ReviewReasons(reading)));
    }

    [Theory]
    [InlineData(RequiredDocumentType.AADHAAR, "FRONT", "BACK")]
    [InlineData(RequiredDocumentType.PASSPORT, "INFO_PAGE", "ADDRESS_PAGE")]
    public void A_workflow_cannot_make_the_second_page_optional_or_leave_it_out(RequiredDocumentType type, string first, string second)
    {
        var both = Requirement("DOC", type, first, second);
        var optional = both with { Sides = [both.Sides[0], both.Sides[1] with { IsRequired = false }] };
        var alone = both with { Sides = [both.Sides[0]] };
        Assert.DoesNotContain(Validate(both), e => e.Contains(second));
        Assert.Contains(Validate(optional), e => e.Contains(second));
        Assert.Contains(Validate(alone), e => e.Contains(second));

        static List<string> Validate(RequirementSnapshot r) =>
            WorkflowRequirementValidator.Validate([r], [], false).Errors.Select(e => e.Message).ToList();
    }

    [Fact]
    public async Task Simulated_checks_are_reported_as_simulated_never_as_passed()
    {
        var (state, _, _) = await factory.ManualReviewAfterSimulatedPassAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var mocks = db.VerificationResults.Where(r => r.KycSessionId == state.Id && r.IsMock).ToList();
        Assert.Contains(mocks, r => r.CheckType == CheckType.QR_BARCODE);
        Assert.Contains(mocks, r => r.CheckType == CheckType.DOCUMENT_DETECTION);
        Assert.All(mocks, r => Assert.Equal(CheckStatus.SIMULATED, r.Status));
    }

    [Fact]
    public void A_mock_result_stored_as_passed_before_this_change_is_still_shown_as_simulated()
    {
        var stored = new VerificationResult { CheckType = CheckType.QR_BARCODE, Status = CheckStatus.PASSED, IsMock = true };
        Assert.Equal(CheckStatus.SIMULATED, KycSessionService.ToDto(stored).Status);
    }
}
