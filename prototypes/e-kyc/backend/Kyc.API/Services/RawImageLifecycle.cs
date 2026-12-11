using Kyc.API.Configuration;
using Kyc.API.Entities;
using Kyc.API.Models;

namespace Kyc.API.Services;

/// <summary>Where a case's raw images are in their life, as staff should see it.</summary>
public enum RawImageState
{
    /// <summary>Nothing stored.</summary>
    NONE,
    /// <summary>The case is still being worked on; raw images are expected to exist.</summary>
    IN_USE,
    /// <summary>Finished without a final-decision purge (cancelled, expired, or decided before that rule): kept for the retention period.</summary>
    RETAINED,
    /// <summary>Final decision made, deletion not yet carried out.</summary>
    PURGE_PENDING,
    /// <summary>Final decision made and deletion is overdue: no attempt has finished in good time.</summary>
    PURGE_OVERDUE,
    /// <summary>A deletion attempt ran and could not delete everything.</summary>
    PURGE_FAILED,
    /// <summary>Deletion completed and verified; no live image record remains.</summary>
    PURGED,
    /// <summary>The retention period has passed and images are still there.</summary>
    RETENTION_OVERDUE,
    /// <summary>The case is finished but still marked as waiting for the applicant, so no rule deletes its images.</summary>
    RETENTION_UNRESOLVED,
    /// <summary>The case, its purge record and its images contradict each other. Never reported as deleted.</summary>
    INCONSISTENT,
}

/// <summary>
/// The one place that decides whether raw images are a retention problem. It reads the case state and the purge record;
/// that image records exist is never, on its own, a warning.
/// </summary>
public static class RawImageLifecycle
{
    /// <summary>A purge is attempted at the decision and then every few seconds; this much later it is not merely "pending".</summary>
    public static readonly TimeSpan PendingGrace = TimeSpan.FromMinutes(15);

    private static readonly HashSet<RawImageState> Warnings =
    [
        RawImageState.PURGE_OVERDUE, RawImageState.PURGE_FAILED, RawImageState.RETENTION_OVERDUE,
        RawImageState.RETENTION_UNRESOLVED, RawImageState.INCONSISTENT,
    ];

    public static bool IsWarning(RawImageState state) => Warnings.Contains(state);

    public static RawImageState Evaluate(KycSession session, CasePurge? purge, int liveImages, RetentionOptions options, DateTimeOffset now,
        ExpiredEvidencePurge? expiry = null)
    {
        if (purge is null && session.Status == SessionStatus.EXPIRED)
        {
            if (expiry?.Status == ExpiredPurgeStatus.INCOMPLETE) return RawImageState.PURGE_FAILED;
            if (expiry?.Status == ExpiredPurgeStatus.COMPLETED) return liveImages == 0 ? RawImageState.PURGED : RawImageState.INCONSISTENT;
            if (liveImages == 0) return RawImageState.NONE;
            if (expiry?.HoldReason is not null) return RawImageState.RETAINED;
            if ((expiry?.ScheduledFor ?? EvidenceRetentionPolicy.PurgeAfter(session, options)) is not { } due) return RawImageState.INCONSISTENT;
            return Overdue(due) ? RawImageState.RETENTION_OVERDUE : RawImageState.RETAINED;
        }

        var final = FinalDecision.IsFinal(session.Outcome);

        if (purge is not null)
        {
            // A purge record on a case without a final decision cannot arise from any normal path.
            if (!final) return RawImageState.INCONSISTENT;
            return purge.Status switch
            {
                CasePurgeStatus.COMPLETED => liveImages == 0 ? RawImageState.PURGED : RawImageState.INCONSISTENT,
                CasePurgeStatus.INCOMPLETE => RawImageState.PURGE_FAILED,
                _ => now - purge.RequiredAt > PendingGrace ? RawImageState.PURGE_OVERDUE : RawImageState.PURGE_PENDING,
            };
        }

        if (liveImages == 0) return RawImageState.NONE;
        // The decision and its purge record are written in one transaction: a missing record means something went wrong.
        if (final && session.RawPurgeOnDecision) return RawImageState.INCONSISTENT;

        var finished = EvidenceRetentionPolicy.Finished.Contains(session.Status);
        if (finished && session.ReviewStatus == ReviewStatus.INFO_REQUESTED) return RawImageState.RETENTION_UNRESOLVED;
        if (EvidenceRetentionPolicy.HoldReason(session) is not null) return RawImageState.IN_USE;
        if (EvidenceRetentionPolicy.PurgeAfter(session, options) is not { } after) return RawImageState.INCONSISTENT;
        return Overdue(after) ? RawImageState.RETENTION_OVERDUE : RawImageState.RETAINED;

        // One sweep interval of slack: the retention job is periodic.
        bool Overdue(DateTimeOffset due) => now > due + TimeSpan.FromMinutes(2 * Math.Max(1, options.SweepIntervalMinutes));
    }
}
