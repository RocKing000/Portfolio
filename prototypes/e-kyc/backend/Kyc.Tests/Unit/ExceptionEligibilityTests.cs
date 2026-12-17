using Kyc.API.Services.Assurance;
using Kyc.API.Services.Decisions;
using Kyc.API.Services.Validation;

namespace Kyc.Tests.Unit;

/// <summary>AD-11 as an allow list, checked against every code the gate has words for.</summary>
public sealed class ExceptionEligibilityTests
{
    private static readonly ExceptionEligibility Policy = new();
    private const string Eligible = "DETAILS_FIELD_UNCERTAIN";

    private static DetailFinding Finding(string code, bool certaintyOnly = true) =>
        new(code, "K", "name", "Name", DetailOutcome.UNCERTAIN, "LOW_CONFIDENCE", certaintyOnly);

    [Fact]
    public void Nothing_but_one_kind_of_detail_takes_an_exception()
    {
        var codes = GateBlockers.Glossary.Keys.ToList();
        // Authenticity, issuer and biometric codes in every state they can be in are among these.
        foreach (var expected in new[]
        {
            "NO_APPROVED_DOCUMENT_ROUTE", "PAD_NOT_PASSED", "FACE_MATCH_NOT_PASSED", "SELFIE_MISSING", "CHECK_NOT_PASSED",
            "DOCUMENT_NOT_VERIFIED", "SIMULATED_CHECK", "ASSESSMENT_DOCUMENT_ISSUER_UNAVAILABLE", "ASSESSMENT_DOCUMENT_CRYPTOGRAPHIC_UNSUPPORTED",
            "ASSESSMENT_PRESENTATION_ATTACK_FAILED", "ASSESSMENT_INJECTION_REPLAY_MISSING", "ASSESSMENT_ACTIVE_LIVENESS_SIMULATED",
            "ASSESSMENT_FACE_MATCH_NOT_APPROVED",
        })
            Assert.Contains(expected, codes);
        Assert.All(codes.Where(c => c != Eligible), c => Assert.False(Policy.Permits(Finding(c)), c));
        Assert.True(Policy.Permits(Finding(Eligible)));
        Assert.False(Policy.Permits(Finding(Eligible, certaintyOnly: false)));
        Assert.False(Policy.Permits(Finding("SOMETHING_NEW")));
        Assert.False(Policy.Permits(null)); // a blocker with no specific detail behind it
    }

    [Fact]
    public void No_assessment_takes_an_exception_in_the_published_matrix() =>
        Assert.All(AssuranceMatrix.Current.Rows(), r => Assert.False(r.ExceptionPermitted, r.Type.ToString()));
}
