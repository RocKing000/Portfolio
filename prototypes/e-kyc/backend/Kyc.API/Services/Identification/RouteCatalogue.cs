using System.Security.Cryptography;
using System.Text;
using Kyc.API.Contracts.V1;
using Kyc.API.Services.Assurance;

namespace Kyc.API.Services.Identification;

/// <summary>
/// The server's table of routes: which document types an identified journey can follow and which pages each requires, primary
/// page first. Derived from <see cref="AssuranceRoutes"/> (the mandatory pages), so there is one definition of "required pages".
/// Its version and hash are sent with every identification request and recorded with every attempt.
/// Passport and PAN page sets and Aadhaar variants still need legal and compliance sign-off for live operation.
/// </summary>
public static class RouteCatalogue
{
    public const string Version = "routes/1";
    public static readonly IReadOnlyList<string> Types = ["AADHAAR", "PAN", "PASSPORT"];

    public static IReadOnlyList<string> RolesFor(string documentType) =>
        Enum.TryParse<DocumentKind>(documentType, out var kind) && Types.Contains(documentType)
            ? AssuranceRoutes.For(kind).MandatoryPages.Select(p => p.ToString()).ToList()
            : [];

    public static string PrimaryRole(string documentType) => RolesFor(documentType) is { Count: > 0 } r ? r[0] : "";

    public static string Hash { get; } = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join(';', Types.Order(StringComparer.Ordinal).Select(t => $"{t}:{string.Join(',', RolesFor(t))}")))));

    /// <summary>What the processing service may be told: the candidates the workflow accepts, each with its roles.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Permitted(IEnumerable<string> candidates) =>
        candidates.Where(Types.Contains).Distinct().ToDictionary(t => t, t => RolesFor(t));
}
