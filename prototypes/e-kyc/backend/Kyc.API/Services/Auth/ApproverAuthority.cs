using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.Models;
using Kyc.API.Services.Decisions;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Services.Auth;

/// <summary>What the database says about one account right now: never what a token claims.</summary>
public sealed record StaffIdentity(Guid UserId, bool IsApprover, string? PersonReference);

/// <summary>
/// Who may give a second approval, and whether they are independent of the person who asked. Read from the database at the
/// moment of the action, so a revoked grant or a disabled account stops counting at once. Anything unknown means no.
/// </summary>
public static class ApproverAuthority
{
    public const string NotApprover = "NOT_INDEPENDENT_APPROVER";
    public const string SameAccount = "SECOND_APPROVER_MUST_DIFFER";
    public const string SamePerson = "SECOND_APPROVER_SAME_PERSON";
    public const string IdentityUnknown = "APPROVER_IDENTITY_NOT_ESTABLISHED";

    /// <summary>Null for an unknown or disabled account.</summary>
    public static async Task<StaffIdentity?> IdentityAsync(KycDbContext db, Guid userId, CancellationToken ct) =>
        await db.Users.AsNoTracking().Where(u => u.Id == userId && u.IsActive)
            .Select(u => new StaffIdentity(u.Id, u.UserRoles.Any(r => r.Role.Name == Roles.IndependentApprover), u.PersonReference))
            .SingleOrDefaultAsync(ct);

    /// <summary>Why <paramref name="actor"/> may not decide on the request of <paramref name="requester"/>; null when they may.</summary>
    public static (string Code, string Message)? Refusal(StaffIdentity? actor, Guid? requesterId, StaffIdentity? requester)
    {
        if (actor is not { IsApprover: true })
            return (NotApprover, "Only a person holding independent second-approval authority may approve or refuse an exception.");
        if (requesterId == actor.UserId)
            return (SameAccount, "The second approver must be a different person from the one who requested the exception.");
        // A requester whose account was disabled since asking still has to be told apart from the approver.
        if (string.IsNullOrWhiteSpace(actor.PersonReference) || string.IsNullOrWhiteSpace(requester?.PersonReference))
            return (IdentityUnknown,
                "Independence cannot be established: both accounts need a recorded staff reference. Ask whoever manages staff accounts.");
        return string.Equals(actor.PersonReference, requester.PersonReference, StringComparison.OrdinalIgnoreCase)
            ? (SamePerson, "This account belongs to the same person who requested the exception.")
            : null;
    }

    /// <summary>The requester's identity even when the account is disabled.</summary>
    public static async Task<StaffIdentity?> RequesterAsync(KycDbContext db, Guid userId, CancellationToken ct) =>
        await db.Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => new StaffIdentity(u.Id, false, u.PersonReference))
            .SingleOrDefaultAsync(ct);

    /// <summary>Whether any active account could give the second approval for this requester.</summary>
    public static async Task<bool> AnyEligibleAsync(KycDbContext db, Guid requesterId, CancellationToken ct)
    {
        var requester = await RequesterAsync(db, requesterId, ct);
        if (string.IsNullOrWhiteSpace(requester?.PersonReference)) return false;
        return await db.Users.AnyAsync(u => u.IsActive && u.Id != requesterId && u.PersonReference != null
            && u.PersonReference != requester.PersonReference && u.UserRoles.Any(r => r.Role.Name == Roles.IndependentApprover), ct);
    }

    /// <summary>
    /// The cases an approver-only account may see: those waiting for a second approval, and those it has already answered.
    /// </summary>
    public static async Task<HashSet<Guid>> VisibleCasesAsync(KycDbContext db, Guid userId, CancellationToken ct)
    {
        var events = await db.DecisionEvents.AsNoTracking()
            .Where(e => e.KycSession.ReviewStatus == ReviewStatus.PENDING).OrderBy(e => e.Id).ToListAsync(ct);
        var visible = events.GroupBy(e => e.KycSessionId).Where(g => DecisionLog.PendingIn(g) is not null).Select(g => g.Key).ToHashSet();
        var actor = userId.ToString();
        visible.UnionWith(await db.DecisionEvents.AsNoTracking()
            .Where(e => e.ActorType == ActorType.SECOND_APPROVER && e.ActorId == actor).Select(e => e.KycSessionId).ToListAsync(ct));
        return visible;
    }
}
