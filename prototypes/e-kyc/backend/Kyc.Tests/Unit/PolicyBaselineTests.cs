using Kyc.API.Contracts.V1;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Assessments;
using Kyc.API.Services.Assurance;
using Kyc.API.Services.Decisions;
using Kyc.API.Services.Liveness;
using Kyc.API.Services.Workflow;

namespace Kyc.Tests.Unit;

/// <summary>The versioned rules themselves: the assurance matrix, record compatibility and identity, and conflicting answers.</summary>
public sealed class PolicyBaselineTests
{
    private static readonly Guid PanImage = Guid.NewGuid(), AadhaarImage = Guid.NewGuid();

    private static CapturedEvidence Image(Guid id) => new()
    {
        Id = id, EvidenceType = EvidenceType.DOCUMENT_FRONT, StorageKey = "synthetic", ContentType = "image/jpeg",
        Sha256 = new string('A', 64), IsCurrent = true, CapturedAt = DateTimeOffset.UtcNow,
    };

    private static readonly CaseFacts Facts = new(null!, null!,
        [
            new CaseDocument("PAN_ID", "PAN", true, ["FRONT"], new Dictionary<string, Guid> { ["FRONT"] = PanImage }, null),
            new CaseDocument("AADHAAR_ID", "AADHAAR", true, ["FRONT"], new Dictionary<string, Guid> { ["FRONT"] = AadhaarImage }, null),
        ],
        [Image(PanImage), Image(AadhaarImage)], [], null, []);

    private static readonly ApprovedVerificationModels Models = new(new HashSet<string>(), new HashSet<string>());
    private static readonly ApprovedDocumentRoutes Routes = new(new HashSet<string> { "approved" });

    private static AssessmentRecord Pass(string requirement, Guid evidence, PageKey? page = null, string? contract = null) => new()
    {
        AssessmentId = Guid.NewGuid(), Type = AssessmentType.DOCUMENT_CLASSIFICATION, SubjectKey = "k", Revision = 1,
        RequirementKey = requirement, PageKey = page, Outcome = CheckOutcome.PASSED, ReasonCode = "SYNTHETIC", Explanation = "Synthetic.",
        EvidenceRefsJson = $"[\"{evidence}\"]", Source = AssessmentSource.PROCESSING_SERVICE, MethodId = "approved", RuleVersion = "r",
        PolicyVersion = "p", IdempotencyKey = "i", ProviderRefJson = """{"provider":"approved","simulated":false}""",
        ContractVersion = contract ?? ContractInfo.Version,
    };

    private static string? Problem(AssessmentRecord record) => AssessmentGate.Problem(record, Facts, Models, Routes);

    [Fact]
    public void A_record_of_another_major_contract_version_is_not_read_and_a_minor_one_is()
    {
        Assert.Null(Problem(Pass("PAN_ID", PanImage, contract: "1.2.0-provisional")));
        Assert.Equal("CONTRACT_MISMATCH", Problem(Pass("PAN_ID", PanImage, contract: "2.0.0")));
        Assert.Equal("CONTRACT_MISMATCH", Problem(Pass("PAN_ID", PanImage, contract: "")));
    }

    [Fact]
    public void A_record_resting_on_another_documents_image_or_an_unknown_document_does_not_count()
    {
        Assert.Null(Problem(Pass("PAN_ID", PanImage)));
        Assert.Equal("MISMATCHED", Problem(Pass("PAN_ID", AadhaarImage)));
        Assert.Equal("MISMATCHED", Problem(Pass("PASSPORT_ID", PanImage)));
        Assert.Equal("MISMATCHED", Problem(Pass("PAN_ID", PanImage, PageKey.BACK)));
    }

    [Theory]
    [InlineData(CheckOutcome.PASSED, CheckOutcome.FAILED)]
    [InlineData(CheckOutcome.PASSED, CheckOutcome.UNAVAILABLE)]
    [InlineData(CheckOutcome.INCONCLUSIVE, CheckOutcome.FAILED)]
    [InlineData(CheckOutcome.PASSED, CheckOutcome.SIMULATED)]
    public void Of_two_answers_to_one_question_the_more_favourable_never_wins(CheckOutcome favourable, CheckOutcome other)
    {
        AssessmentDraft Draft(CheckOutcome o) => new()
        {
            Type = AssessmentType.CAPTURE_QUALITY, Outcome = o, ReasonCode = o.ToString(), Explanation = "Synthetic.", RequirementKey = "PAN_ID",
        };

        Assert.Equal(other, Assert.Single(AssessmentOrchestrator.Reconcile([Draft(favourable), Draft(other)])).Outcome);
        Assert.Equal(other, Assert.Single(AssessmentOrchestrator.Reconcile([Draft(other), Draft(favourable)])).Outcome);
    }

    [Fact]
    public void The_matrix_has_a_row_for_every_document_layer_and_biometric_question_and_approves_nothing()
    {
        var rows = AssuranceMatrix.Current.Rows();

        foreach (var type in Enum.GetValues<AssessmentType>()) Assert.Contains(rows, r => r.Type == type);
        foreach (var kind in Enum.GetValues<DocumentKind>()) Assert.Contains(rows, r => r.Document == kind);
        Assert.All(rows, r => Assert.False(string.IsNullOrWhiteSpace(r.Implementation)));
        Assert.DoesNotContain(rows, r => r.Implementation == "Approved");
        Assert.DoesNotContain(rows, r => r.WhenUnavailable == CheckOutcome.PASSED);
    }

    [Fact]
    public void The_published_matrix_is_the_one_the_code_holds()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "programme", "ASSURANCE_MATRIX.md");
        var expected = AssuranceMatrix.Current.ToMarkdown();
        if (Environment.GetEnvironmentVariable("EKYC_WRITE_DOCS") == "1") File.WriteAllText(path, expected);

        Assert.Equal(expected, File.ReadAllText(path).Replace("\r\n", "\n"));
    }

    [Fact]
    public void Each_sentence_to_read_is_drawn_afresh()
    {
        var sentences = Enumerable.Range(0, 200).Select(_ => SpokenSentence.Next()).ToList();

        Assert.True(sentences.Distinct().Count() > 190);
        Assert.All(sentences, s => Assert.Matches(@"^[A-Z][a-z]+ [a-z]+ [a-z]+ [a-z]+ [a-z]+ the [a-z]+ [a-z]+\.$", s));
    }
}

/// <summary>Decision D19: staff text is kept after the case values are deleted, so it must not repeat them.</summary>
public sealed class StaffTextPrivacyTests
{
    private static readonly (string, string)[] Values =
    [
        ("person.full_name", "ASHA VERMA"), ("person.date_of_birth", "1990-04-07"),
        ("person.address", "12 Lotus Lane, Sample Nagar, 560001"),
    ];

    [Theory]
    [InlineData("The photo matches Asha well enough.")]
    [InlineData("asha verma was compared with the card.")]
    [InlineData("Born 07/04/1990 according to the card.")]
    [InlineData("Born 1990-04-07 according to the card.")]
    [InlineData("They live at lotus lane according to the card.")]
    [InlineData("The postcode 560001 is printed clearly.")]
    public void A_repeated_case_value_is_recognised(string text) => Assert.True(ReviewPolicy.RepeatsCaseValue(text, Values));

    [Theory]
    [InlineData("The holder's name agrees on both documents.")]
    [InlineData("Date of birth differs between the two cards; a person compared them.")]
    [InlineData("The address field is unreadable on the back page.")]
    [InlineData("")]
    public void Referring_to_a_field_without_its_value_is_allowed(string text) => Assert.False(ReviewPolicy.RepeatsCaseValue(text, Values));
}
