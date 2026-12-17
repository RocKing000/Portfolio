using System.ComponentModel.DataAnnotations;

namespace Kyc.API.DTOs;

/// <summary>
/// One extracted field as shown to applicants and staff. For the primary identification number <see cref="Value"/> is
/// always null and <see cref="MaskedValue"/> carries the masked display form: no routine response has a property that
/// could hold a full identifier (the stored display value is itself masked).
/// </summary>
public sealed record OcrFieldDto(
    string Name,
    string Label,
    string? Value,
    string? MaskedValue,
    bool IsPrimaryIdentifier,
    string Sensitivity,
    double OcrConfidence,
    double ExtractionConfidence,
    string Band,
    string ValidationStatus,
    string? ValidationCode,
    bool Required,
    string? Side,
    string? CanonicalKey = null,
    // USABLE | UNAVAILABLE | AMBIGUOUS
    string? Status = null,
    string? Source = null,
    string? Reconciliation = null,
    // Staff only; identification numbers masked.
    IReadOnlyList<OcrCandidateDto>? Candidates = null,
    IReadOnlyList<string>? Notes = null,
    // Detail validation of the current reading only; null for a superseded one.
    bool? Mandatory = null, string? DetailOutcome = null, string? DetailReason = null, string? DetailExplanation = null);

public sealed record OcrCandidateDto(string Source, string? Value, string Status);

public sealed record OcrTextLineDto(int Order, string Text, double Score, IReadOnlyList<double> Box);
public sealed record OcrTextPageDto(string Side, IReadOnlyList<OcrTextLineDto> Lines);
public sealed record OcrTextCandidateDto(string Field, string Source, string? Value, string Status);

/// <summary>Recognised text of one analysis, masked unless <see cref="Unmasked"/>. Returned with Cache-Control: no-store.</summary>
public sealed record OcrTextDto(
    Guid ResultId,
    string? DocumentType,
    bool Unmasked,
    // False once the unmasked form was deleted with the images (or never existed).
    bool UnmaskedAvailable,
    DateTimeOffset? UnmaskedPurgedAt,
    IReadOnlyList<OcrTextPageDto> Pages,
    IReadOnlyList<OcrTextCandidateDto> Candidates,
    int? ExpiresInSeconds,
    string Notice);

public sealed record UnmaskTextRequest([Required, StringLength(256, MinimumLength = 10)] string Reason);

public sealed record OcrResultDto(
    Guid Id,
    int Attempt,
    bool IsCurrent,
    string? DocumentType,
    double ClassificationConfidence,
    // PROCEED | MANUAL_REVIEW | RETRY | REJECT (expired driving licence, rule R1)
    string RecommendedAction,
    // "OCR: text extracted, not verified": OCR reads text; it does not verify the document with its issuer.
    string VerificationLabel,
    bool IsMock,
    string Engine,
    string EngineVersion,
    string SchemaVersion,
    string CatalogueVersion,
    string MaskingPolicyVersion,
    IReadOnlyList<OcrFieldDto> Fields,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> ReviewReasons,
    IReadOnlyList<string> RetryReasons,
    IReadOnlyList<string> Guidance,
    IReadOnlyDictionary<string, int> Timings,
    // True only for an Administrator, a non-Aadhaar document and a stored (not purged) identifier.
    bool CanUnmask,
    DateTimeOffset CreatedAt,
    IReadOnlyList<string> RejectReasons,
    // Driving licence only (rule R1): VALID | EXPIRED | UNRESOLVED, its code, and the date/zone "today" was taken in.
    string? ExpiryStatus,
    string? ExpiryCode,
    string? ExpiryEvaluatedOn,
    string? ExpiryTimeZone,
    // Stage 5: the requirement this analysis belongs to and its requirement-level outcome (PASSED | RECAPTURE | REVIEW | FAILED); null for legacy sessions.
    string? RequirementKey = null,
    string? RequirementOutcome = null,
    IReadOnlyList<string>? OutcomeReasons = null,
    string? RegistryVersion = null,
    IReadOnlyList<string>? FieldNotes = null,
    // Staff views only: recognised text exists for this analysis / its unmasked form still exists (pending case).
    bool HasText = false,
    bool CanUnmaskText = false,
    string? DetailRuleset = null, IReadOnlyList<DetailCheckDto>? DetailChecks = null);

public sealed record UnmaskIdentifierRequest(
    [Required, StringLength(64, MinimumLength = 1)] string FieldName,
    [Required, StringLength(256, MinimumLength = 10)] string Reason);

/// <summary>Returned with Cache-Control: no-store. Clients must not persist it and should hide it after
/// <see cref="ExpiresInSeconds"/>.</summary>
public sealed record UnmaskIdentifierResponse(string FieldName, string Value, int ExpiresInSeconds, string Notice);

public sealed record DocumentTypeDto(string Id, string DisplayName, string PrimaryIdentifier, string MaskedDisplayFormat,
    bool Unmaskable, IReadOnlyList<DocumentTypeFieldDto> Fields);

/// <summary>Expiry status values and the validity convention (rule R1).</summary>
public static class ExpiryStatuses
{
    public const string Valid = "VALID";
    public const string Expired = "EXPIRED";
    public const string Unresolved = "UNRESOLVED";
    public const string Rule = "VALID_THROUGH_EXPIRY_DATE";
}

public sealed record DocumentTypeFieldDto(string Name, string Label, string Type, bool Required, string Sensitivity, string Validator);

public sealed record DocumentTypesDto(string CatalogueVersion, string MaskingPolicyVersion, bool CatalogueAvailable,
    IReadOnlyList<DocumentTypeDto> Documents);

public sealed record OcrConfigurationDto(
    string MaskingPolicyVersion,
    bool MaskingCanBeDisabled,
    IReadOnlyList<string> UnmaskRoles,
    IReadOnlyList<string> NeverUnmaskableDocumentTypes,
    int UnmaskReasonMinLength,
    string? Engine,
    string? EngineVersion,
    string? EngineState,
    bool? EngineIsMock,
    string? CatalogueVersion,
    string? SchemaVersion,
    IReadOnlyDictionary<string, double>? Thresholds,
    int? MaxConcurrency,
    double? TimeoutSeconds,
    bool ProcessingServiceReachable);

/// <summary>A rule over several details of one document.</summary>
public sealed record DetailCheckDto(string Rule, IReadOnlyList<string> Fields, string Outcome, string Reason, string Explanation);
