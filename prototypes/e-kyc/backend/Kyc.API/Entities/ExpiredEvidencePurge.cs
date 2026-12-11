using System.ComponentModel.DataAnnotations;

namespace Kyc.API.Entities;

public enum ExpiredPurgeStatus
{
    /// <summary>Waiting for the scheduled time (or held).</summary>
    SCHEDULED,
    /// <summary>An attempt ran and something is left: a retention exception, retried until resolved.</summary>
    INCOMPLETE,
    /// <summary>Every image of the session was deleted and nothing is left.</summary>
    COMPLETED,
}

/// <summary>
/// The durable record of deleting the images of one expired session: when it expired, when deletion falls due, what happened and
/// what failed. It stays after the images are gone. A retention hold on it suspends deletion.
/// </summary>
public class ExpiredEvidencePurge
{
    public Guid Id { get; set; }
    public Guid KycSessionId { get; set; }
    public KycSession KycSession { get; set; } = null!;
    public DateTimeOffset ExpiredAt { get; set; }
    public DateTimeOffset ScheduledFor { get; set; }
    public ExpiredPurgeStatus Status { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public int ImagesDeleted { get; set; }
    /// <summary>Images whose file was not there when deletion was attempted. Not counted as deleted.</summary>
    public int FilesMissing { get; set; }
    [MaxLength(256)] public string? LastFailure { get; set; }
    [MaxLength(256)] public string? HoldReason { get; set; }
    [MaxLength(64)] public string? HeldBy { get; set; }
    public DateTimeOffset? HeldAt { get; set; }
    [Timestamp] public byte[] RowVersion { get; set; } = [];
}
