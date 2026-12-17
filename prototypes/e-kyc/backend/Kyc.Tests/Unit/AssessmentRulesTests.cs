using Kyc.API.Contracts.V1;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Assessments;
using Kyc.API.Services.FaceMatch;
using Kyc.API.Services.Liveness;
using Kyc.API.Services.Workflow;

namespace Kyc.Tests.Unit;

/// <summary>
/// What the producers report for each state of a case, and what the gate makes of a record. Synthetic facts only; no database.
/// </summary>
public sealed class AssessmentRulesTests
{
    private static readonly Guid Selfie = Guid.NewGuid(), Front = Guid.NewGuid(), Back = Guid.NewGuid(), OldSelfie = Guid.NewGuid();

    private static readonly ApprovedVerificationModels NoModels = new(new HashSet<string>(), new HashSet<string>());
    private static readonly ApprovedDocumentRoutes NoRoutes = new(new HashSet<string>());

    // facts

    private static CapturedEvidence Image(Guid id, EvidenceType type) => new()
    {
        Id = id, EvidenceType = type, StorageKey = "synthetic", ContentType = "image/jpeg", Sha256 = new string('A', 64),
        IsCurrent = true, CapturedAt = DateTimeOffset.UtcNow,
    };

    private static DocumentOcrResult Reading(string type = "PAN", string action = "PROCEED", bool mock = false, string? retry = null,
        string? expiry = null, params DocumentOcrField[] fields) => new()
        {
            Id = Guid.NewGuid(), DocumentType = type, RecommendedAction = action, IsMock = mock, RetryReasonsJson = retry ?? "[]",
            ExpiryStatus = expiry, Engine = "fake-ocr", EngineVersion = "1", SchemaVersion = "s", CatalogueVersion = "c",
            MaskingPolicyVersion = "m", FrontEvidenceId = Front, BackEvidenceId = Back, Fields = [.. fields],
        };

    private static DocumentOcrField Field(string name, string value, string? reconciliation = null) => new()
    {
        FieldName = name, Label = name, DisplayValue = value, Reconciliation = reconciliation, Sensitivity = "PERSONAL", Band = "HIGH",
        ValidationStatus = "VALID",
    };

    private static CaseDocument Document(DocumentOcrResult? reading, string key = "PAN_ID", string? expected = "PAN",
        string[]? required = null, params (string Side, Guid Id)[] pages) =>
        new(key, expected, true, required ?? ["FRONT"],
            (pages.Length > 0 ? pages : [("FRONT", Front)]).ToDictionary(p => p.Side, p => p.Id), reading);

    private static CaseFacts Facts(CaseDocument[] documents, LivenessAttempt? liveness = null, FaceComparison[]? comparisons = null,
        VerificationResult[]? results = null, bool selfie = true) =>
        new(null!, null!, documents,
            [Image(Front, EvidenceType.DOCUMENT_FRONT), Image(Back, EvidenceType.DOCUMENT_BACK), .. selfie ? [Image(Selfie, EvidenceType.SELFIE)] : Array.Empty<CapturedEvidence>()],
            results ?? [], liveness, comparisons ?? []);

    private static async Task<List<AssessmentDraft>> Documents(params CaseDocument[] documents) =>
        [.. await new DocumentAssessmentProducer().ProduceAsync(Facts(documents), "t", default)];

    private static async Task<List<AssessmentDraft>> Biometrics(LivenessAttempt? liveness = null, FaceComparison[]? comparisons = null,
        VerificationResult[]? results = null, ApprovedVerificationModels? models = null) =>
        [.. await new BiometricAssessmentProducer(models ?? NoModels)
            .ProduceAsync(Facts([Document(Reading())], liveness, comparisons, results), "t", default)];

    private static AssessmentDraft One(IEnumerable<AssessmentDraft> drafts, AssessmentType type) => drafts.Single(d => d.Type == type);

    // documents

    [Fact]
    public async Task A_correct_page_reports_what_was_measured_and_states_what_cannot_be()
    {
        var drafts = await Documents(Document(Reading()));

        Assert.Equal(CheckOutcome.PASSED, One(drafts, AssessmentType.DOCUMENT_CLASSIFICATION).Outcome);
        Assert.Equal(CheckOutcome.PASSED, One(drafts, AssessmentType.CAPTURE_QUALITY).Outcome);
        Assert.Equal(CheckOutcome.PASSED, One(drafts, AssessmentType.OCR_EXTRACTION).Outcome);
        foreach (var unmeasured in new[] { AssessmentType.DOCUMENT_STRUCTURE, AssessmentType.DOCUMENT_ISSUER })
            Assert.NotEqual(CheckOutcome.PASSED, One(drafts, unmeasured).Outcome);
        Assert.All(drafts.Where(d => d.Type != AssessmentType.DOCUMENT_CLASSIFICATION), d => Assert.Equal(PageKey.FRONT, d.PageKey));
    }

    [Fact]
    public async Task A_wrong_document_type_fails_classification()
    {
        var one = One(await Documents(Document(Reading("AADHAAR"))), AssessmentType.DOCUMENT_CLASSIFICATION);

        Assert.Equal((CheckOutcome.FAILED, "DOCUMENT_TYPE_MISMATCH"), (one.Outcome, one.ReasonCode));
    }

    [Fact]
    public async Task A_page_the_route_does_not_know_and_a_missing_page_are_both_reported()
    {
        var wrong = await Documents(Document(Reading(), pages: [("FRONT", Front), ("INFO_PAGE", Back)]));
        Assert.Contains(wrong, d => d.ReasonCode == "PAGE_NOT_IN_ROUTE" && d.Outcome == CheckOutcome.UNSUPPORTED);

        var missing = await Documents(Document(Reading("PASSPORT"), expected: "PASSPORT", required: ["INFO_PAGE", "ADDRESS_PAGE"],
            pages: [("INFO_PAGE", Front)]));
        Assert.Contains(missing, d => d.PageKey == PageKey.ADDRESS_PAGE && d.ReasonCode == "PAGE_NOT_CAPTURED"
            && d.Outcome == CheckOutcome.UNAVAILABLE);
    }

    [Fact]
    public async Task Poor_quality_conflicting_sources_and_an_expired_document_do_not_pass()
    {
        Assert.Equal(CheckOutcome.INCONCLUSIVE,
            One(await Documents(Document(Reading(retry: "[\"BLURRY\"]"))), AssessmentType.CAPTURE_QUALITY).Outcome);
        // A passport whose printed page and machine-readable zone disagree arrives here as a field that did not reconcile.
        var conflict = One(await Documents(Document(Reading("PASSPORT", fields: Field("name", "SAMPLE PERSON", "MISMATCH")),
            expected: "PASSPORT", required: ["INFO_PAGE"], pages: [("INFO_PAGE", Front)])), AssessmentType.OCR_EXTRACTION);
        Assert.Equal((CheckOutcome.FAILED, ReasonCategory.DATA_CONFLICT), (conflict.Outcome, conflict.ReasonCategory));
        Assert.Equal("DOCUMENT_EXPIRED", One(await Documents(Document(Reading(expiry: "EXPIRED"))), AssessmentType.OCR_EXTRACTION).ReasonCode);
    }

    [Fact]
    public async Task A_simulated_code_read_is_recorded_as_simulated_not_as_a_signature_check()
    {
        var qr = new VerificationResult
        {
            Id = Guid.NewGuid(), CheckType = CheckType.QR_BARCODE, Station = StationKey.DOCUMENT_VERIFICATION, Status = CheckStatus.PASSED,
            IsMock = true, IsCurrent = true,
        };
        var drafts = await new DocumentAssessmentProducer().ProduceAsync(
            Facts([Document(Reading("AADHAAR", fields: []), expected: "AADHAAR", pages: [("FRONT", Front), ("BACK", Back)],
                required: ["FRONT", "BACK"])], results: [qr]), "t", default);

        Assert.Contains(drafts, d => d.Type == AssessmentType.DOCUMENT_CRYPTOGRAPHIC && d.Outcome == CheckOutcome.SIMULATED);
        Assert.DoesNotContain(drafts, d => d.Type == AssessmentType.DOCUMENT_CRYPTOGRAPHIC && d.Outcome == CheckOutcome.PASSED);
    }

    // biometrics

    private static LivenessAttempt Attempt(bool completed = true, string? reasons = null, Guid? evidence = null, string? signals = null,
        string? padModel = null, double? score = null, bool simulatedPad = false) => new()
        {
            Id = Guid.NewGuid(), AttemptNumber = 1, ChallengeSequence = "LEFT", PolicyVersion = "test-challenge",
            ChallengeCompleted = completed, ReasonCodesJson = reasons, EvidenceId = evidence ?? Selfie, InjectionSignals = signals,
            PadModelId = padModel, PadScore = score, PadMinimum = padModel is null ? null : 0.8, PadSimulated = simulatedPad,
        };

    [Fact]
    public async Task The_challenge_result_is_its_own_answer_and_never_covers_attack_detection()
    {
        var done = await Biometrics(Attempt());
        // Completion is an interaction, never a pass (D15).
        Assert.Equal((CheckOutcome.INCONCLUSIVE, "CHALLENGE_COMPLETED"),
            (One(done, AssessmentType.ACTIVE_LIVENESS).Outcome, One(done, AssessmentType.ACTIVE_LIVENESS).ReasonCode));
        Assert.Equal((CheckOutcome.UNAVAILABLE, "NO_APPROVED_PAD_PROVIDER"),
            (One(done, AssessmentType.PRESENTATION_ATTACK).Outcome, One(done, AssessmentType.PRESENTATION_ATTACK).ReasonCode));
        Assert.Equal((CheckOutcome.UNAVAILABLE, "NOT_EXAMINED"),
            (One(done, AssessmentType.INJECTION_REPLAY).Outcome, One(done, AssessmentType.INJECTION_REPLAY).ReasonCode));

        Assert.Equal(CheckOutcome.FAILED, One(await Biometrics(Attempt(completed: false)), AssessmentType.ACTIVE_LIVENESS).Outcome);
        var late = One(await Biometrics(Attempt(false, $"[\"{LivenessReasons.StepTimeout}\"]")), AssessmentType.ACTIVE_LIVENESS);
        Assert.Equal((CheckOutcome.INCONCLUSIVE, "CHALLENGE_TIMED_OUT"), (late.Outcome, late.ReasonCode));
        var stale = One(await Biometrics(Attempt(evidence: OldSelfie)), AssessmentType.ACTIVE_LIVENESS);
        Assert.Equal((CheckOutcome.INCONCLUSIVE, "ATTEMPT_OF_EARLIER_CAPTURE"), (stale.Outcome, stale.ReasonCode));
        Assert.Equal("CHALLENGE_NOT_PERFORMED", One(await Biometrics(), AssessmentType.ACTIVE_LIVENESS).ReasonCode);
    }

    [Fact]
    public async Task Attack_detection_is_unsupported_without_approval_inconclusive_below_the_minimum_and_marked_when_simulated()
    {
        var unapproved = One(await Biometrics(Attempt(padModel: "some-pad", score: 0.99)), AssessmentType.PRESENTATION_ATTACK);
        Assert.Equal((CheckOutcome.UNSUPPORTED, "PAD_MODEL_NOT_APPROVED"), (unapproved.Outcome, unapproved.ReasonCode));

        var testOnly = new ApprovedVerificationModels(new HashSet<string> { "test-pad" }, new HashSet<string>());
        var low = One(await Biometrics(Attempt(padModel: "test-pad", score: 0.2), models: testOnly), AssessmentType.PRESENTATION_ATTACK);
        Assert.Equal(CheckOutcome.INCONCLUSIVE, low.Outcome);

        Assert.Equal(CheckOutcome.SIMULATED,
            One(await Biometrics(Attempt(simulatedPad: true)), AssessmentType.PRESENTATION_ATTACK).Outcome);
    }

    [Theory]
    [InlineData("DUPLICATE_FRAME", "SIGNAL_DETECTED", CheckOutcome.INCONCLUSIVE)]
    [InlineData("", "NO_APPROVED_INJECTION_DETECTOR", CheckOutcome.UNAVAILABLE)]
    public async Task Looking_for_repeated_frames_is_not_an_injection_detector(string signals, string code, CheckOutcome outcome)
    {
        var one = One(await Biometrics(Attempt(signals: signals)), AssessmentType.INJECTION_REPLAY);

        Assert.Equal((outcome, code), (one.Outcome, one.ReasonCode));
    }

    private static FaceComparison Compared(ComparisonOutcome outcome, Guid? selfie = null) => new()
    {
        Id = Guid.NewGuid(), DocumentKey = "PAN_ID", DocumentType = "PAN", Outcome = outcome.ToString(), ReasonCode = "SYNTHETIC",
        PolicyVersion = "p", ContractVersion = "c", SelfieEvidenceId = selfie ?? Selfie, DocumentEvidenceId = Front, IsCurrent = true,
    };

    [Theory]
    [InlineData(ComparisonOutcome.PASSED, CheckOutcome.PASSED)]
    [InlineData(ComparisonOutcome.BELOW_THRESHOLD, CheckOutcome.FAILED)]
    [InlineData(ComparisonOutcome.NO_PORTRAIT, CheckOutcome.INCONCLUSIVE)]
    [InlineData(ComparisonOutcome.UNAVAILABLE, CheckOutcome.UNAVAILABLE)]
    [InlineData(ComparisonOutcome.NOT_APPLICABLE, CheckOutcome.NOT_APPLICABLE)]
    public async Task Each_face_comparison_is_reported_for_its_own_document(ComparisonOutcome found, CheckOutcome expected)
    {
        var one = One(await Biometrics(comparisons: [Compared(found)]), AssessmentType.FACE_MATCH);

        Assert.Equal((expected, "PAN_ID"), (one.Outcome, one.RequirementKey));
    }

    [Fact]
    public async Task A_comparison_that_was_not_made_or_belongs_to_an_earlier_selfie_does_not_count()
    {
        Assert.Equal("NOT_COMPARED", One(await Biometrics(), AssessmentType.FACE_MATCH).ReasonCode);
        var stale = One(await Biometrics(comparisons: [Compared(ComparisonOutcome.PASSED, OldSelfie)]), AssessmentType.FACE_MATCH);
        Assert.Equal((CheckOutcome.INCONCLUSIVE, "COMPARISON_OF_EARLIER_CAPTURE"), (stale.Outcome, stale.ReasonCode));
    }

    // what the gate makes of the records

    private static readonly LivenessAttempt Spoke = new()
    {
        Id = Guid.NewGuid(), AttemptNumber = 1, ChallengeSequence = "LEFT", PolicyVersion = "p", EvidenceId = Selfie,
        SpokenSentence = "Two blue kites drift above the quiet market.",
    };

    private static readonly DocumentOcrResult PanReading = Reading(), AadhaarReading = Reading("AADHAAR");

    private static readonly CaseFacts TwoDocuments =
        Facts([Document(PanReading), Document(AadhaarReading, "AADHAAR_ID", "AADHAAR", null, ("FRONT", Back))], Spoke);

    private static AssessmentRecord Record(AssessmentType type, string subject, CheckOutcome outcome = CheckOutcome.PASSED,
        Guid? evidence = null, bool simulated = false, bool provenance = true) => new()
        {
            AssessmentId = Guid.NewGuid(), Type = type, SubjectKey = subject, Revision = 1, Mandatory = true, Outcome = outcome,
            ReasonCode = "SYNTHETIC", Explanation = "Synthetic.",
            // A comparison between documents rests on the pages of all of them and names the readings it was made from.
            EvidenceRefsJson = type == AssessmentType.CROSS_DOCUMENT ? $"[\"{Front}\",\"{Back}\"]" : $"[\"{evidence ?? Selfie}\"]",
            InputsJson = type == AssessmentType.CROSS_DOCUMENT ? $$"""{"readings":["{{PanReading.Id}}","{{AadhaarReading.Id}}"]}""" : null,
            Source = AssessmentSource.PROCESSING_SERVICE, MethodId = "approved", RuleVersion = "r", PolicyVersion = "p", IdempotencyKey = subject,
            ProviderRefJson = provenance ? $$"""{"provider":"approved","simulated":{{(simulated ? "true" : "false")}}}""" : null,
            // The checks of the person in front of the camera name the attempt they were made in.
            AttemptId = type is AssessmentType.ACTIVE_LIVENESS or AssessmentType.SPOKEN_RESPONSE or AssessmentType.PRESENTATION_ATTACK
                or AssessmentType.INJECTION_REPLAY ? Spoke.Id : null,
        };

    private static readonly ApprovedVerificationModels AllModels = new(new HashSet<string> { "approved" }, new HashSet<string> { "approved" })
    {
        Liveness = new HashSet<string> { "approved" }, Injection = new HashSet<string> { "approved" },
        SpokenResponse = new HashSet<string> { "approved" },
    };

    private static readonly ApprovedDocumentRoutes AllRoutes = new(new HashSet<string> { "approved" });

    private static Dictionary<string, AssessmentRecord> AllPass() =>
        AssessmentGate.Required(TwoDocuments).ToDictionary(r => r.SubjectKey, r => Record(r.Type, r.SubjectKey));

    private static IReadOnlyList<string> Blockers(Dictionary<string, AssessmentRecord> records,
        ApprovedVerificationModels? models = null, ApprovedDocumentRoutes? routes = null) =>
        AssessmentGate.Blockers(TwoDocuments, records, models ?? AllModels, routes ?? AllRoutes);

    [Fact]
    public void Only_a_complete_set_of_approved_passes_raises_nothing()
    {
        Assert.Contains(AssessmentGate.Required(TwoDocuments), r => r.Type == AssessmentType.CROSS_DOCUMENT);
        Assert.Equal(2, AssessmentGate.Required(TwoDocuments).Count(r => r.Type == AssessmentType.FACE_MATCH));

        Assert.Empty(Blockers(AllPass()));
        Assert.NotEmpty(Blockers(AllPass(), NoModels, NoRoutes));
        // One code per kind of check; which document it concerns is in the case view.
        Assert.Equal(AssessmentGate.Required(TwoDocuments).Select(r => $"ASSESSMENT_{r.Type}_MISSING").Distinct(), Blockers([]));
    }

    [Theory]
    [InlineData(CheckOutcome.FAILED, "FAILED")]
    [InlineData(CheckOutcome.INCONCLUSIVE, "INCONCLUSIVE")]
    [InlineData(CheckOutcome.UNAVAILABLE, "UNAVAILABLE")]
    [InlineData(CheckOutcome.UNSUPPORTED, "UNSUPPORTED")]
    [InlineData(CheckOutcome.SIMULATED, "SIMULATED")]
    [InlineData(CheckOutcome.NOT_APPLICABLE, "UNSUPPORTED")]
    public void Anything_but_a_pass_on_one_mandatory_check_blocks_approval(CheckOutcome outcome, string suffix)
    {
        var records = AllPass();
        var key = AssessmentSubjects.Key(AssessmentType.PRESENTATION_ATTACK);
        records[key] = Record(AssessmentType.PRESENTATION_ATTACK, key, outcome);

        Assert.Equal([$"ASSESSMENT_PRESENTATION_ATTACK_{suffix}"], Blockers(records));
    }

    [Fact]
    public void A_pass_without_provenance_simulated_or_over_images_no_longer_held_blocks_approval()
    {
        var key = AssessmentSubjects.Key(AssessmentType.PRESENTATION_ATTACK);
        string Problem(AssessmentRecord record)
        {
            var records = AllPass();
            records[key] = record;
            return Assert.Single(Blockers(records));
        }

        Assert.EndsWith("_NOT_APPROVED", Problem(Record(AssessmentType.PRESENTATION_ATTACK, key, provenance: false)));
        Assert.EndsWith("_SIMULATED", Problem(Record(AssessmentType.PRESENTATION_ATTACK, key, simulated: true)));
        Assert.EndsWith("_STALE", Problem(Record(AssessmentType.PRESENTATION_ATTACK, key, evidence: OldSelfie)));
    }

    [Fact]
    public void A_failed_check_that_was_not_mandatory_still_blocks()
    {
        var records = AllPass();
        var extra = Record(AssessmentType.CROSS_DOCUMENT, "CROSS_DOCUMENT///person.address", CheckOutcome.FAILED);
        extra.Mandatory = false;
        records[extra.SubjectKey] = extra;

        Assert.Equal(["ASSESSMENT_CROSS_DOCUMENT_FAILED"], Blockers(records));
    }

    [Fact]
    public async Task Showing_a_sentence_is_never_recorded_as_a_spoken_response()
    {
        var shown = One(await Biometrics(Spoke), AssessmentType.SPOKEN_RESPONSE);
        Assert.Equal((CheckOutcome.UNAVAILABLE, "SPOKEN_RESPONSE_NOT_CHECKED", true), (shown.Outcome, shown.ReasonCode, shown.Mandatory));
        Assert.Equal(Spoke.Id, shown.AttemptId);

        var none = One(await Biometrics(), AssessmentType.SPOKEN_RESPONSE);
        Assert.Equal((CheckOutcome.UNAVAILABLE, "NO_SENTENCE_ISSUED", true), (none.Outcome, none.ReasonCode, none.Mandatory));
    }

    [Fact]
    public void The_gate_requires_the_spoken_response_and_no_synchronisation_check()
    {
        var required = AssessmentGate.Required(TwoDocuments).Select(r => r.Type).ToList();

        Assert.Contains(AssessmentType.SPOKEN_RESPONSE, required);
        Assert.DoesNotContain(AssessmentType.AUDIO_VIDEO_SYNC, required);
        Assert.Empty(ApprovedVerificationModels.None.SpokenResponse);
    }

    [Fact]
    public void Every_code_the_gate_can_raise_has_plain_words()
    {
        var known = AssessmentGate.Glossary().Select(g => g.Code).ToHashSet();

        foreach (var type in Enum.GetValues<AssessmentType>())
            foreach (var suffix in new[] { "MISSING", "STALE", "FAILED", "INCONCLUSIVE", "UNAVAILABLE", "UNSUPPORTED", "SIMULATED", "NOT_APPROVED" })
                Assert.Contains($"ASSESSMENT_{type}_{suffix}", known);
    }
}
