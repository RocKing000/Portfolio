using System.Text;

namespace Kyc.API.Services.Ocr;

/// <summary>
/// Masking policy <c>MASK-2026.12-v1</c> (docs/ocr/MASKING_POLICY.md). Code, not configuration: there is no setting
/// or admin screen that can switch it off, and changing it requires a code change that passes the masking tests.
/// Identification numbers (the registry's identifier sensitivities) are masked; other fields are shown to authorised viewers.
/// </summary>
public static class MaskingPolicyRegistry
{
    public const string Version = "MASK-2026.12-v1";
    public const char MaskChar = 'X';

    /// <summary>Document type -> primary identifier field, from the canonical registry.</summary>
    public static readonly IReadOnlyDictionary<string, string> PrimaryIdentifiers =
        OcrRegistry.Documents.ToDictionary(d => d.Key, d => d.Value.PrimaryIdentifier);

    /// <summary>Every field the registry classifies as an identification number (primary and secondary): always masked.</summary>
    public static readonly IReadOnlySet<string> IdentifierFields = OcrRegistry.Documents.Values
        .SelectMany(d => d.Fields).Where(f => OcrRegistry.IsIdentifier(f.Sensitivity)).Select(f => f.Name).ToHashSet();

    /// <summary>Field names that carried the identifier in Phase 1 / 1.1 (mock OCR) results.</summary>
    public static readonly IReadOnlySet<string> LegacyIdentifierFields = new HashSet<string> { "documentNumber", "fileNumber" };

    /// <summary>Document types whose full identifier may never be stored or revealed.</summary>
    public static readonly IReadOnlySet<string> NeverUnmaskable = new HashSet<string> { "AADHAAR" };

    /// <summary>Example display format per document type (documentation / read-only configuration).</summary>
    public static readonly IReadOnlyDictionary<string, string> DisplayFormats = new Dictionary<string, string>
    {
        ["AADHAAR"] = "XXXX XXXX 1234 (last 4 digits only; nothing more is ever stored)",
        ["PAN"] = "XXXXXX234F (last 4 characters)",
        ["PASSPORT"] = "XXXX4567 (last 4 characters)",
        ["DRIVING_LICENSE"] = "XXXXXXXXXXX4567 (last 4 characters)",
        ["VOTER_ID"] = "XXXXXX4567 (last 4 characters)",
    };

    public const string MrzPlaceholder = "[MRZ: contains passport number, not shown]";
}

public interface IMaskingPolicyService
{
    string Version { get; }
    bool IsPrimaryIdentifier(string? documentType, string fieldName);
    /// <summary>Display form of a primary identifier.</summary>
    string MaskIdentifier(string? documentType, string value);
    /// <summary>Display form of any field: primary identifiers are masked, MRZ lines replaced, others unchanged.</summary>
    string? Display(string? documentType, string fieldName, string? value);
}

public sealed class MaskingPolicyService : IMaskingPolicyService
{
    public string Version => MaskingPolicyRegistry.Version;

    public bool IsPrimaryIdentifier(string? documentType, string fieldName) =>
        MaskingPolicyRegistry.LegacyIdentifierFields.Contains(fieldName)
        || MaskingPolicyRegistry.IdentifierFields.Contains(fieldName)
        || (documentType is not null && MaskingPolicyRegistry.PrimaryIdentifiers.TryGetValue(documentType, out var f) && f == fieldName);

    public string MaskIdentifier(string? documentType, string value)
    {
        var compact = Normalise(value);
        if (documentType == "AADHAAR" || LooksLikeAadhaar(compact))
        {
            // Only the trailing digits that are actually visible are ever kept; never reconstructed or padded with digits.
            var digits = new string(compact.Where(char.IsDigit).ToArray());
            var visible = digits.Length >= 4 ? digits[^4..] : digits[..Math.Min(digits.Length, digits.Length / 2)];
            return visible.Length == 4 ? $"XXXX XXXX {visible}" : "XXXX XXXX XXXX";
        }
        if (compact.Length == 0) return "";
        // At most 4 characters, and never more than half of what was read.
        var keep = Math.Min(4, compact.Length / 2);
        return new string(MaskingPolicyRegistry.MaskChar, compact.Length - keep) + compact[^keep..];
    }

    public string? Display(string? documentType, string fieldName, string? value)
    {
        if (value is null) return null;
        if (fieldName.StartsWith("mrz", StringComparison.OrdinalIgnoreCase) && fieldName != "mrzStatus")
            return MaskingPolicyRegistry.MrzPlaceholder;
        return IsPrimaryIdentifier(documentType, fieldName) ? MaskIdentifier(documentType, value) : value;
    }

    /// <summary>Upper-case, separators removed (spaces, hyphens, slashes, dots).</summary>
    public static string Normalise(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToUpperInvariant(c));
        return sb.ToString();
    }

    private static bool LooksLikeAadhaar(string compact) =>
        compact.Length == 12 && (compact.All(char.IsDigit) || compact.StartsWith("XXXXXXXX", StringComparison.Ordinal));
}
