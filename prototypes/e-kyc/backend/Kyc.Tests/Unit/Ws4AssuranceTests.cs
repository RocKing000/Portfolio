using Kyc.API.Contracts.V1;
using Kyc.API.Services.Assurance;
using Kyc.API.Services.Workflow;

namespace Kyc.Tests.Unit;

/// <summary>Assurance routes and their fail-closed aggregation. The "passed" results here are made up to probe the logic.</summary>
public class Ws4AssuranceTests
{
    private const string Key = "DOC";
    private static readonly ProviderRef TestProvider = new() { Provider = "ws4-unit-test", Simulated = false };

    public static TheoryData<DocumentKind> Kinds => new(Enum.GetValues<DocumentKind>());

    public static TheoryData<DocumentKind, PageKey> DocumentPages()
    {
        var data = new TheoryData<DocumentKind, PageKey>();
        foreach (var kind in Enum.GetValues<DocumentKind>())
            foreach (var page in AssuranceRoutes.For(kind).Pages.Keys) data.Add(kind, page);
        return data;
    }

    /// <summary>An approval that exists only inside these tests, to prove that the refusals below are not vacuous.</summary>
    private static ApprovedDocumentRoutes TestOnly(DocumentKind kind) =>
        new(new HashSet<string> { AssuranceRoutes.For(kind).ApprovalId });

    private static List<PageAssessment> AllPassed(DocumentKind kind) => AssuranceRoutes.For(kind).Pages.Keys
        .SelectMany(p => AssuranceRoutes.Current(Key, kind, p, ["e1"]))
        .Where(a => a.Outcome != CheckOutcome.NOT_APPLICABLE)
        .Select(a => a with { Outcome = CheckOutcome.PASSED, ReasonCategory = null, ProviderRef = TestProvider })
        .ToList();

    private static LayerDefinition Definition(PageAssessment a) =>
        AssuranceRoutes.For(a.DocumentKind).Pages[a.PageKey].Single(l => l.Layer == a.Layer);

    private static CheckOutcome Outcome(DocumentKind kind, IReadOnlyCollection<PageAssessment> pages, ApprovedDocumentRoutes approved) =>
        AuthenticityAggregator.Aggregate(Key, kind, pages, approved).Outcome;

    [Fact]
    public void Every_document_has_a_route_with_its_pages()
    {
        foreach (var kind in Enum.GetValues<DocumentKind>())
        {
            var route = AssuranceRoutes.For(kind);
            PageKey[] expected = kind == DocumentKind.PASSPORT ? [PageKey.INFO_PAGE, PageKey.ADDRESS_PAGE] : [PageKey.FRONT, PageKey.BACK];
            Assert.Equal(expected, route.Pages.Keys);
            Assert.False(string.IsNullOrWhiteSpace(route.RouteId));
            Assert.Equal(AssuranceRoutes.DraftVersion, route.Version);
            // The pages the gate fixes for a type are mandatory on its route.
            Assert.All(DocumentAssurance.FixedPages(kind.ToString()), side => Assert.Contains(Enum.Parse<PageKey>(side), route.MandatoryPages));
            // Something anchored at the issuer is always mandatory: reading and consistency can never be enough.
            Assert.Contains(route.MandatoryPages.SelectMany(p => route.Pages[p]),
                l => l.Mandatory && l.Layer is AssuranceLayer.CRYPTOGRAPHIC or AssuranceLayer.ISSUER_OFFLINE);
        }
    }

    [Theory]
    [MemberData(nameof(DocumentPages))]
    public void No_page_of_any_document_can_be_passed_today(DocumentKind kind, PageKey page)
    {
        var current = AssuranceRoutes.Current(Key, kind, page, ["e1"]);
        Assert.Equal(Enum.GetValues<AssuranceLayer>(), current.Select(a => a.Layer));
        Assert.All(current, a =>
        {
            Assert.Contains(a.Outcome, new[] { CheckOutcome.UNSUPPORTED, CheckOutcome.UNAVAILABLE, CheckOutcome.NOT_APPLICABLE });
            Assert.False(string.IsNullOrWhiteSpace(a.Explanation));
        });

        Assert.NotEqual(CheckOutcome.PASSED, Outcome(kind, current.ToList(), ApprovedDocumentRoutes.None));
        var gate = AuthenticityAggregator.ForGate(Key, kind, current.ToList(), ApprovedDocumentRoutes.None, [page]);
        Assert.NotEqual(AssessmentStatus.PASS, gate.Single(g => g.SideKey == page.ToString()).Status);
        // Not even a claimed pass of every layer counts while the route is unapproved.
        var claimed = AuthenticityAggregator.ForGate(Key, kind, AllPassed(kind), ApprovedDocumentRoutes.None, [page]);
        Assert.All(claimed, g => Assert.Equal(AssessmentStatus.UNSUPPORTED, g.Status));
        Assert.Contains(DocumentAssurance.NoApprovedRoute,
            DocumentAssurance.Blockers([new(Key, kind.ToString(), page.ToString())], claimed, ApprovedDocumentRoutes.None));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Passed_needs_every_mandatory_layer_on_an_approved_route(DocumentKind kind)
    {
        var passed = AllPassed(kind);
        Assert.Equal(CheckOutcome.PASSED, Outcome(kind, passed, TestOnly(kind)));
        Assert.Equal(CheckOutcome.UNSUPPORTED, Outcome(kind, passed, ApprovedDocumentRoutes.None));
        var required = AssuranceRoutes.For(kind).MandatoryPages.Select(p => new RequiredPage(Key, kind.ToString(), p.ToString())).ToList();
        Assert.Empty(DocumentAssurance.Blockers(required, AuthenticityAggregator.ForGate(Key, kind, passed, TestOnly(kind)), TestOnly(kind)));
        // An approval of another version of the route approves nothing.
        var older = new ApprovedDocumentRoutes(new HashSet<string> { AssuranceRoutes.For(kind).RouteId + "@0.0" });
        Assert.Equal(CheckOutcome.UNSUPPORTED, Outcome(kind, passed, older));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void One_bad_mandatory_layer_is_enough(DocumentKind kind)
    {
        var passed = AllPassed(kind);
        var route = AssuranceRoutes.For(kind);
        foreach (var target in passed.Where(a => route.MandatoryPages.Contains(a.PageKey) && Definition(a).Mandatory))
        {
            CheckOutcome With(PageAssessment replacement) =>
                Outcome(kind, passed.Select(a => a == target ? replacement : a).ToList(), TestOnly(kind));

            Assert.Equal(CheckOutcome.UNAVAILABLE, Outcome(kind, passed.Where(a => a != target).ToList(), TestOnly(kind)));
            Assert.Equal(CheckOutcome.FAILED, With(target with { Outcome = CheckOutcome.FAILED }));
            Assert.Equal(CheckOutcome.SIMULATED, With(target with { Outcome = CheckOutcome.SIMULATED }));
            Assert.Equal(CheckOutcome.SIMULATED, With(target with { ProviderRef = TestProvider with { Simulated = true } }));
            Assert.Equal(CheckOutcome.UNAVAILABLE, With(target with { Outcome = CheckOutcome.UNAVAILABLE }));
            Assert.Equal(CheckOutcome.UNSUPPORTED, With(target with { Outcome = CheckOutcome.UNSUPPORTED }));
            Assert.Equal(CheckOutcome.INCONCLUSIVE, With(target with { Outcome = CheckOutcome.INCONCLUSIVE }));
            Assert.Equal(CheckOutcome.INCONCLUSIVE, With(target with { Outcome = CheckOutcome.NOT_APPLICABLE }));
            Assert.Equal(CheckOutcome.INCONCLUSIVE, With(target with { ProviderRef = null }));
            Assert.Equal(CheckOutcome.INCONCLUSIVE, With(target with { RouteVersion = "0.0" }));
            Assert.Equal(CheckOutcome.INCONCLUSIVE, With(target with { RouteId = "other" }));
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Reading_and_consistency_alone_never_pass(DocumentKind kind)
    {
        // OCR (which is where MRZ reading happens), capture quality and cross-document agreement, alone and together.
        AssuranceLayer[] weak = [AssuranceLayer.CAPTURE_QUALITY, AssuranceLayer.OCR_EXTRACTION, AssuranceLayer.CROSS_DOCUMENT];
        var passed = AllPassed(kind);
        foreach (var subset in weak.Select(l => new[] { l }).Append(weak))
            Assert.NotEqual(CheckOutcome.PASSED, Outcome(kind, passed.Where(a => subset.Contains(a.Layer)).ToList(), TestOnly(kind)));
        // Nor do all the others together without the issuer-anchored layer.
        var unanchored = passed.Where(a => a.Layer is not (AssuranceLayer.CRYPTOGRAPHIC or AssuranceLayer.ISSUER_OFFLINE)).ToList();
        Assert.NotEqual(CheckOutcome.PASSED, Outcome(kind, unanchored, TestOnly(kind)));
    }

    [Fact]
    public void An_optional_layer_can_fail_a_document_but_is_not_needed_to_pass_it()
    {
        var passed = AllPassed(DocumentKind.PAN);
        var cross = passed.First(a => a.Layer == AssuranceLayer.CROSS_DOCUMENT);
        Assert.Equal(CheckOutcome.PASSED,
            Outcome(DocumentKind.PAN, passed.Where(a => a.Layer != AssuranceLayer.CROSS_DOCUMENT).ToList(), TestOnly(DocumentKind.PAN)));
        Assert.Equal(CheckOutcome.FAILED, Outcome(DocumentKind.PAN,
            passed.Select(a => a == cross ? a with { Outcome = CheckOutcome.FAILED } : a).ToList(), TestOnly(DocumentKind.PAN)));
    }

    [Fact]
    public void Another_page_or_another_requirement_does_not_count()
    {
        var approved = TestOnly(DocumentKind.PAN);
        var frontOnly = AllPassed(DocumentKind.PAN).Where(a => a.PageKey == PageKey.FRONT).ToList();
        Assert.Equal(CheckOutcome.PASSED, Outcome(DocumentKind.PAN, frontOnly, approved));
        // A back that the case holds must be assessed too.
        Assert.Equal(CheckOutcome.UNAVAILABLE,
            AuthenticityAggregator.Aggregate(Key, DocumentKind.PAN, frontOnly, approved, [PageKey.BACK]).Outcome);
        Assert.Equal(CheckOutcome.UNSUPPORTED,
            AuthenticityAggregator.Aggregate(Key, DocumentKind.PAN, frontOnly, approved, [PageKey.SINGLE]).Outcome);
        Assert.Equal(CheckOutcome.UNAVAILABLE, AuthenticityAggregator.Aggregate("OTHER", DocumentKind.PAN, frontOnly, approved).Outcome);
        var aadhaarFront = AllPassed(DocumentKind.AADHAAR).Where(a => a.PageKey == PageKey.FRONT).ToList();
        Assert.Equal(CheckOutcome.UNAVAILABLE, Outcome(DocumentKind.AADHAAR, aadhaarFront, TestOnly(DocumentKind.AADHAAR)));
    }

    [Theory]
    [InlineData(AssuranceLayer.CRYPTOGRAPHIC)]
    [InlineData(AssuranceLayer.ISSUER_OFFLINE)]
    public async Task Origin_verification_is_unsupported(AssuranceLayer layer)
    {
        foreach (var kind in Enum.GetValues<DocumentKind>())
        {
            var result = await new UnsupportedOriginVerifier().VerifyAsync(new(Key, kind, PageKey.FRONT, ["e1"]), layer, default);
            Assert.Equal((CheckOutcome.UNSUPPORTED, layer), (result.Outcome, result.Layer));
            Assert.Null(result.ProviderRef);
        }
    }

    [Fact]
    public async Task Origin_verification_refuses_other_layers() =>
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new UnsupportedOriginVerifier()
            .VerifyAsync(new(Key, DocumentKind.PAN, PageKey.FRONT, []), AssuranceLayer.OCR_EXTRACTION, default));
}
