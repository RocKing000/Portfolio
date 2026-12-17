namespace Kyc.API.Models;

/// <summary>Immutable copy of a published workflow version, stored on every session at creation time.</summary>
public sealed record WorkflowSnapshot(
    Guid WorkflowVersionId,
    int VersionNumber,
    string WorkflowCode,
    string WorkflowName,
    IReadOnlyList<StationSnapshot> Stations,
    int SchemaVersion = 1,
    IReadOnlyList<RequirementSnapshot>? Requirements = null,
    // Schema 3. Null on every snapshot taken before routing existed: those are never reinterpreted as routed.
    string? RoutingMode = null,
    string? CompatibilityContract = null)
{
    /// <summary>True only when the published version said so (schema 3). Never inferred from the requirements.</summary>
    public bool IsRouted => RoutingMode == Kyc.API.Models.RoutingModes.IdentifyAndRoute;

    /// <summary>Snapshots taken before Phase 5 carry no requirements and run the legacy single-document capture.</summary>
    public bool UsesRequirements => Requirements is { Count: > 0 };

    public StationSnapshot this[StationKey key] => Stations.Single(s => s.Key == key);
}

public sealed record StationSnapshot(
    StationKey Key,
    int Sequence,
    string Title,
    string Instructions,
    bool IsEnabled,
    CaptureType CaptureType,
    bool RequireBackSide,
    bool OcrEnabled,
    bool FraudCheckEnabled,
    bool FaceMatchEnabled,
    bool LivenessEnabled,
    decimal MinConfidence,
    decimal LivenessThreshold,
    int MaxRetries,
    int TimeoutSeconds,
    FailureAction FailureAction,
    bool AlwaysRequireManualReview,
    // Legacy capture only: a PAN card needs no back. Absent from sessions created before the rule, which keep their requirement.
    bool PanFrontOnly = false);

/// <summary>Mutable runtime state of one station within a session.</summary>
public sealed class StationProgress
{
    public StationKey Key { get; set; }
    public StationStatus Status { get; set; } = StationStatus.PENDING;
    /// <summary>Number of retries consumed (verification failures or timeouts).</summary>
    public int RetriesUsed { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? Message { get; set; }
    /// <summary>Evidence captured for the current attempt of a capture station.</summary>
    public List<EvidenceType> Captured { get; set; } = [];
    /// <summary>Document capture: the applicant asked for a person, so nothing here is read automatically.</summary>
    public bool HeldForReview { get; set; }
    /// <summary>Document capture: the time limit and its retries ran out; only "ask a person" is accepted now.</summary>
    public bool TimedOut { get; set; }
    /// <summary>Document capture: the front was recognised as a card that needs no back.</summary>
    public bool BackNotRequired { get; set; }
}

/// <summary>An event produced by the workflow engine, persisted by the session service.</summary>
public sealed record WorkflowEvent(KycEventType Type, StationKey? Station, string Message, object? Data = null);

/// <summary>Immutable copy of one document requirement, stored inside the session snapshot.</summary>
public sealed record RequirementSnapshot(
    string Key,
    string Name,
    RequiredDocumentType DocumentType,
    bool IsRequired,
    int DisplayOrder,
    string? Instructions,
    string? AlternativeGroup,
    decimal? MinOcrConfidence,
    decimal? MinImageQuality,
    bool RecaptureAllowed,
    int MaxAttempts,
    string OcrProfile,
    IReadOnlyList<string> RequiredFields,
    string ValidationPolicy,
    IReadOnlyList<RequirementSideSnapshot> Sides);

public sealed record RequirementSideSnapshot(string SideKey, string Label, string? Instruction, int Sequence, bool IsRequired);
