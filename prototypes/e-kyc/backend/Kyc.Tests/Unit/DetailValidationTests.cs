using Kyc.API.Contracts.V1;
using Kyc.API.Entities;
using Kyc.API.Services.Assessments;
using Kyc.API.Services.Ocr;
using Kyc.API.Services.Validation;
using Kyc.API.Models;

namespace Kyc.Tests.Unit;

/// <summary>Field and relationship outcomes from synthetic readings. No document is read or verified here.</summary>
public sealed class DetailValidationTests
{
    private static readonly string[] Types = ["AADHAAR", "PAN", "PASSPORT"];

    private static DocumentOcrField F(string name, string? value = "SYNTHETIC", string status = "VALID", string band = "HIGH",
        string? code = null, string? reconciliation = null, decimal confidence = 0.97m, string? fieldStatus = "USABLE") => new()
    {
        FieldName = name, Label = name, DisplayValue = value, ValidationStatus = status, Band = band, ValidationCode = code,
        Reconciliation = reconciliation, OcrConfidence = confidence, ExtractionConfidence = confidence, FieldStatus = fieldStatus,
        Sensitivity = "PERSONAL",
    };

    /// <summary>A reading with every registry field of the type present, well formed and certain.</summary>
    private static DocumentOcrResult Reading(string type, params DocumentOcrField[] replace)
    {
        // Values the passport's own rules accept; other fields only need to be present here.
        var passport = new Dictionary<string, string>
        {
            ["mrzStatus"] = "CHECK_DIGITS_VALID", ["nationality"] = "INDIAN", ["sex"] = "F", ["address"] = "SYNTHETIC HOUSE, NOWHERE",
            ["dateOfBirth"] = "1990-01-31", ["dateOfExpiry"] = "2030-12-31",
        };
        var fields = OcrRegistry.Documents[type].Fields.Select(f => f.Name == "mrzStatus" ? F(f.Name, "CHECK_DIGITS_VALID")
            : F(f.Name, type == "PASSPORT" && passport.TryGetValue(f.Name, out var value) ? value : "SYNTHETIC", reconciliation: type == "PASSPORT" && f.Name is "passportNumber" or "surname" or "givenNames" or "nationality" or "sex"
                or "dateOfBirth" or "dateOfExpiry" ? "AGREEMENT" : null)).ToList();
        foreach (var x in replace) { fields.RemoveAll(f => f.FieldName == x.FieldName); fields.Add(x); }
        return new()
        {
            Id = Guid.NewGuid(), DocumentType = type, RecommendedAction = "PROCEED", Engine = "e", EngineVersion = "1", SchemaVersion = "s",
            CatalogueVersion = "c", MaskingPolicyVersion = "m", RegistryVersion = OcrRegistry.Version, IsCurrent = true, Fields = fields,
        };
    }

    private static readonly DateOnly Today = new(2027, 2, 28);

    private static DocumentDetails Judge(string type, DocumentOcrResult? reading, string[]? configured = null, decimal? min = null) =>
        DetailValidation.Evaluate("IDENTITY_DOCUMENT", type, configured ?? [], min, reading, Today);

    private static FieldValidation Field(DocumentDetails d, string name) => d.Fields.Single(f => f.Field == name);

    [Fact]
    public void Each_route_has_its_own_mandatory_fields_from_its_profile()
    {
        string[] Mandatory(string type) => Judge(type, Reading(type)).Fields.Where(f => f.Mandatory).Select(f => f.Field).Order().ToArray();
        Assert.Equal(["aadhaarNumber", "dateOfBirth", "name", "yearOfBirth"], Mandatory("AADHAAR"));
        Assert.Equal(["dateOfBirth", "name", "panNumber"], Mandatory("PAN"));
        Assert.Equal(["address", "dateOfBirth", "dateOfExpiry", "givenNames", "nationality", "passportNumber", "sex", "surname"], Mandatory("PASSPORT"));
        Assert.All(Types, t => Assert.DoesNotContain(Judge(t, Reading(t)).Fields, f => f.Field is "mrzStatus" or "aadhaarFormat"));
    }

    [Theory]
    [InlineData("AADHAAR")]
    [InlineData("PAN")]
    [InlineData("PASSPORT")]
    public void Certain_well_formed_mandatory_details_leave_no_blocker(string type) =>
        Assert.Empty(DetailValidation.Blockers([Judge(type, Reading(type))]));

    /// <summary>A presence-only rule stays unconfigured everywhere it has no passport rule of its own.</summary>
    [Fact]
    public void A_mandatory_field_with_no_content_rule_is_uncertain_not_valid()
    {
        var d = Judge("AADHAAR", Reading("AADHAAR"), ["address"]);
        Assert.Equal((DetailOutcome.UNCERTAIN, "RULE_NOT_CONFIGURED"), (Field(d, "address").Outcome, Field(d, "address").Reason));
        Assert.Equal(["DETAILS_FIELD_UNCERTAIN"], DetailValidation.Blockers([d]));
    }

    [Theory]
    [InlineData("nationality", "INDIAN", DetailOutcome.VALID, "RULE_PASSED")]
    [InlineData("nationality", " ind ", DetailOutcome.VALID, "RULE_PASSED")]
    [InlineData("nationality", "FRENCH", DetailOutcome.UNCERTAIN, "NATIONALITY_UNSUPPORTED")]
    [InlineData("nationality", "1ND", DetailOutcome.UNCERTAIN, "NATIONALITY_UNSUPPORTED")]
    [InlineData("nationality", "   ", DetailOutcome.MISSING, "NOT_EXTRACTED")]
    [InlineData("sex", "M", DetailOutcome.VALID, "RULE_PASSED")]
    [InlineData("sex", "f", DetailOutcome.VALID, "RULE_PASSED")]
    [InlineData("sex", "T", DetailOutcome.VALID, "RULE_PASSED")]
    [InlineData("sex", "X", DetailOutcome.UNCERTAIN, "SEX_UNSUPPORTED")]
    [InlineData("sex", "MALE", DetailOutcome.INVALID, "SEX_NOT_IN_SPECIFICATION")]
    [InlineData("sex", null, DetailOutcome.MISSING, "NOT_EXTRACTED")]
    [InlineData("address", "X", DetailOutcome.VALID, "ADDRESS_TEXT_READ")]
    [InlineData("address", "नगर", DetailOutcome.VALID, "ADDRESS_TEXT_READ")]
    [InlineData("address", "12/4 - 560001", DetailOutcome.INVALID, "ADDRESS_NO_TEXT")]
    [InlineData("address", " \t ", DetailOutcome.MISSING, "NOT_EXTRACTED")]
    [InlineData("address", null, DetailOutcome.MISSING, "NOT_EXTRACTED")]
    [InlineData("dateOfBirth", "31/01/1990", DetailOutcome.INVALID, "DATE_NOT_VALID")]
    [InlineData("dateOfExpiry", "2027-02-29", DetailOutcome.INVALID, "DATE_NOT_VALID")]
    public void Passport_field_rules(string name, string? value, DetailOutcome outcome, string reason)
    {
        var field = F(name, value);
        var d = Judge("PASSPORT", Reading("PASSPORT", field));
        Assert.Equal((outcome, reason), (Field(d, name).Outcome, Field(d, name).Reason));
        Assert.Equal(value, field.DisplayValue); // compared, never rewritten
        if (outcome == DetailOutcome.VALID) Assert.Empty(DetailValidation.Blockers([d]));
        else Assert.Contains("DETAILS_FIELD_" + outcome, DetailValidation.Blockers([d]));
    }

    [Theory]
    [InlineData("nationality")]
    [InlineData("sex")]
    [InlineData("address")]
    [InlineData("dateOfBirth")]
    [InlineData("dateOfExpiry")]
    [InlineData("surname")]
    [InlineData("givenNames")]
    [InlineData("passportNumber")]
    public void Every_mandatory_passport_field_blocks_when_invalid_missing_or_doubtful(string name)
    {
        foreach (var (field, outcome) in new[]
        {
            (F(name, status: "INVALID_FORMAT", code: "PATTERN"), DetailOutcome.INVALID),
            (F(name, null, "MISSING"), DetailOutcome.MISSING),
            (F(name, status: "UNCERTAIN", code: "UNREADABLE"), DetailOutcome.UNCERTAIN),
            (F(name, band: "LOW"), DetailOutcome.UNCERTAIN),
        })
        {
            var d = Judge("PASSPORT", Reading("PASSPORT", field));
            Assert.Equal(outcome, Field(d, name).Outcome);
            Assert.Contains("DETAILS_FIELD_" + outcome, DetailValidation.Blockers([d]));
        }
    }

    /// <summary>Today is 2027-02-28. The processing service's own clock does not decide: its "expired" code is re-evaluated.</summary>
    [Theory]
    [InlineData("2030-01-01", DetailOutcome.VALID, "NOT_EXPIRED")]
    [InlineData("2027-03-01", DetailOutcome.VALID, "NOT_EXPIRED")]
    [InlineData("2027-02-28", DetailOutcome.VALID, "NOT_EXPIRED")]
    [InlineData("2027-02-27", DetailOutcome.UNCERTAIN, "DOCUMENT_EXPIRED")]
    [InlineData("2024-02-29", DetailOutcome.UNCERTAIN, "DOCUMENT_EXPIRED")]
    public void Passport_expiry_is_valid_through_the_date_itself(string expiry, DetailOutcome outcome, string reason)
    {
        foreach (var field in new[] { F("dateOfExpiry", expiry), F("dateOfExpiry", expiry, "UNCERTAIN", code: "DOCUMENT_EXPIRED") })
        {
            var d = Judge("PASSPORT", Reading("PASSPORT", field));
            Assert.Equal(DetailOutcome.VALID, Field(d, "dateOfExpiry").Outcome); // a real date; eligibility is the check
            var check = d.Checks.Single(c => c.Rule == "PASSPORT_NOT_EXPIRED");
            Assert.Equal((outcome, reason), (check.Outcome, check.Reason));
            Assert.Equal(outcome != DetailOutcome.VALID, DetailValidation.Blockers([d]).Count > 0);
        }
    }

    [Theory]
    [InlineData("1990-01-31", "2030-12-31", DetailOutcome.VALID, "BIRTH_BEFORE_EXPIRY")]
    [InlineData("2030-12-31", "2030-12-31", DetailOutcome.INVALID, "BIRTH_NOT_BEFORE_EXPIRY")]
    [InlineData("2031-01-01", "2030-12-31", DetailOutcome.INVALID, "BIRTH_NOT_BEFORE_EXPIRY")]
    [InlineData(null, "2030-12-31", DetailOutcome.MISSING, "DATE_MISSING")]
    [InlineData("1990-01-31", null, DetailOutcome.MISSING, "DATE_MISSING")]
    [InlineData("31/01/1990", "2030-12-31", DetailOutcome.UNCERTAIN, "DATES_NOT_ESTABLISHED")]
    public void Passport_birth_date_precedes_expiry(string? birth, string? expiry, DetailOutcome outcome, string reason)
    {
        var d = Judge("PASSPORT", Reading("PASSPORT", F("dateOfBirth", birth), F("dateOfExpiry", expiry)));
        var check = d.Checks.Single(c => c.Rule == "PASSPORT_BIRTH_BEFORE_EXPIRY");
        Assert.Equal((outcome, reason), (check.Outcome, check.Reason));
        Assert.Equal(["dateOfBirth", "dateOfExpiry"], check.Fields);
    }

    [Fact]
    public void A_doubtful_date_is_never_compared()
    {
        var d = Judge("PASSPORT", Reading("PASSPORT", F("dateOfExpiry", "2030-12-31", band: "MEDIUM")));
        Assert.All(d.Checks.Where(c => c.Rule.StartsWith("PASSPORT_")),
            c => Assert.Equal((DetailOutcome.UNCERTAIN, "DATES_NOT_ESTABLISHED"), (c.Outcome, c.Reason)));
    }

    public static TheoryData<string, string> Every() => new()
    {
        { "AADHAAR", "name" }, { "PAN", "panNumber" }, { "PASSPORT", "passportNumber" },
    };

    [Theory]
    [MemberData(nameof(Every))]
    public void A_missing_invalid_or_doubtful_mandatory_field_blocks_with_its_own_outcome(string type, string name)
    {
        void Case(DocumentOcrField field, DetailOutcome outcome, string reason)
        {
            var d = Judge(type, Reading(type, field));
            Assert.Equal((outcome, reason), (Field(d, name).Outcome, Field(d, name).Reason));
            Assert.Contains("DETAILS_FIELD_" + outcome, DetailValidation.Blockers([d]));
        }
        Case(F(name, null, "MISSING"), DetailOutcome.MISSING, "NOT_EXTRACTED");
        Case(F(name, status: "INVALID_FORMAT", code: "PATTERN"), DetailOutcome.INVALID, "PATTERN");
        Case(F(name, status: "CHECKSUM_FAILED", code: "CHECKSUM"), DetailOutcome.INVALID, "CHECKSUM");
        Case(F(name, status: "UNCERTAIN", code: "UNUSUAL"), DetailOutcome.UNCERTAIN, "UNUSUAL");
        Case(F(name, status: "SOMETHING_NEW"), DetailOutcome.UNCERTAIN, "NOT_ESTABLISHED");
        Case(F(name, band: "MEDIUM"), DetailOutcome.UNCERTAIN, "LOW_CONFIDENCE");
        Case(F(name, fieldStatus: "AMBIGUOUS"), DetailOutcome.UNCERTAIN, "LOW_CONFIDENCE");
        Case(F(name, reconciliation: "CONFLICT"), DetailOutcome.INVALID, "SOURCES_CONFLICT");
        Case(F(name, reconciliation: "UNRESOLVED"), DetailOutcome.UNCERTAIN, "SOURCES_UNRESOLVED");

        // A field the reading does not mention at all is missing too.
        var without = Reading(type);
        foreach (var f in without.Fields.Where(f => f.FieldName == name).ToList()) without.Fields.Remove(f);
        Assert.Equal(DetailOutcome.MISSING, Field(Judge(type, without), name).Outcome);
    }

    [Fact]
    public void An_optional_field_is_reported_and_never_blocks_unless_the_workflow_requires_it()
    {
        var reading = Reading("PAN", F("fatherName", status: "INVALID_FORMAT", code: "PATTERN"));
        var free = Judge("PAN", reading);
        Assert.Equal((false, DetailOutcome.INVALID), (Field(free, "fatherName").Mandatory, Field(free, "fatherName").Outcome));
        Assert.Empty(DetailValidation.Blockers([free]));
        var required = Judge("PAN", reading, ["fatherName"]);
        Assert.True(Field(required, "fatherName").Mandatory);
        Assert.Equal(["DETAILS_FIELD_INVALID"], DetailValidation.Blockers([required]));
    }

    [Fact]
    public void A_required_field_the_document_does_not_have_fails_safe()
    {
        var d = Judge("PAN", Reading("PAN"), ["address"]);
        Assert.Equal((DetailOutcome.UNCERTAIN, "FIELD_NOT_IN_PROFILE"), (Field(d, "address").Outcome, Field(d, "address").Reason));
        Assert.Equal(["DETAILS_FIELD_UNCERTAIN"], DetailValidation.Blockers([d]));
    }

    [Fact]
    public void The_workflows_own_confidence_minimum_applies()
    {
        var reading = Reading("PAN", F("name", confidence: 0.80m));
        Assert.Equal(DetailOutcome.VALID, Field(Judge("PAN", reading), "name").Outcome);
        Assert.Equal("BELOW_WORKFLOW_CONFIDENCE", Field(Judge("PAN", reading, min: 0.9m), "name").Reason);
    }

    [Fact]
    public void Birth_date_or_year_is_enough_but_a_wrong_one_is_not_hidden_by_the_other()
    {
        DocumentDetails With(params DocumentOcrField[] f) => Judge("AADHAAR", Reading("AADHAAR", f));
        DocumentOcrField No(string n) => F(n, null, "NOT_APPLICABLE");
        RelationshipValidation Birth(DocumentDetails d) => d.Checks.Single(c => c.Rule == "ONE_OF_BIRTH");

        var one = With(No("yearOfBirth"));
        Assert.Equal(DetailOutcome.NOT_APPLICABLE, Field(one, "yearOfBirth").Outcome);
        Assert.Equal(DetailOutcome.VALID, Birth(one).Outcome);
        Assert.Empty(DetailValidation.Blockers([one]));

        var none = With(No("yearOfBirth"), No("dateOfBirth"));
        Assert.Equal((DetailOutcome.MISSING, "NONE_OF_ALTERNATIVES_READ"), (Birth(none).Outcome, Birth(none).Reason));
        Assert.Contains("DETAILS_CHECK_MISSING", DetailValidation.Blockers([none]));

        var wrong = With(F("yearOfBirth", status: "INVALID_FORMAT", code: "YEAR_IMPLAUSIBLE"));
        Assert.Equal(DetailOutcome.INVALID, Birth(wrong).Outcome);
        Assert.Contains("DETAILS_CHECK_INVALID", DetailValidation.Blockers([wrong]));

        var doubtful = With(F("dateOfBirth", band: "MEDIUM"), No("yearOfBirth"));
        Assert.Equal(DetailOutcome.UNCERTAIN, Birth(doubtful).Outcome);
    }

    [Theory]
    [InlineData("CHECK_DIGITS_VALID", DetailOutcome.VALID)]
    [InlineData("CHECK_DIGITS_FAILED", DetailOutcome.INVALID)]
    [InlineData("NOT_FOUND", DetailOutcome.UNCERTAIN)]
    [InlineData(null, DetailOutcome.MISSING)]
    public void Passport_check_digits(string? status, DetailOutcome expected)
    {
        var d = Judge("PASSPORT", Reading("PASSPORT", F("mrzStatus", status)));
        Assert.Equal(expected, d.Checks.Single(c => c.Rule == "MRZ_CHECK_DIGITS").Outcome);
    }

    [Theory]
    [InlineData("CONFLICT", DetailOutcome.INVALID, "SOURCES_CONFLICT")]
    [InlineData("UNRESOLVED", DetailOutcome.UNCERTAIN, "SOURCES_UNRESOLVED")]
    [InlineData("SINGLE_SOURCE_VIZ", DetailOutcome.NOT_APPLICABLE, "SINGLE_SOURCE")]
    [InlineData("AGREEMENT", DetailOutcome.VALID, "SOURCES_AGREE")]
    public void Passport_printed_and_machine_readable_agreement(string reconciliation, DetailOutcome outcome, string reason)
    {
        var d = Judge("PASSPORT", Reading("PASSPORT", F("surname", reconciliation: reconciliation)));
        var check = d.Checks.Single(c => c.Rule == "PRINTED_AND_MACHINE_READABLE_AGREE");
        Assert.Equal((outcome, reason), (check.Outcome, check.Reason));
    }

    [Fact]
    public void Relationship_rules_apply_only_to_their_own_route()
    {
        Assert.Empty(Judge("PAN", Reading("PAN")).Checks);
        Assert.Equal(["ONE_OF_BIRTH"], Judge("AADHAAR", Reading("AADHAAR")).Checks.Select(c => c.Rule));
        Assert.Equal(["MRZ_CHECK_DIGITS", "PRINTED_AND_MACHINE_READABLE_AGREE", "PASSPORT_NOT_EXPIRED", "PASSPORT_BIRTH_BEFORE_EXPIRY"],
            Judge("PASSPORT", Reading("PASSPORT")).Checks.Select(c => c.Rule));
        var sides = Reading("AADHAAR");
        sides.ReviewReasonsJson = """["IDENTIFIER_SIDE_MISMATCH"]""";
        Assert.Contains("DETAILS_CHECK_INVALID", DetailValidation.Blockers([Judge("AADHAAR", sides)]));
    }

    [Theory]
    [InlineData("none", "DOCUMENT_NOT_READ")]
    [InlineData("mock", "SIMULATED_READING")]
    [InlineData("type", "DOCUMENT_TYPE_MISMATCH")]
    [InlineData("ruleset", "RULESET_VERSION_MISMATCH")]
    public void A_reading_that_cannot_be_relied_on_establishes_nothing(string fault, string reason)
    {
        var reading = Reading("PAN");
        if (fault == "mock") reading.IsMock = true;
        if (fault == "type") reading.DocumentType = "AADHAAR";
        if (fault == "ruleset") reading.RegistryVersion = "OTHER";
        var d = Judge("PAN", fault == "none" ? null : reading);
        Assert.All(d.Fields, f => Assert.Equal((DetailOutcome.UNCERTAIN, reason), (f.Outcome, f.Reason)));
        Assert.Contains("DETAILS_FIELD_UNCERTAIN", DetailValidation.Blockers([d]));
    }

    [Fact]
    public void A_type_without_rules_blocks()
    {
        var d = DetailValidation.Evaluate("K", null, [], null, null, Today);
        Assert.Contains(DetailValidation.RulesetUnavailable, DetailValidation.Blockers([d]));
    }

    [Fact]
    public void Every_blocker_has_words_and_every_result_names_its_ruleset()
    {
        foreach (var outcome in new[] { DetailOutcome.INVALID, DetailOutcome.MISSING, DetailOutcome.UNCERTAIN })
            foreach (var code in new[] { DetailValidation.FieldPrefix + outcome, DetailValidation.CheckPrefix + outcome })
                Assert.DoesNotContain("has not passed (", Kyc.API.Services.Decisions.GateBlockers.Describe(code).Explanation);
        Assert.Equal($"detail-rules/2+{OcrRegistry.Version}", Judge("PAN", Reading("PAN")).Ruleset);
    }

    [Fact]
    public void A_reading_of_deleted_or_superseded_images_is_not_used()
    {
        var reading = Reading("PAN");
        reading.FrontEvidenceId = Guid.NewGuid();
        var requirement = new RequirementSnapshot("PAN_ID", "PAN", RequiredDocumentType.PAN, true, 1, null, null, null, null, true, 3, "PAN", [],
            "STANDARD", [new RequirementSideSnapshot("FRONT", "Front", null, 1, true)]);
        var snapshot = new WorkflowSnapshot(Guid.NewGuid(), 1, "C", "N", [], 2, [requirement]);
        var page = new CapturedEvidence
        {
            Id = reading.FrontEvidenceId, EvidenceType = EvidenceType.DOCUMENT_FRONT, StorageKey = "synthetic", ContentType = "image/jpeg",
            Sha256 = new string('A', 64), IsCurrent = true,
        };
        CaseFacts Facts(params CapturedEvidence[] held) => new(null!, snapshot,
            [new CaseDocument("PAN_ID", "PAN", true, ["FRONT"], new Dictionary<string, Guid> { ["FRONT"] = page.Id }, reading)], held, [], null, []);
        string Reason(CaseFacts f) => DetailValidation.For(f, Today)[0].Fields[0].Reason;

        Assert.Equal("RULE_PASSED", Reason(Facts(page)));
        reading.IsCurrent = false;
        Assert.Equal("DOCUMENT_NOT_READ", Reason(Facts(page)));
        reading.IsCurrent = true;
        page.DeletedAt = DateTimeOffset.UtcNow;
        Assert.Equal("DOCUMENT_NOT_READ", Reason(Facts(page)));
        Assert.Equal("DOCUMENT_NOT_READ", Reason(Facts()));
    }

    /// <summary>Only a value that passes its rules and was merely read with too little confidence may be excepted (AD-11).</summary>
    [Fact]
    public void Only_reading_confidence_alone_is_marked_as_the_sole_doubt()
    {
        bool Sole(string type, string name, DocumentOcrField field, decimal? min = null) =>
            Field(Judge(type, Reading(type, field), min: min), name).CertaintyOnly;

        Assert.True(Sole("PAN", "name", F("name", band: "MEDIUM")));
        Assert.True(Sole("PAN", "name", F("name", confidence: 0.8m), min: 0.9m));
        Assert.True(Sole("PASSPORT", "sex", F("sex", "F", band: "LOW")));

        Assert.False(Sole("PAN", "name", F("name"))); // passes: nothing to except
        Assert.False(Sole("PAN", "name", F("name", status: "INVALID_FORMAT", band: "LOW")));
        Assert.False(Sole("PAN", "name", F("name", band: "LOW", reconciliation: "CONFLICT")));
        Assert.False(Sole("PAN", "name", F("name", null, "MISSING")));
        Assert.False(Sole("PASSPORT", "sex", F("sex", "X", band: "LOW"))); // doubtful and outside its rule
        Assert.False(Sole("PASSPORT", "nationality", F("nationality", "FRENCH", band: "LOW")));
        Assert.False(Sole("PASSPORT", "address", F("address", "123", band: "LOW")));
        var mock = Reading("PAN", F("name", band: "LOW"));
        mock.IsMock = true;
        Assert.False(Field(Judge("PAN", mock), "name").CertaintyOnly);
    }
}
