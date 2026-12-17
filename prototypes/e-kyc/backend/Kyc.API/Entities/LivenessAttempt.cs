using System.ComponentModel.DataAnnotations;

namespace Kyc.API.Entities;

public enum LivenessAttemptState { ISSUED, PROCESSING, FINAL, EXPIRED }

/// <summary>
/// One liveness attempt (one server-issued challenge). Holds decision metadata only: no image, no landmarks, no templates.
/// A challenge can be submitted once; the outcome is written by the backend policy, never accepted from a client.
/// </summary>
public class LivenessAttempt
{
    public Guid Id { get; set; }
    public Guid KycSessionId { get; set; }
    public int AttemptNumber { get; set; }
    /// <summary>Server-generated random identifier. Access is additionally gated by the session token.</summary>
    public Guid ChallengeId { get; set; }
    [MaxLength(64)] public required string ChallengeSequence { get; set; }
    public LivenessAttemptState State { get; set; }
    public DateTimeOffset IssuedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public int FrameCount { get; set; }
    [MaxLength(24)] public string? Outcome { get; set; }
    /// <summary>JSON array of reason codes.</summary>
    [MaxLength(512)] public string? ReasonCodesJson { get; set; }
    [MaxLength(32)] public required string PolicyVersion { get; set; }
    [MaxLength(32)] public string? DetectorId { get; set; }
    [MaxLength(64)] public string? PadModelId { get; set; }
    [MaxLength(32)] public string? PadModelVersion { get; set; }
    /// <summary>Achieved PAD score (null: no model or nothing usable), the minimum it was held against and that minimum's version.</summary>
    public double? PadScore { get; set; }
    public double? PadMinimum { get; set; }
    [MaxLength(64)] public string? PadThresholdVersion { get; set; }
    /// <summary>Summary numbers for operators. Kept apart from the decision and never shown to the applicant.</summary>
    [MaxLength(512)] public string? ConfidenceJson { get; set; }
    public bool ChallengeCompleted { get; set; }
    /// <summary>Replay signals seen in the capture stream, as codes. Null: not examined. Empty: examined, none found.</summary>
    [MaxLength(256)] public string? InjectionSignals { get; set; }
    /// <summary>The random sentence this attempt asked the applicant to read aloud. No sound is recorded.</summary>
    [MaxLength(160)] public string? SpokenSentence { get; set; }
    /// <summary>The attack-detection answer was a synthetic test stand-in.</summary>
    public bool PadSimulated { get; set; }
    public int? DurationMs { get; set; }
    /// <summary>The selfie evidence stored for this attempt (the only image kept).</summary>
    public Guid? EvidenceId { get; set; }
    /// <summary>Automated (streamed) attempts only: counters, issued and observed actions. Never images or landmarks.</summary>
    [MaxLength(2000)] public string? ProgressJson { get; set; }
    [Timestamp] public byte[] RowVersion { get; set; } = [];
}
