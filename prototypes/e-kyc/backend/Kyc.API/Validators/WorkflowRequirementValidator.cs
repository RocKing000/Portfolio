using System.Text.RegularExpressions;
using Kyc.API.Models;

namespace Kyc.API.Validators;

public sealed record RequirementValidationResult(IReadOnlyList<ValidationIssue> Errors, IReadOnlyList<ValidationIssue> Warnings)
{
    public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// Validates the document requirements of a workflow version. There is no rules engine: the only structural
/// features are required/optional requirements, ordered sides, and alternative groups ("any one of").
/// </summary>
public static partial class WorkflowRequirementValidator
{
    public const int MaxRequirements = 8;
    public const int MaxSides = 4;
    public const int MaxRequiredFields = 20;
    public static readonly string[] ValidationPolicies = ["STANDARD", "ALWAYS_MANUAL_REVIEW"];
    public const decimal ConfidenceFloor = 0.5m;
    public const decimal ConfidenceCeiling = 0.99m;

    /// <summary>Sides each document type may have, in capture order. The first is mandatory.</summary>
    public static IReadOnlyList<string> AllowedSides(RequiredDocumentType type) => type switch
    {
        RequiredDocumentType.PASSPORT => ["INFO_PAGE", "ADDRESS_PAGE"],
        _ => ["FRONT", "BACK"],
    };

    /// <param name="allowAnySupported">True only for the seeded default definition (legacy-compatible configuration).</param>
    public static RequirementValidationResult Validate(IReadOnlyList<RequirementSnapshot> requirements, IReadOnlyList<StationSnapshot> stations,
        bool allowAnySupported, string? routingMode = null, string? compatibilityContract = null)
    {
        var errors = new List<ValidationIssue>();
        var warnings = new List<ValidationIssue>();
        var routed = routingMode == RoutingModes.IdentifyAndRoute;
        ValidateRouting(requirements, routingMode, compatibilityContract, errors);

        var docCapture = stations.FirstOrDefault(s => s.Key == StationKey.DOCUMENT_CAPTURE);
        var docVerify = stations.FirstOrDefault(s => s.Key == StationKey.DOCUMENT_VERIFICATION);
        if (docCapture is null || !docCapture.IsEnabled)
            errors.Add(new("stations", "Document requirements need the Document Capture station to be enabled."));
        if (docVerify is { IsEnabled: true, OcrEnabled: false })
            errors.Add(new("DOCUMENT_VERIFICATION.ocrEnabled", "Document-specific processing needs OCR enabled on Document Verification."));
        if (docVerify is { IsEnabled: false })
            warnings.Add(new("DOCUMENT_VERIFICATION.isEnabled", "Document Verification is disabled: documents will be captured but not read."));

        if (requirements.Count == 0)
        {
            errors.Add(new("requirements", "At least one document requirement is needed."));
            return new(errors, warnings);
        }
        if (requirements.Count > MaxRequirements) errors.Add(new("requirements", $"At most {MaxRequirements} requirements are allowed."));
        if (!requirements.Any(r => r.IsRequired)) errors.Add(new("requirements", "At least one requirement must be mandatory."));

        foreach (var dup in requirements.GroupBy(r => r.Key).Where(g => g.Count() > 1))
            errors.Add(new("requirements.key", $"Requirement key '{dup.Key}' is used more than once."));
        foreach (var dup in requirements.GroupBy(r => r.DisplayOrder).Where(g => g.Count() > 1))
            errors.Add(new("requirements.displayOrder", $"Display order {dup.Key} is used more than once."));

        for (var i = 0; i < requirements.Count; i++)
        {
            var r = requirements[i];
            var p = $"requirements[{i}]";
            if (!KeyPattern().IsMatch(r.Key ?? "")) errors.Add(new($"{p}.key", "Key must be 2-64 characters: capital letters, digits and underscores, starting with a letter."));
            if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Trim().Length < 3 || r.Name.Length > 120) errors.Add(new($"{p}.name", "Name must be 3-120 characters."));
            if (r.Instructions is { Length: > 500 }) errors.Add(new($"{p}.instructions", "Instructions are limited to 500 characters."));
            if (!Enum.IsDefined(r.DocumentType)) errors.Add(new($"{p}.documentType", "Unsupported document type."));
            if (r.DocumentType == RequiredDocumentType.ANY_SUPPORTED &&
                !((allowAnySupported || routed) && requirements.Count == 1 && r.AlternativeGroup is null))
                errors.Add(new($"{p}.documentType", "Choose an explicit document type. ANY_SUPPORTED exists only as the legacy-compatible default."));
            if (r.DisplayOrder is < 1 or > 100) errors.Add(new($"{p}.displayOrder", "Display order must be 1-100."));
            if (r.MaxAttempts is < 1 or > 5) errors.Add(new($"{p}.maxAttempts", "Maximum attempts must be 1-5."));
            if (!r.RecaptureAllowed && r.MaxAttempts != 1) errors.Add(new($"{p}.maxAttempts", "With recapture disabled the maximum attempts must be 1."));
            if (r.OcrProfile != r.DocumentType.ToString()) errors.Add(new($"{p}.ocrProfile", $"OCR profile must be '{r.DocumentType}' (one profile per document type)."));
            if (!ValidationPolicies.Contains(r.ValidationPolicy)) errors.Add(new($"{p}.validationPolicy", $"Validation policy must be one of {string.Join(", ", ValidationPolicies)}."));
            CheckThreshold(r.MinOcrConfidence, docVerify?.MinConfidence, $"{p}.minOcrConfidence", errors);
            CheckThreshold(r.MinImageQuality, null, $"{p}.minImageQuality", errors);
            if (r.RequiredFields.Count > MaxRequiredFields || r.RequiredFields.Any(f => !FieldPattern().IsMatch(f)) || r.RequiredFields.Distinct().Count() != r.RequiredFields.Count)
                errors.Add(new($"{p}.requiredFields", "Required fields must be unique field names (letters, digits, underscore; at most 20)."));

            if (routed) continue;   // a routed requirement's neutral side is checked by ValidateRouting
            ValidateSides(r, p, errors);
        }

        // Alternative groups: two or more members, same mandatory flag, distinct document types.
        foreach (var g in requirements.Where(r => !string.IsNullOrWhiteSpace(r.AlternativeGroup)).GroupBy(r => r.AlternativeGroup!))
        {
            if (!KeyPattern().IsMatch(g.Key)) errors.Add(new("requirements.alternativeGroup", $"Alternative group '{g.Key}' has an invalid name."));
            if (g.Count() < 2) errors.Add(new("requirements.alternativeGroup", $"Alternative group '{g.Key}' needs at least two requirements."));
            if (g.Select(r => r.IsRequired).Distinct().Count() > 1) errors.Add(new("requirements.alternativeGroup", $"Members of group '{g.Key}' must all be mandatory or all optional."));
            if (g.Select(r => r.DocumentType).Distinct().Count() != g.Count()) errors.Add(new("requirements.alternativeGroup", $"Group '{g.Key}' lists the same document type twice."));
        }
        return new(errors, warnings);
    }

    /// <summary>
    /// Routing metadata must be one of the supported values and consistent with the requirements. A routed version has exactly one
    /// mandatory ANY_SUPPORTED requirement with the single neutral ANY_PAGE side: the route's pages come from the server's route
    /// catalogue, so a workflow cannot add, drop or reorder them, and cannot hide a chooser behind routing.
    /// </summary>
    private static void ValidateRouting(IReadOnlyList<RequirementSnapshot> requirements, string? routingMode, string? contract, List<ValidationIssue> errors)
    {
        if (routingMode is not null && !RoutingModes.Supported.Contains(routingMode))
            errors.Add(new("routingMode", $"Unsupported routing mode '{routingMode}'."));
        if (contract is not null && !RoutingModes.SupportedContracts.Contains(contract))
            errors.Add(new("compatibilityContract", $"Unsupported compatibility contract '{contract}'."));
        if (routingMode == RoutingModes.IdentifyAndRoute)
        {
            if (contract != RoutingModes.OneIdentityDocumentV2)
                errors.Add(new("compatibilityContract", $"An identified route must declare the '{RoutingModes.OneIdentityDocumentV2}' contract."));
            if (requirements.Count != 1) { errors.Add(new("requirements", "An identified route has exactly one requirement.")); return; }
            var r = requirements[0];
            var p = "requirements[0]";
            if (r.DocumentType != RequiredDocumentType.ANY_SUPPORTED) errors.Add(new($"{p}.documentType", "An identified route's requirement must be ANY_SUPPORTED: the server, not the workflow, names the document."));
            if (!r.IsRequired) errors.Add(new($"{p}.isRequired", "The identity document of an identified route is mandatory."));
            if (r.AlternativeGroup is not null) errors.Add(new($"{p}.alternativeGroup", "An identified route has no alternative group (that would be a chooser)."));
            if (r.Sides.Count != 1 || r.Sides[0].SideKey != RoutingModes.AnyPage || !r.Sides[0].IsRequired || r.Sides[0].Sequence != 1)
                errors.Add(new($"{p}.sides", $"An identified route has one mandatory neutral side '{RoutingModes.AnyPage}'; its pages come from the route catalogue."));
            if (r.OcrProfile != RequiredDocumentType.ANY_SUPPORTED.ToString()) errors.Add(new($"{p}.ocrProfile", "OCR profile must be ANY_SUPPORTED until a route is established."));
        }
        else if (requirements.Any(r => r.Sides.Any(s => s.SideKey == RoutingModes.AnyPage)))
            errors.Add(new("sides", $"The neutral side '{RoutingModes.AnyPage}' exists only in a version with routing mode {RoutingModes.IdentifyAndRoute}."));
    }

    private static void ValidateSides(RequirementSnapshot r, string p, List<ValidationIssue> errors)
    {
        if (r.Sides.Count == 0) { errors.Add(new($"{p}.sides", "At least one side or page is needed.")); return; }
        if (r.Sides.Count > MaxSides) errors.Add(new($"{p}.sides", $"At most {MaxSides} sides are allowed."));
        var allowed = AllowedSides(r.DocumentType);
        foreach (var dup in r.Sides.GroupBy(s => s.SideKey).Where(g => g.Count() > 1))
            errors.Add(new($"{p}.sides", $"Side '{dup.Key}' is listed more than once."));
        foreach (var s in r.Sides)
        {
            if (!allowed.Contains(s.SideKey)) errors.Add(new($"{p}.sides", $"Side '{s.SideKey}' is not valid for {r.DocumentType} (allowed: {string.Join(", ", allowed)})."));
            if (string.IsNullOrWhiteSpace(s.Label) || s.Label.Length > 80) errors.Add(new($"{p}.sides", "Each side needs a label of at most 80 characters."));
            if (s.Instruction is { Length: > 300 }) errors.Add(new($"{p}.sides", "Side instructions are limited to 300 characters."));
        }
        var seqs = r.Sides.Select(s => s.Sequence).OrderBy(x => x).ToList();
        if (!seqs.SequenceEqual(Enumerable.Range(1, r.Sides.Count))) errors.Add(new($"{p}.sides", "Side sequence must be 1, 2, ... without gaps."));
        var first = r.Sides.OrderBy(s => s.Sequence).First();
        if (first.SideKey != allowed[0] || !first.IsRequired) errors.Add(new($"{p}.sides", $"The first side must be {allowed[0]} and mandatory."));
        if (r.DocumentType == RequiredDocumentType.PASSPORT && !r.Sides.Any(s => s.SideKey == allowed[1] && s.IsRequired))
            errors.Add(new($"{p}.sides", $"A passport needs both pages: {allowed[1]} must be listed and mandatory."));
        if (r.DocumentType == RequiredDocumentType.AADHAAR && !r.Sides.Any(s => s.SideKey == allowed[1] && s.IsRequired))
            errors.Add(new($"{p}.sides", $"An Aadhaar needs both sides: {allowed[1]} must be listed and mandatory."));
    }

    private static void CheckThreshold(decimal? value, decimal? stationMin, string field, List<ValidationIssue> errors)
    {
        if (value is null) return;
        if (value < ConfidenceFloor || value > ConfidenceCeiling) errors.Add(new(field, $"Must be between {ConfidenceFloor} and {ConfidenceCeiling}."));
        else if (stationMin is not null && value < stationMin) errors.Add(new(field, $"Cannot be lower than the station minimum ({stationMin}); a requirement may only tighten it."));
    }

    [GeneratedRegex("^[A-Z][A-Z0-9_]{1,63}$")] private static partial Regex KeyPattern();
    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{1,39}$")] private static partial Regex FieldPattern();
}
