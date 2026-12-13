using Kyc.API.Contracts.V1;
using Kyc.API.Services.Workflow;

namespace Kyc.API.Services.Assurance;

/// <summary>
/// Turns layer results into a verdict per page and per document, fail-closed. It is not a gate: the approval gate stays in
/// <see cref="AutomatedApprovalGate"/>, which can take the result of <see cref="ForGate"/>.
/// </summary>
public static class AuthenticityAggregator
{
    // suppliedPages: pages the case holds or its workflow requires, beyond the route's mandatory pages.
    public static AuthenticityAssessment Aggregate(string requirementKey, DocumentKind kind,
        IReadOnlyCollection<PageAssessment> assessments, ApprovedDocumentRoutes approved,
        IReadOnlyCollection<PageKey>? suppliedPages = null)
    {
        var route = AssuranceRoutes.For(kind);
        var own = assessments.Where(a => a.RequirementKey == requirementKey).ToList();
        return new()
        {
            RequirementKey = requirementKey, DocumentKind = kind, RouteId = route.RouteId, RouteVersion = route.Version,
            Outcome = Worst(Pages(route, own, approved, suppliedPages).Select(p => p.Outcome)), Pages = own,
        };
    }

    /// <summary>The same verdict, one entry per page, in the shape the existing document blockers read.</summary>
    public static IReadOnlyList<DocumentAssessment> ForGate(string requirementKey, DocumentKind kind,
        IReadOnlyCollection<PageAssessment> assessments, ApprovedDocumentRoutes approved,
        IReadOnlyCollection<PageKey>? suppliedPages = null)
    {
        var route = AssuranceRoutes.For(kind);
        var own = assessments.Where(a => a.RequirementKey == requirementKey).ToList();
        return Pages(route, own, approved, suppliedPages)
            .Select(p => new DocumentAssessment(requirementKey, p.Page.ToString(), route.ApprovalId, p.Outcome switch
            {
                CheckOutcome.PASSED => AssessmentStatus.PASS,
                CheckOutcome.FAILED => AssessmentStatus.FAIL,
                CheckOutcome.SIMULATED => AssessmentStatus.SIMULATED,
                CheckOutcome.UNSUPPORTED => AssessmentStatus.UNSUPPORTED,
                CheckOutcome.UNAVAILABLE => AssessmentStatus.UNAVAILABLE,
                _ => AssessmentStatus.INCONCLUSIVE,
            })).ToList();
    }

    private static IEnumerable<(PageKey Page, CheckOutcome Outcome)> Pages(AssuranceRoute route,
        IReadOnlyCollection<PageAssessment> own, ApprovedDocumentRoutes approved, IReadOnlyCollection<PageKey>? suppliedPages) =>
        route.MandatoryPages.Union(suppliedPages ?? []).Union(own.Select(a => a.PageKey))
            .Select(page => (page, Page(route, page, own, approved)));

    private static CheckOutcome Page(AssuranceRoute route, PageKey page, IReadOnlyCollection<PageAssessment> own,
        ApprovedDocumentRoutes approved)
    {
        if (!route.Pages.TryGetValue(page, out var layers))
            return own.Any(a => a.PageKey == page && a.Outcome == CheckOutcome.FAILED) ? CheckOutcome.FAILED : CheckOutcome.UNSUPPORTED;

        var counted = new List<CheckOutcome>();
        foreach (var layer in layers)
        {
            var found = own.Where(a => a.PageKey == page && a.Layer == layer.Layer).ToList();
            if (found.Count == 0 && layer.Mandatory) counted.Add(CheckOutcome.UNAVAILABLE);
            // Of an optional layer only bad news counts: it can fail a page, never help one.
            counted.AddRange(found.Select(a => Effective(route, layer, a))
                .Where(o => layer.Mandatory || o is CheckOutcome.FAILED or CheckOutcome.SIMULATED));
        }
        var outcome = Worst(counted);
        // Whatever the layers say, a route nobody approved proves nothing.
        return outcome == CheckOutcome.PASSED && !approved.Ids.Contains(route.ApprovalId) ? CheckOutcome.UNSUPPORTED : outcome;
    }

    private static CheckOutcome Effective(AssuranceRoute route, LayerDefinition layer, PageAssessment a) => a switch
    {
        { Outcome: CheckOutcome.FAILED } => CheckOutcome.FAILED,
        { Outcome: CheckOutcome.SIMULATED } or { ProviderRef.Simulated: true } => CheckOutcome.SIMULATED,
        _ when a.DocumentKind != route.DocumentKind || a.RouteId != route.RouteId || a.RouteVersion != route.Version =>
            CheckOutcome.INCONCLUSIVE,
        // A pass with no named provider, or for a layer that does not apply here, is not evidence.
        { Outcome: CheckOutcome.PASSED } when a.ProviderRef is null || !layer.Applies => CheckOutcome.INCONCLUSIVE,
        { Outcome: CheckOutcome.NOT_APPLICABLE } => CheckOutcome.INCONCLUSIVE,
        _ => a.Outcome,
    };

    /// <summary>PASSED only when there is nothing else at all. No entries means every mandatory layer passed.</summary>
    private static CheckOutcome Worst(IEnumerable<CheckOutcome> outcomes)
    {
        var all = outcomes.ToHashSet();
        CheckOutcome[] order = [CheckOutcome.FAILED, CheckOutcome.SIMULATED, CheckOutcome.UNSUPPORTED, CheckOutcome.UNAVAILABLE];
        foreach (var o in order)
            if (all.Contains(o)) return o;
        return all.All(o => o == CheckOutcome.PASSED) ? CheckOutcome.PASSED : CheckOutcome.INCONCLUSIVE;
    }
}
