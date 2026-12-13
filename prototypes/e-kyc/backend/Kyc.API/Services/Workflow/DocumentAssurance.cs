using Kyc.API.Entities;

namespace Kyc.API.Services.Workflow;

/// <summary>
/// The document-specific high-assurance routes a person has reviewed and approved. Part of the code on purpose, never a
/// setting. The list is empty: no route exists, so no document can pass and no case can be approved automatically.
/// An empty list blocks; it never means "nothing needs checking".
/// </summary>
public sealed record ApprovedDocumentRoutes(IReadOnlySet<string> Ids)
{
    public static readonly ApprovedDocumentRoutes None = new(new HashSet<string>());
}

public enum AssessmentStatus { PASS, FAIL, INCONCLUSIVE, UNAVAILABLE, UNSUPPORTED, SIMULATED, SKIPPED }

/// <summary>One page of one document that the case must prove.</summary>
public sealed record RequiredPage(string RequirementKey, string DocumentType, string SideKey);

/// <summary>The result of one route over one page. Nothing produces these yet.</summary>
public sealed record DocumentAssessment(string RequirementKey, string SideKey, string RouteId, AssessmentStatus Status);

public static class DocumentAssurance
{
    public const string NoApprovedRoute = "NO_APPROVED_DOCUMENT_ROUTE", NoMandatoryDocuments = "NO_MANDATORY_DOCUMENTS",
        AssessmentMissing = "DOCUMENT_ASSESSMENT_MISSING", RouteNotApproved = "DOCUMENT_ROUTE_NOT_APPROVED",
        AssessmentPrefix = "DOCUMENT_ASSESSMENT_";

    /// <summary>Every required page needs its own explicit PASS from an approved route; anything else is a blocker.</summary>
    public static IReadOnlyList<string> Blockers(IReadOnlyCollection<RequiredPage> required,
        IReadOnlyCollection<DocumentAssessment> assessments, ApprovedDocumentRoutes approved)
    {
        var blockers = new HashSet<string>();
        if (approved.Ids.Count == 0) blockers.Add(NoApprovedRoute);
        if (required.Count == 0) blockers.Add(NoMandatoryDocuments);
        foreach (var page in required)
        {
            var found = assessments.Where(a => a.RequirementKey == page.RequirementKey && a.SideKey == page.SideKey).ToList();
            if (found.Count == 0) blockers.Add(AssessmentMissing);
            foreach (var a in found)
            {
                if (!approved.Ids.Contains(a.RouteId)) blockers.Add(RouteNotApproved);
                if (a.Status != AssessmentStatus.PASS) blockers.Add(AssessmentPrefix + a.Status);
            }
        }
        return blockers.ToList();
    }

    /// <summary>Pages a document type needs whatever the (possibly older) session snapshot says.</summary>
    public static IReadOnlyList<string> FixedPages(string? documentType) => documentType switch
    {
        "AADHAAR" => ["FRONT", "BACK"],
        "PASSPORT" => ["INFO_PAGE", "ADDRESS_PAGE"],
        _ => [],
    };

    /// <summary>
    /// Why a reading must be seen by a person whatever the processing service recommended. Applied to the requirement
    /// decision, so that none of these is ever counted as a satisfied document.
    /// </summary>
    public static IEnumerable<string> ReviewReasons(DocumentOcrResult reading)
    {
        if (reading.IsMock) yield return "SIMULATED_READING";
        if (reading.DocumentType == "AADHAAR" && reading.BackEvidenceId is null) yield return "AADHAAR_BACK_NOT_CAPTURED";
        if (reading.DocumentType == "PASSPORT")
        {
            if (reading.BackEvidenceId is null) yield return "ADDRESS_PAGE_NOT_CAPTURED";
            // Failed, unread and absent check digits are all "not validated". Valid ones prove nothing about authenticity.
            if (reading.Fields.FirstOrDefault(f => f.FieldName == "mrzStatus")?.DisplayValue != "CHECK_DIGITS_VALID")
                yield return "MRZ_NOT_VALIDATED";
        }
    }
}
