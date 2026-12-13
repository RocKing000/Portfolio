using Kyc.API.Contracts.V1;

namespace Kyc.API.Services.Assurance;

/// <summary>A page whose origin is to be verified. Evidence is referred to by id; no image, number or key is passed here.</summary>
public sealed record OriginVerificationRequest(string RequirementKey, DocumentKind DocumentKind, PageKey PageKey,
    IReadOnlyList<string> EvidenceRefs);

/// <summary>
/// The boundary for the two layers that could show where a document comes from: a cryptographic signature, and the issuer or
/// its offline data. Nothing is integrated. An implementation needs an approved specification, access and legal basis
/// (decisions D8 and D9); none is assumed here.
/// </summary>
public interface IOriginVerifier
{
    // layer: CRYPTOGRAPHIC or ISSUER_OFFLINE.
    Task<PageAssessment> VerifyAsync(OriginVerificationRequest request, AssuranceLayer layer, CancellationToken ct);
}

/// <summary>The only implementation: it verifies nothing and says so.</summary>
public sealed class UnsupportedOriginVerifier : IOriginVerifier
{
    public Task<PageAssessment> VerifyAsync(OriginVerificationRequest request, AssuranceLayer layer, CancellationToken ct)
    {
        if (layer is not (AssuranceLayer.CRYPTOGRAPHIC or AssuranceLayer.ISSUER_OFFLINE))
            throw new ArgumentOutOfRangeException(nameof(layer), layer, "Not an origin verification layer.");
        var route = AssuranceRoutes.For(request.DocumentKind);
        var definition = new LayerDefinition(layer, true, false, CheckOutcome.UNSUPPORTED, ReasonCategory.UNSUPPORTED_CASE,
            layer == AssuranceLayer.CRYPTOGRAPHIC
                ? "No cryptographic verification is supported."
                : "No issuer or offline verification is supported.");
        return Task.FromResult(AssuranceRoutes.Assessment(route, request.RequirementKey, request.PageKey, definition,
            request.EvidenceRefs));
    }
}
