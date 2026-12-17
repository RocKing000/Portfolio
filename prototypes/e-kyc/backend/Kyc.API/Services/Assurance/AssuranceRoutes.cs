using Kyc.API.Contracts.V1;

namespace Kyc.API.Services.Assurance;

/// <summary>One layer of one page: whether it applies, whether it must pass, and what the product can report for it today.</summary>
public sealed record LayerDefinition(AssuranceLayer Layer, bool Applies, bool Mandatory, CheckOutcome Today,
    ReasonCategory? Reason, string Explanation);

/// <summary>The assurance route of one document type (decision D8). Changing what it requires needs a new version.</summary>
public sealed record AssuranceRoute(DocumentKind DocumentKind, string RouteId, string Version,
    IReadOnlyList<PageKey> MandatoryPages, IReadOnlyDictionary<PageKey, IReadOnlyList<LayerDefinition>> Pages)
{
    /// <summary>The id an approval names (and the gate sees), so that approving one version never approves the next.</summary>
    public string ApprovalId => $"{RouteId}@{Version}";
}

/// <summary>
/// The draft routes, one per document type. None is approved: <c>ApprovedDocumentRoutes.None</c> stays the only registration,
/// so no document can pass authenticity. No layer has an approved implementation, and each one says so.
/// </summary>
public static class AssuranceRoutes
{
    public const string DraftVersion = "0.1-draft";

    private static readonly IReadOnlyDictionary<DocumentKind, AssuranceRoute> Routes =
        Enum.GetValues<DocumentKind>().ToDictionary(k => k, Build);

    public static AssuranceRoute For(DocumentKind kind) => Routes[kind];

    /// <summary>
    /// What can honestly be recorded for a page today: every layer of its route, none of them passed. A page the route does
    /// not know gets nothing, which the aggregation treats as unsupported.
    /// </summary>
    public static IReadOnlyList<PageAssessment> Current(string requirementKey, DocumentKind kind, PageKey page,
        IReadOnlyList<string> evidenceRefs)
    {
        var route = For(kind);
        return route.Pages.TryGetValue(page, out var layers)
            ? layers.Select(l => Assessment(route, requirementKey, page, l, evidenceRefs)).ToList()
            : [];
    }

    internal static PageAssessment Assessment(AssuranceRoute route, string requirementKey, PageKey page, LayerDefinition layer,
        IReadOnlyList<string> evidenceRefs) => new()
        {
            RequirementKey = requirementKey, DocumentKind = route.DocumentKind, PageKey = page, RouteId = route.RouteId,
            RouteVersion = route.Version, Layer = layer.Layer, Outcome = layer.Today, ReasonCategory = layer.Reason,
            Explanation = layer.Explanation, EvidenceRefs = evidenceRefs,
        };

    private static AssuranceRoute Build(DocumentKind kind)
    {
        PageKey[] pages = kind == DocumentKind.PASSPORT ? [PageKey.INFO_PAGE, PageKey.ADDRESS_PAGE] : [PageKey.FRONT, PageKey.BACK];
        // Both sides of an Aadhaar and both passport pages are fixed; another card's back is assessed when it is supplied.
        PageKey[] mandatory = kind is DocumentKind.AADHAAR or DocumentKind.PASSPORT ? pages : [PageKey.FRONT];
        return new(kind, $"assurance.{kind.ToString().ToLowerInvariant()}", DraftVersion, mandatory,
            pages.ToDictionary(p => p, p => Layers(kind, p)));
    }

    private static IReadOnlyList<LayerDefinition> Layers(DocumentKind kind, PageKey page)
    {
        var primary = page == pages(kind);
        return
        [
            Unavailable(AssuranceLayer.CAPTURE_QUALITY, true,
                "Image quality and page checks exist for capture, but none is approved as an assurance check."),
            Unavailable(AssuranceLayer.OCR_EXTRACTION, true,
                "Text reading exists, but it is not approved as an assurance check. Reading text does not show authenticity."),
            Unsupported(AssuranceLayer.STRUCTURE_SECURITY_FEATURES, true, ReasonCategory.SECURITY_FEATURE,
                "No layout or security-feature check exists and no issuer reference is held."),
            Cryptographic(kind, page),
            Issuer(kind, primary),
            Unsupported(AssuranceLayer.CROSS_DOCUMENT, false, ReasonCategory.UNSUPPORTED_CASE,
                "No approved cross-document comparison exists. Agreement would not show authenticity."),
            // AD-1: a case whose every required check genuinely passes completes without human examination, so examination is
            // not a mandatory layer. It stays available to a reviewer as an exception path; it is never a shortcut to approval.
            Unavailable(AssuranceLayer.HUMAN_EXAMINATION, false,
                "No approved examination procedure exists and no structured examination finding is recorded for this page."),
        ];

        static PageKey pages(DocumentKind k) => k == DocumentKind.PASSPORT ? PageKey.INFO_PAGE : PageKey.FRONT;
    }

    // Aadhaar: the signed code is the offline route and is read from the back, where the product reads it now.
    // Other documents: no specification is held that would let a signature or chip be verified, so it cannot be required.
    private static LayerDefinition Cryptographic(DocumentKind kind, PageKey page) => (kind, page) switch
    {
        (DocumentKind.AADHAAR, PageKey.BACK) => Unsupported(AssuranceLayer.CRYPTOGRAPHIC, true, ReasonCategory.CRYPTOGRAPHIC,
            "The signature of the Aadhaar signed code is not verified. Decoding a code is not verifying it."),
        (DocumentKind.AADHAAR, _) => NotApplicable(AssuranceLayer.CRYPTOGRAPHIC, "The signed code is assessed on the back page."),
        (_, PageKey.BACK or PageKey.ADDRESS_PAGE) => NotApplicable(AssuranceLayer.CRYPTOGRAPHIC,
            "Signed data is assessed once, on the identity page."),
        // AD-4/AD-9: chip cryptographic verification is required for a passport. A camera image cannot provide it, so until a
        // suitable chip-reading path exists this layer is mandatory and unsupported, which blocks automated success.
        (DocumentKind.PASSPORT, _) => Unsupported(AssuranceLayer.CRYPTOGRAPHIC, true, ReasonCategory.CRYPTOGRAPHIC,
            "A passport chip cannot be read or verified from a camera image; no chip-reading path exists yet."),
        _ => Unsupported(AssuranceLayer.CRYPTOGRAPHIC, false, ReasonCategory.CRYPTOGRAPHIC,
            "No approved specification of signed data is held for this document."),
    };

    // Every document needs one mandatory layer anchored at the issuer: the signature for Aadhaar, the issuer for the others.
    private static LayerDefinition Issuer(DocumentKind kind, bool primary) => primary
        ? Unsupported(AssuranceLayer.ISSUER_OFFLINE, kind != DocumentKind.AADHAAR, ReasonCategory.UNSUPPORTED_CASE,
            "No issuer or offline verification is integrated or approved.")
        : NotApplicable(AssuranceLayer.ISSUER_OFFLINE, "Issuer verification is assessed once, on the identity page.");

    private static LayerDefinition Unavailable(AssuranceLayer layer, bool mandatory, string why) =>
        new(layer, true, mandatory, CheckOutcome.UNAVAILABLE, ReasonCategory.PROVIDER_UNAVAILABLE, why);

    private static LayerDefinition Unsupported(AssuranceLayer layer, bool mandatory, ReasonCategory reason, string why) =>
        new(layer, true, mandatory, CheckOutcome.UNSUPPORTED, reason, why);

    private static LayerDefinition NotApplicable(AssuranceLayer layer, string why) =>
        new(layer, false, false, CheckOutcome.NOT_APPLICABLE, null, why);
}
