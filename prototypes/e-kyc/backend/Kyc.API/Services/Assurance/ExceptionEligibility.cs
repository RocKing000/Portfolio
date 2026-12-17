using Kyc.API.Services.Validation;

namespace Kyc.API.Services.Assurance;

/// <summary>
/// <c>finding</c> is null for a blocker with no specific document detail behind it. A service so that tests of the second
/// approval's mechanics can substitute it, as they do the approved models; no configuration reaches it.
/// </summary>
public interface IExceptionEligibility
{
    bool Permits(DetailFinding? finding);
}

/// <summary>
/// Which blockers an exception may be asked for (owner decision AD-11). Authenticity, issuer verification and biometric
/// assurance (face match, liveness, presentation attack, injection and replay) take none, whatever stopped them passing:
/// failed, unavailable, not implemented, not configured or not approved.
///
/// This is an allow list, not a deny list: anything not named here is refused, including unknown codes and codes that do not
/// say which control is behind them (CHECK_NOT_PASSED, DOCUMENT_NOT_VERIFIED, SIMULATED_CHECK). One thing is named: one
/// detail of a document that was read, and passes its rule, but not with enough confidence. A person can compare it with
/// the image. Customer legal and compliance approval (AD-10) of this policy is outstanding.
/// </summary>
public sealed class ExceptionEligibility : IExceptionEligibility
{
    public const string Version = "exception-eligibility/1 (AD-11)";

    public bool Permits(DetailFinding? finding) =>
        finding is { CertaintyOnly: true } && finding.Code == DetailValidation.FieldPrefix + DetailOutcome.UNCERTAIN;
}
