using System.Text.Json.Serialization;

namespace Kyc.API.Services.Identification;

/// <summary>.NET side of the internal <c>identify/1</c> contract (hand-written; mirrors ai-engine/app/schemas/identification.py).
/// Everything the processing service is told here is derived from the server-side workflow snapshot, never from the applicant.</summary>
public static class IdentifyContract
{
    public const string Version = "identify/1";
    public const string Path = "/api/v1/document/identify";
    public const string TimestampHeader = "X-EKYC-Timestamp";
    public const string NonceHeader = "X-EKYC-Nonce";
    public const string SignatureHeader = "X-EKYC-Signature";
}

public enum IdentifyOperation { INTAKE, ADDITIONAL_PAGE, REPLACEMENT }

public enum IdentifyOutcome
{
    IDENTIFIED, UNSUPPORTED_DOCUMENT, NOT_ACCEPTED_BY_WORKFLOW, UNCERTAIN_TYPE, UNCERTAIN_ROLE, ROLE_NOT_IN_ROUTE,
    PRIMARY_PAGE_REQUIRED, PAGE_TYPE_MISMATCH, PAGE_ROLE_MISMATCH, UNAVAILABLE,
}

/// <summary>What the caller supplies. <see cref="PermittedRoles"/> maps each candidate type to its roles, primary page first.</summary>
public sealed record IdentifyInput(
    Guid RequestId, IdentifyOperation Operation, Guid EvidenceId, string EvidenceSha256, string ContentType, byte[] Image,
    IReadOnlyDictionary<string, IReadOnlyList<string>> PermittedRoles, ExpectedPage? ExpectedForAdditionalPage,
    string SnapshotHash, string RouteCatalogueVersion, string RouteCatalogueHash, string PolicyVersion, string? ExpectedRuleSetVersion);

public sealed record ExpectedPage(string DocumentType, string Role);

/// <summary>Why no identification happened. A technical failure is never an identification result and never creates a route.</summary>
public enum IdentifyTechnicalFailure
{
    NONE, UNAVAILABLE, TIMEOUT, AUTHENTICATION_FAILED, STALE_OR_REPLAYED, NOT_CONFIGURED, REFUSED, SERVICE_ERROR,
    INVALID_RESPONSE, RESPONSE_NOT_AUTHENTIC, RESPONSE_BINDING_MISMATCH, SIMULATED_ENGINE,
}

public sealed record IdentifyResult
{
    public IdentifyTechnicalFailure Failure { get; init; }
    public string? FailureDetail { get; init; }
    public IdentifyOutcome? Outcome { get; init; }
    public string? DocumentType { get; init; }
    public string? PageRole { get; init; }
    public string? TypeBasis { get; init; }
    public string? RoleBasis { get; init; }
    public double? Confidence { get; init; }
    public string? CatalogueVersion { get; init; }
    public string? RuleSetVersion { get; init; }
    public string? PolicyVersion { get; init; }
    public bool PolicyCalibrated { get; init; }
    public string? Provider { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>A completed identification (an answer, possibly "cannot tell"). False for every technical failure.</summary>
    public bool Completed => Failure == IdentifyTechnicalFailure.NONE && Outcome is not null && Outcome != IdentifyOutcome.UNAVAILABLE;

    /// <summary>Only an authenticated, bound, completed IDENTIFIED answer carrying a type and a role may establish or extend a route.</summary>
    public bool Established => Completed && Outcome == IdentifyOutcome.IDENTIFIED && DocumentType is not null && PageRole is not null;

    public static IdentifyResult Technical(IdentifyTechnicalFailure failure, string? detail = null) =>
        new() { Failure = failure, FailureDetail = detail };
}

public interface IIdentificationClient
{
    Task<IdentifyResult> IdentifyAsync(IdentifyInput input, CancellationToken ct = default);
}

internal sealed record IdentifyWire(
    [property: JsonPropertyName("contractVersion")] string ContractVersion,
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("operation")] string Operation,
    [property: JsonPropertyName("evidence")] IdentifyWireEvidence Evidence,
    [property: JsonPropertyName("image")] IdentifyWireImage Image,
    [property: JsonPropertyName("candidateTypes")] IReadOnlyList<string> CandidateTypes,
    [property: JsonPropertyName("permittedRoles")] IReadOnlyDictionary<string, IReadOnlyList<string>> PermittedRoles,
    [property: JsonPropertyName("pageOrderPolicy")] string PageOrderPolicy,
    [property: JsonPropertyName("expectedForAdditionalPage")] IdentifyWireExpected? ExpectedForAdditionalPage,
    [property: JsonPropertyName("binding")] IdentifyWireBinding Binding);

internal sealed record IdentifyWireEvidence(
    [property: JsonPropertyName("evidenceId")] string EvidenceId, [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("contentType")] string ContentType, [property: JsonPropertyName("sizeBytes")] int SizeBytes);

internal sealed record IdentifyWireImage([property: JsonPropertyName("contentBase64")] string ContentBase64);

internal sealed record IdentifyWireExpected(
    [property: JsonPropertyName("documentType")] string DocumentType, [property: JsonPropertyName("role")] string Role);

internal sealed record IdentifyWireBinding(
    [property: JsonPropertyName("snapshotHash")] string SnapshotHash,
    [property: JsonPropertyName("routeCatalogueVersion")] string RouteCatalogueVersion,
    [property: JsonPropertyName("routeCatalogueHash")] string RouteCatalogueHash,
    [property: JsonPropertyName("policyVersion")] string PolicyVersion,
    [property: JsonPropertyName("expectedRuleSetVersion")] string? ExpectedRuleSetVersion);
