namespace Kyc.API.Models;

/// <summary>Routing metadata of a workflow version. Distinct from the requirement kind (what a requirement asks for) and from
/// the compatibility contract (which behaviour a version promises), and never inferred from a version number.</summary>
public static class RoutingModes
{
    /// <summary>The server identifies the submitted document and routes the journey; the applicant never names a type.</summary>
    public const string IdentifyAndRoute = "IDENTIFY_AND_ROUTE";
    public const string None = "NONE";
    public static readonly string[] Supported = [None, IdentifyAndRoute];

    public const string AnySupportedDefaultV2 = "any-supported-default/2";
    public const string OneIdentityDocumentV2 = "one-identity-document/2";
    public static readonly string[] SupportedContracts = [AnySupportedDefaultV2, OneIdentityDocumentV2];

    /// <summary>The neutral side of a routed requirement: any page of any supported document. It never satisfies a route page.</summary>
    public const string AnyPage = "ANY_PAGE";
}
