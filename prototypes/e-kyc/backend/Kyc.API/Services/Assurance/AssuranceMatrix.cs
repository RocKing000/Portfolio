using System.Text;
using Kyc.API.Contracts.V1;

namespace Kyc.API.Services.Assurance;

/// <summary>One assurance layer of one document page, or one biometric or case-level question.</summary>
public sealed record AssuranceRow(
    string Area, AssessmentType Type, DocumentKind? Document, PageKey? Page, bool Mandatory, string Scope, string Dependency,
    string Capability, string Implementation, CheckOutcome WhenUnavailable, bool CanBlock, bool ExceptionPermitted, string ReviewerEvidence);

/// <summary>
/// The versioned assurance matrix (decisions D8 and D18). It says what each check is, whether it is mandatory, what the product
/// can really do, and whether a failure of it may be overridden by exception. The approval decision reads the last column, and
/// the published table is generated from this class, so the two cannot drift. Nothing in it is approved: no route, issuer,
/// provider, model or threshold.
/// </summary>
public sealed record AssuranceMatrix(IReadOnlySet<string> NonWaivableBlockers)
{
    public const string Version = "assurance-matrix/3";

    /// <summary>
    /// The product matrix. Exception eligibility is the allow list in <see cref="ExceptionEligibility"/> (AD-11); this set can only
    /// forbid more. No customer legal or compliance function has designated anything. The two controls below are absolute.
    /// </summary>
    public static readonly AssuranceMatrix Current = new(new HashSet<string>(StringComparer.Ordinal));

    /// <summary>Controls no exception can override, whatever a matrix designates in addition.</summary>
    public static readonly IReadOnlyList<(string Code, string Meaning)> Absolute =
    [
        ("LICENCE_EXPIRY_UNRESOLVED", "A driving licence that was not read, so whose expiry is not established, cannot be approved."),
        ("EVIDENCE_REQUIRED", "A decision cannot rest on images that are missing, replaced or deleted."),
    ];

    /// <summary>The codes among these that an exception may not override.</summary>
    public IReadOnlyList<string> Refused(IEnumerable<string> blockers) => blockers.Where(NonWaivableBlockers.Contains).ToList();

    /// <summary>No assessment blocker is on the AD-11 allow list (<see cref="ExceptionEligibility"/>).</summary>
    public static bool Permits(AssessmentType type) => false;

    public IReadOnlyList<AssuranceRow> Rows()
    {
        var rows = new List<AssuranceRow>();
        foreach (var kind in Enum.GetValues<DocumentKind>())
        {
            var route = AssuranceRoutes.For(kind);
            rows.Add(Row("DOCUMENT", AssessmentType.DOCUMENT_CLASSIFICATION, kind, null, true, "each supplied document",
                "approval of the method", "Recognises the type from the text read", "Implemented, not approved",
                CheckOutcome.UNAVAILABLE, "recognised type, images"));
            foreach (var (page, layers) in route.Pages)
                foreach (var layer in layers.Where(l => l.Applies && l.Layer != AssuranceLayer.CROSS_DOCUMENT))
                {
                    var (type, dependency, capability, implementation, evidence) = Describe(layer.Layer, kind);
                    rows.Add(Row("DOCUMENT", type, kind, page, layer.Mandatory && route.MandatoryPages.Contains(page),
                        route.MandatoryPages.Contains(page) ? "mandatory page" : "page assessed when supplied", dependency, capability,
                        implementation, layer.Today, evidence));
                }
        }
        rows.Add(Row("DOCUMENT", AssessmentType.CROSS_DOCUMENT, null, null, true, "cases with two or more mandatory documents",
            "customer legal and compliance approval of matching rules", "Compares names, dates of birth, gender, relative and address",
            "Implemented, not approved", CheckOutcome.UNAVAILABLE, "both values with their source documents"));

        void Biometric(AssessmentType type, bool mandatory, string scope, string dependency, string capability, string implementation,
            string evidence) => rows.Add(Row("BIOMETRIC", type, null, null, mandatory, scope, dependency, capability, implementation,
                CheckOutcome.UNAVAILABLE, evidence));
        Biometric(AssessmentType.ACTIVE_LIVENESS, true, "every case with a selfie", "an approved, validated liveness detector",
            "Head-movement challenge", "Interaction only, not proof of liveness", "challenge result, selfie");
        Biometric(AssessmentType.SPOKEN_RESPONSE, true, "every challenge attempt", "a validated speech correspondence capability",
            "A random sentence is shown to be read aloud", "Not checked; no sound is recorded", "the sentence issued");
        Biometric(AssessmentType.AUDIO_VIDEO_SYNC, false, "every challenge attempt", "a validated synchronisation capability",
            "None", "Not implemented", "none");
        Biometric(AssessmentType.PRESENTATION_ATTACK, true, "every case with a selfie", "an approved provider or model",
            "Adapter only", "Not implemented", "selfie");
        Biometric(AssessmentType.INJECTION_REPLAY, true, "every case with a selfie", "an approved detector",
            "Identical repeated frames are looked for", "Limited signal only; no detector", "signals found, selfie");
        Biometric(AssessmentType.PORTRAIT_EXTRACTION, false, "each supplied document; needed before a face comparison",
            "approval of the method and its thresholds on labelled samples", "Type-specific photograph location",
            "Implemented, not approved", "source page, status, quality codes");
        Biometric(AssessmentType.FACE_MATCH, true, "each supplied document with a portrait", "an approved model and calibrated threshold",
            "Comparison boundary only; no matcher", "Not implemented", "document images, selfie");
        return rows;
    }

    private AssuranceRow Row(string area, AssessmentType type, DocumentKind? kind, PageKey? page, bool mandatory, string scope,
        string dependency, string capability, string implementation, CheckOutcome whenUnavailable, string evidence) =>
        new(area, type, kind, page, mandatory, scope, dependency, capability, implementation, whenUnavailable,
            // A mandatory check blocks by being anything but a pass; any check blocks by failing or being simulated.
            true, Permits(type), evidence);

    private static (AssessmentType, string, string, string, string) Describe(AssuranceLayer layer, DocumentKind kind) => layer switch
    {
        AssuranceLayer.CAPTURE_QUALITY => (AssessmentType.CAPTURE_QUALITY, "approval of the method and its thresholds",
            "Image quality measurements", "Implemented, not approved", "page image"),
        AssuranceLayer.OCR_EXTRACTION => (AssessmentType.OCR_EXTRACTION, "approval of the method",
            "Local text reading", "Implemented, not approved", "fields read, page image"),
        AssuranceLayer.STRUCTURE_SECURITY_FEATURES => (AssessmentType.DOCUMENT_STRUCTURE, "issuer reference and approval",
            "None", "Not implemented", "page image"),
        AssuranceLayer.CRYPTOGRAPHIC => (AssessmentType.DOCUMENT_CRYPTOGRAPHIC, "issuer specification, keys and approval",
            kind == DocumentKind.AADHAAR ? "The code is decoded, not verified" : "None", "Not implemented", "page image"),
        AssuranceLayer.ISSUER_OFFLINE => (AssessmentType.DOCUMENT_ISSUER, "issuer access, legal basis and approval",
            "None", "Not implemented", "issuer response (none exists)"),
        _ => (AssessmentType.HUMAN_EXAMINATION, "an approved examination procedure",
            "Reviewer comment and decision", "No structured finding", "page image"),
    };

    /// <summary>The published table. A test fails when the document no longer matches it.</summary>
    public string ToMarkdown()
    {
        var text = new StringBuilder();
        text.Append("# Assurance matrix\n\n");
        text.Append($"Version `{Version}`. Generated from `backend/Kyc.API/Services/Assurance/AssuranceMatrix.cs`; do not edit by hand.\n\n");
        text.Append("Nothing here is approved: no document route, issuer, provider, model or threshold. Under owner decision AD-11 ");
        text.Append("authenticity, issuer-verification and biometric-assurance controls take no exception. Customer legal and compliance ");
        text.Append("approval of AD-11 (AD-10) is outstanding.\n\n");
        text.Append("## Absolute controls\n\n| Code | Meaning |\n|---|---|\n");
        foreach (var (code, meaning) in Absolute) text.Append($"| `{code}` | {meaning} |\n");
        foreach (var area in new[] { "DOCUMENT", "BIOMETRIC" })
        {
            text.Append($"\n## {(area == "DOCUMENT" ? "Document" : "Biometric")} assurance\n\n");
            text.Append("| Check | Document | Page | Mandatory | Scope | Depends on | Capability | State | When unavailable | Blocks | Exception | Reviewer sees | Approval |\n");
            text.Append("|---|---|---|---|---|---|---|---|---|---|---|---|---|\n");
            foreach (var r in Rows().Where(r => r.Area == area))
                text.Append($"| {r.Type} | {r.Document?.ToString() ?? "-"} | {r.Page?.ToString() ?? "-"} | {(r.Mandatory ? "yes" : "conditional")} | {r.Scope} | {r.Dependency} | {r.Capability} | {r.Implementation} | {r.WhenUnavailable} | {(r.CanBlock ? "yes" : "no")} | {(r.ExceptionPermitted ? "permitted" : "never")} | {r.ReviewerEvidence} | none |\n");
        }
        return text.ToString();
    }
}
