using Kyc.API.Contracts.V1;
using Kyc.API.Services.Assurance;

namespace Kyc.Tests.Unit;

/// <summary>The assurance route flags must say what the owner decisions say (AD-1, AD-4, AD-9). They describe requirements,
/// not capability: a mandatory layer that is unsupported today blocks automated success, which is the intended fail-closed state.</summary>
public sealed class AssuranceRouteRequirementsTests
{
    private static LayerDefinition Layer(DocumentKind kind, PageKey page, AssuranceLayer layer) =>
        AssuranceRoutes.For(kind).Pages[page].Single(l => l.Layer == layer);

    [Fact]
    public void Human_examination_is_never_a_mandatory_layer_on_any_route()
    {
        foreach (var kind in new[] { DocumentKind.AADHAAR, DocumentKind.PAN, DocumentKind.PASSPORT })
            foreach (var (_, layers) in AssuranceRoutes.For(kind).Pages)
                Assert.False(layers.Single(l => l.Layer == AssuranceLayer.HUMAN_EXAMINATION).Mandatory);
    }

    [Fact]
    public void Passport_chip_and_issuer_verification_are_mandatory_and_block_while_unsupported()
    {
        var chip = Layer(DocumentKind.PASSPORT, PageKey.INFO_PAGE, AssuranceLayer.CRYPTOGRAPHIC);
        var issuer = Layer(DocumentKind.PASSPORT, PageKey.INFO_PAGE, AssuranceLayer.ISSUER_OFFLINE);
        Assert.True(chip.Mandatory && chip.Applies);
        Assert.True(issuer.Mandatory && issuer.Applies);
        Assert.NotEqual(CheckOutcome.PASSED, chip.Today);
        Assert.NotEqual(CheckOutcome.PASSED, issuer.Today);
    }

    [Fact]
    public void Aadhaar_signed_code_and_pan_issuer_verification_are_mandatory_and_not_passed_today()
    {
        var qr = Layer(DocumentKind.AADHAAR, PageKey.BACK, AssuranceLayer.CRYPTOGRAPHIC);
        var pan = Layer(DocumentKind.PAN, PageKey.FRONT, AssuranceLayer.ISSUER_OFFLINE);
        Assert.True(qr.Mandatory);
        Assert.True(pan.Mandatory);
        Assert.NotEqual(CheckOutcome.PASSED, qr.Today);
        Assert.NotEqual(CheckOutcome.PASSED, pan.Today);
    }
}
