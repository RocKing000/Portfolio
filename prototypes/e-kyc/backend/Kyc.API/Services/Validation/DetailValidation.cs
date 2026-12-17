using System.Globalization;
using Kyc.API.Entities;
using Kyc.API.Services.Assessments;
using Kyc.API.Services.Ocr;

namespace Kyc.API.Services.Validation;

public enum DetailOutcome { VALID, INVALID, MISSING, UNCERTAIN, NOT_APPLICABLE }

/// <summary>One field of one document. The value itself stays with the reading, where the privacy rules apply to it.</summary>
public sealed record FieldValidation(string Field, string Label, bool Mandatory, DetailOutcome Outcome, string Reason,
    // The value passes every rule for it and only the confidence of the reading is in doubt.
    bool CertaintyOnly = false);

/// <summary>A defined rule over several fields (or several sources of one). Every rule reported here is mandatory.</summary>
public sealed record RelationshipValidation(string Rule, IReadOnlyList<string> Fields, DetailOutcome Outcome, string Reason);

/// <summary>One mandatory field or check that did not pass. <c>Subject</c> is the field name, rule id or document type.</summary>
public sealed record DetailFinding(string Code, string RequirementKey, string Subject, string Label, DetailOutcome Outcome, string Reason,
    bool CertaintyOnly = false);

public sealed record DocumentDetails(string RequirementKey, string? DocumentType, string Ruleset, Guid? ReadingId,
    IReadOnlyList<FieldValidation> Fields, IReadOnlyList<RelationshipValidation> Checks);

/// <summary>
/// Whether the details read from a document satisfy what the workflow requires of it. It says nothing about whether the
/// document is genuine. Computed from the reading of the pages the case holds now and never stored, so a replaced, deleted
/// or late reading cannot leave a result behind. Fail-closed: anything not positively established is not VALID.
///
/// Which fields are mandatory: those the requirement's OCR profile marks required in the field registry, plus the
/// requirement's own list. Format and checksum rules are applied by the processing service where the value is read (this
/// service only ever sees identifiers masked); they are consumed here, not repeated.
/// </summary>
public static class DetailValidation
{
    public const string RulesVersion = "detail-rules/2";
    public static string Ruleset => $"{RulesVersion}+{OcrRegistry.Version}";

    public const string FieldPrefix = "DETAILS_FIELD_", CheckPrefix = "DETAILS_CHECK_", RulesetUnavailable = "DETAILS_RULESET_UNAVAILABLE";

    private static readonly DetailOutcome[] Blocking = [DetailOutcome.INVALID, DetailOutcome.MISSING, DetailOutcome.UNCERTAIN];

    /// <summary>The mandatory documents of the case. A session without requirements defines none (the gate already refuses it).</summary>
    public static IReadOnlyList<DocumentDetails> For(CaseFacts facts, DateOnly today)
    {
        if (facts.Snapshot.Requirements is not { } requirements) return [];
        return facts.Documents.Where(d => d.Mandatory).Select(d =>
        {
            var requirement = requirements.Single(r => r.Key == d.Key);
            var r = d.Reading;
            // Only the current reading of images that still exist counts.
            if (r is not null && (!r.IsCurrent || !facts.HeldEvidence.Contains(r.FrontEvidenceId.ToString())
                || (r.BackEvidenceId is { } back && !facts.HeldEvidence.Contains(back.ToString()))))
                r = null;
            return Evaluate(d.Key, d.Kind?.ToString(), requirement.RequiredFields, requirement.MinOcrConfidence, r, today);
        }).ToList();
    }

    public static IReadOnlyList<string> Blockers(IReadOnlyList<DocumentDetails> documents) =>
        Findings(documents).Select(f => f.Code).Distinct().ToList();

    /// <summary>Each field and check behind the blockers, so that a person can be told, and asked about, exactly which.</summary>
    public static IReadOnlyList<DetailFinding> Findings(IReadOnlyList<DocumentDetails> documents)
    {
        var findings = new List<DetailFinding>();
        foreach (var d in documents)
        {
            if (d.DocumentType is null || !OcrRegistry.Documents.ContainsKey(d.DocumentType))
                findings.Add(new(RulesetUnavailable, d.RequirementKey, d.DocumentType ?? "UNKNOWN", "Document type",
                    DetailOutcome.UNCERTAIN, "RULESET_NOT_AVAILABLE"));
            findings.AddRange(d.Fields.Where(f => f.Mandatory && Blocking.Contains(f.Outcome))
                .Select(f => new DetailFinding(FieldPrefix + f.Outcome, d.RequirementKey, f.Field, f.Label, f.Outcome, f.Reason, f.CertaintyOnly)));
            findings.AddRange(d.Checks.Where(c => Blocking.Contains(c.Outcome))
                .Select(c => new DetailFinding(CheckPrefix + c.Outcome, d.RequirementKey, c.Rule, c.Rule, c.Outcome, c.Reason)));
        }
        return findings;
    }

    public static DocumentDetails Evaluate(string requirementKey, string? documentType, IReadOnlyList<string> configured,
        decimal? minConfidence, DocumentOcrResult? reading, DateOnly today)
    {
        OcrRegistry.Document? profile = null;
        if (documentType is not null) OcrRegistry.Documents.TryGetValue(documentType, out profile);
        // Why the whole reading cannot be relied on, if it cannot.
        var unusable = profile is null ? "RULESET_NOT_AVAILABLE"
            : reading is null ? "DOCUMENT_NOT_READ"
            : reading.IsMock ? "SIMULATED_READING"
            : reading.DocumentType != documentType ? "DOCUMENT_TYPE_MISMATCH"
            : reading.RegistryVersion != OcrRegistry.Version ? "RULESET_VERSION_MISMATCH"
            : null;

        var fields = new List<FieldValidation>();
        foreach (var spec in profile?.Fields.Where(f => !f.Derived) ?? [])
        {
            var mandatory = spec.Required || configured.Contains(spec.Name);
            var read = unusable is null ? reading!.Fields.FirstOrDefault(f => f.FieldName == spec.Name) : null;
            var (outcome, reason) = unusable is not null ? (DetailOutcome.UNCERTAIN, unusable)
                : Judge(documentType!, spec, read, minConfidence);
            // Confidence is judged before the passport rules: a doubtful value that also breaks its rule is not merely doubtful.
            var rule = documentType == "PASSPORT" && read?.DisplayValue is { } value ? PassportRule(spec.Name, value) : null;
            var certaintyOnly = reason is "LOW_CONFIDENCE" or "BELOW_WORKFLOW_CONFIDENCE"
                && (rule is (DetailOutcome.VALID, _) || (rule is null && spec.Validator != "present"));
            fields.Add(new(spec.Name, spec.Label, mandatory, outcome, reason, certaintyOnly));
        }
        // A field the workflow requires that this kind of document does not have: the definition is wrong, so nothing passes on it.
        fields.AddRange(configured.Where(n => fields.All(f => f.Field != n))
            .Select(n => new FieldValidation(n, n, true, DetailOutcome.UNCERTAIN, "FIELD_NOT_IN_PROFILE")));

        var checks = new List<RelationshipValidation>();
        if (profile is not null)
        {
            foreach (var group in profile.Fields.Where(f => f.RequiredGroup is not null).GroupBy(f => f.RequiredGroup!))
            {
                var names = group.Select(f => f.Name).ToList();
                var members = fields.Where(f => names.Contains(f.Field)).ToList();
                var supplied = members.Any(f => f.Outcome == DetailOutcome.VALID);
                // One of the alternatives is enough; an absent one is then not asked for. A doubtful or wrong one still counts.
                if (supplied)
                    foreach (var absent in members.Where(f => f.Outcome == DetailOutcome.MISSING))
                        fields[fields.IndexOf(absent)] = absent with { Outcome = DetailOutcome.NOT_APPLICABLE, Reason = "ALTERNATIVE_SUPPLIED" };
                var (outcome, reason) = unusable is not null ? (DetailOutcome.UNCERTAIN, unusable)
                    : members.Any(f => f.Outcome == DetailOutcome.INVALID) ? (DetailOutcome.INVALID, "ALTERNATIVE_INVALID")
                    : supplied ? (DetailOutcome.VALID, "ONE_OF_SATISFIED")
                    : members.All(f => f.Outcome == DetailOutcome.MISSING) ? (DetailOutcome.MISSING, "NONE_OF_ALTERNATIVES_READ")
                    : (DetailOutcome.UNCERTAIN, "NO_ALTERNATIVE_ESTABLISHED");
                checks.Add(new($"ONE_OF_{group.Key.ToUpperInvariant()}", names, outcome, reason));
            }
            if (documentType == "PASSPORT")
            {
                checks.AddRange(PassportChecks(reading, unusable));
                checks.AddRange(PassportDateChecks(reading, unusable, fields, today));
            }
            // Reported only when detected: its absence does not show that the two sides carry the same number.
            if (documentType == "AADHAAR" && unusable is null && reading!.ReviewReasonsJson?.Contains("\"IDENTIFIER_SIDE_MISMATCH\"") == true)
                checks.Add(new("IDENTIFIER_SAME_ON_BOTH_SIDES", [profile.PrimaryIdentifier], DetailOutcome.INVALID, "SIDES_DIFFER"));
        }
        return new(requirementKey, documentType, Ruleset, reading?.Id, fields, checks);
    }

    private static (DetailOutcome, string) Judge(string documentType, OcrRegistry.Field spec, DocumentOcrField? f, decimal? minConfidence)
    {
        if (f is null) return (DetailOutcome.MISSING, "NOT_EXTRACTED");
        if (f.Reconciliation == "CONFLICT") return (DetailOutcome.INVALID, "SOURCES_CONFLICT");
        if (f.Reconciliation == "UNRESOLVED") return (DetailOutcome.UNCERTAIN, "SOURCES_UNRESOLVED");
        if (string.IsNullOrWhiteSpace(f.DisplayValue))
            return f.FieldStatus == "AMBIGUOUS" ? (DetailOutcome.UNCERTAIN, "VALUE_AMBIGUOUS") : (DetailOutcome.MISSING, "NOT_EXTRACTED");
        var passport = documentType == "PASSPORT";
        // Whether a passport has expired is a separate check on this date (below), against this service's own clock.
        var status = passport && spec.Name == "dateOfExpiry" && f.ValidationCode == "DOCUMENT_EXPIRED" ? "VALID" : f.ValidationStatus;
        switch (status)
        {
            case "VALID": break;
            case "INVALID_FORMAT" or "CHECKSUM_FAILED": return (DetailOutcome.INVALID, f.ValidationCode ?? f.ValidationStatus);
            case "MISSING" or "NOT_APPLICABLE": return (DetailOutcome.MISSING, "NOT_EXTRACTED");
            default: return (DetailOutcome.UNCERTAIN, f.ValidationCode ?? "NOT_ESTABLISHED");
        }
        if (f.FieldStatus is "AMBIGUOUS" or "UNAVAILABLE" || f.Band != "HIGH") return (DetailOutcome.UNCERTAIN, "LOW_CONFIDENCE");
        if (minConfidence is { } min && Math.Min(f.OcrConfidence, f.ExtractionConfidence) < min)
            return (DetailOutcome.UNCERTAIN, "BELOW_WORKFLOW_CONFIDENCE");
        if (passport && PassportRule(spec.Name, f.DisplayValue) is { } own) return own;
        // "present" means the registry defines no rule for the content; having a value is not the same as its being valid.
        return spec.Validator == "present" ? (DetailOutcome.UNCERTAIN, "RULE_NOT_CONFIGURED") : (DetailOutcome.VALID, "RULE_PASSED");
    }

    /// <summary>
    /// Passport content rules (docs/passport/PASSPORT_DETAIL_RULES.md). Comparison only: the value read is never changed.
    /// Nationality: the one mapping the project documents. Sex: the letters of the passport field table. Address: it must
    /// contain text; no part of an address is demanded and nothing says it is correct.
    /// </summary>
    private static (DetailOutcome, string)? PassportRule(string field, string value)
    {
        var v = value.Trim().ToUpperInvariant();
        return field switch
        {
            "nationality" => v is "INDIAN" or "IND" ? (DetailOutcome.VALID, "RULE_PASSED") : (DetailOutcome.UNCERTAIN, "NATIONALITY_UNSUPPORTED"),
            "sex" => v switch
            {
                "M" or "F" or "T" => (DetailOutcome.VALID, "RULE_PASSED"),
                // Written by the older extractor for "unspecified"; the field table has no such letter.
                "X" => (DetailOutcome.UNCERTAIN, "SEX_UNSUPPORTED"),
                _ => (DetailOutcome.INVALID, "SEX_NOT_IN_SPECIFICATION"),
            },
            "address" => v.Any(char.IsLetter) ? (DetailOutcome.VALID, "ADDRESS_TEXT_READ") : (DetailOutcome.INVALID, "ADDRESS_NO_TEXT"),
            "dateOfBirth" or "dateOfExpiry" => Date(value) is null ? (DetailOutcome.INVALID, "DATE_NOT_VALID") : null,
            _ => null,
        };
    }

    private static DateOnly? Date(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    private static IEnumerable<RelationshipValidation> PassportDateChecks(DocumentOcrResult? reading, string? unusable,
        IReadOnlyList<FieldValidation> fields, DateOnly today)
    {
        // A date is compared only when its own field passed.
        (DateOnly? Value, DetailOutcome Outcome) Read(string name)
        {
            var outcome = fields.First(f => f.Field == name).Outcome;
            return (outcome == DetailOutcome.VALID ? Date(reading!.Fields.First(f => f.FieldName == name).DisplayValue) : null, outcome);
        }
        (DetailOutcome, string) NotCompared(params DetailOutcome[] inputs) => unusable is not null ? (DetailOutcome.UNCERTAIN, unusable)
            : inputs.Contains(DetailOutcome.MISSING) ? (DetailOutcome.MISSING, "DATE_MISSING")
            : (DetailOutcome.UNCERTAIN, "DATES_NOT_ESTABLISHED");

        var birth = Read("dateOfBirth");
        var expiry = Read("dateOfExpiry");

        // Valid through the expiry date itself. An expired passport goes to a person; it is not rejected automatically.
        var (outcome, reason) = expiry.Value is not { } until ? NotCompared(expiry.Outcome)
            : until < today ? (DetailOutcome.UNCERTAIN, "DOCUMENT_EXPIRED")
            : (DetailOutcome.VALID, "NOT_EXPIRED");
        yield return new("PASSPORT_NOT_EXPIRED", ["dateOfExpiry"], outcome, reason);

        (outcome, reason) = birth.Value is not { } born || expiry.Value is not { } end ? NotCompared(birth.Outcome, expiry.Outcome)
            : born < end ? (DetailOutcome.VALID, "BIRTH_BEFORE_EXPIRY")
            : (DetailOutcome.INVALID, "BIRTH_NOT_BEFORE_EXPIRY");
        yield return new("PASSPORT_BIRTH_BEFORE_EXPIRY", ["dateOfBirth", "dateOfExpiry"], outcome, reason);
    }

    private static IEnumerable<RelationshipValidation> PassportChecks(DocumentOcrResult? reading, string? unusable)
    {
        var mrz = reading?.Fields.FirstOrDefault(f => f.FieldName == "mrzStatus")?.DisplayValue;
        var (outcome, reason) = unusable is not null ? (DetailOutcome.UNCERTAIN, unusable) : mrz switch
        {
            "CHECK_DIGITS_VALID" => (DetailOutcome.VALID, "CHECK_DIGITS_VALID"),
            "CHECK_DIGITS_FAILED" => (DetailOutcome.INVALID, "CHECK_DIGITS_FAILED"),
            null => (DetailOutcome.MISSING, "MRZ_NOT_READ"),
            _ => (DetailOutcome.UNCERTAIN, "MRZ_NOT_ESTABLISHED"),
        };
        yield return new("MRZ_CHECK_DIGITS", ["mrzStatus"], outcome, reason);

        var compared = reading?.Fields.Where(f => f.Reconciliation is not null).ToList() ?? [];
        (outcome, reason) = unusable is not null ? (DetailOutcome.UNCERTAIN, unusable)
            : compared.Any(f => f.Reconciliation == "CONFLICT") ? (DetailOutcome.INVALID, "SOURCES_CONFLICT")
            : compared.Any(f => f.Reconciliation == "UNRESOLVED") ? (DetailOutcome.UNCERTAIN, "SOURCES_UNRESOLVED")
            : compared.Count == 0 ? (DetailOutcome.UNCERTAIN, "SOURCES_NOT_COMPARED")
            // One usable source is kept (owner decision): there is then nothing to compare, which is not agreement.
            : compared.Any(f => f.Reconciliation != "AGREEMENT") ? (DetailOutcome.NOT_APPLICABLE, "SINGLE_SOURCE")
            : (DetailOutcome.VALID, "SOURCES_AGREE");
        yield return new("PRINTED_AND_MACHINE_READABLE_AGREE", compared.Select(f => f.FieldName).ToList(), outcome, reason);
    }

    /// <summary>Plain words for a reason code. Format codes from the processing service are explained by their outcome.</summary>
    public static string Explain(DetailOutcome outcome, string reason) => reason switch
    {
        "RULE_PASSED" => "The value passed the rule defined for this field. It has not been verified with the issuer.",
        "ADDRESS_TEXT_READ" => "Address text was read. Whether the address is correct has not been checked.",
        "NATIONALITY_UNSUPPORTED" => "This nationality is not one the rules cover.",
        "SEX_UNSUPPORTED" => "This entry is not one the rules cover.",
        "SEX_NOT_IN_SPECIFICATION" => "The value is not one a passport uses for this field.",
        "ADDRESS_NO_TEXT" => "What was read contains no address text.",
        "DATE_NOT_VALID" => "The value is not a real date.",
        "NOT_EXPIRED" => "The expiry date has not passed. It has not been verified with the issuer.",
        "BIRTH_BEFORE_EXPIRY" => "The birth date is before the expiry date.",
        "BIRTH_NOT_BEFORE_EXPIRY" => "The birth date is not before the expiry date.",
        "DATE_MISSING" => "A date needed for this check was not read.",
        "DATES_NOT_ESTABLISHED" => "A date needed for this check could not be established.",
        "RULE_NOT_CONFIGURED" => "A value was read, but no rule for what it may contain has been defined.",
        "NOT_EXTRACTED" => "The value was not read from the document.",
        "LOW_CONFIDENCE" or "VALUE_AMBIGUOUS" => "The value could not be read with enough certainty.",
        "BELOW_WORKFLOW_CONFIDENCE" => "The reading is less certain than this workflow requires.",
        "SOURCES_CONFLICT" => "Two places on the document give different values.",
        "SOURCES_UNRESOLVED" => "Two places on the document could not be compared reliably.",
        "SOURCES_NOT_COMPARED" => "The printed and machine-readable values were not compared.",
        "SOURCES_AGREE" => "The printed and machine-readable values agree.",
        "SINGLE_SOURCE" => "Only one source could be read for at least one value, so agreement was not checked.",
        "ALTERNATIVE_SUPPLIED" => "Not asked for, because an accepted alternative was read.",
        "ONE_OF_SATISFIED" => "At least one of the accepted alternatives was read.",
        "ALTERNATIVE_INVALID" => "One of the alternative values is not valid.",
        "NONE_OF_ALTERNATIVES_READ" or "NO_ALTERNATIVE_ESTABLISHED" => "None of the accepted alternatives was established.",
        "CHECK_DIGITS_VALID" => "The machine-readable check digits are correct.",
        "CHECK_DIGITS_FAILED" => "The machine-readable check digits are wrong.",
        "MRZ_NOT_READ" or "MRZ_NOT_ESTABLISHED" => "The machine-readable zone was not established.",
        "SIDES_DIFFER" => "The two sides carry different identification numbers.",
        "DOCUMENT_NOT_READ" => "The pages held now have not been read.",
        "SIMULATED_READING" => "The reading was simulated.",
        "DOCUMENT_TYPE_MISMATCH" => "The document read is not the one required.",
        "RULESET_NOT_AVAILABLE" or "RULESET_VERSION_MISMATCH" => "The rules in force do not match this reading.",
        "FIELD_NOT_IN_PROFILE" => "The workflow requires a field this kind of document does not have.",
        "DOCUMENT_EXPIRED" => "The document's validity date has passed.",
        _ => outcome == DetailOutcome.INVALID ? "The value does not follow the rule for this field." : "The value could not be established.",
    };
}
