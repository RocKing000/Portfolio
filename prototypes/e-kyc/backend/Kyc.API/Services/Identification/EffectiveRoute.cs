using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Models;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Services.Identification;

/// <summary>What a requirement of an identified journey actually needs and holds right now.</summary>
public sealed record EffectiveRouteState(
    DocumentRouteSelection? Selection, IReadOnlyList<string> RequiredRoles, IReadOnlyDictionary<string, CapturedEvidence> HeldPages,
    bool HasNeutralIntakeOnly)
{
    public bool HasRoute => Selection is not null;
    public IReadOnlyList<string> MissingRoles => RequiredRoles.Where(r => !HeldPages.ContainsKey(r)).ToList();
    /// <summary>True only when a route is selected and every one of its required pages is held by current, undeleted evidence
    /// that belongs to that selection. Intake evidence, superseded evidence and another selection's pages never count.</summary>
    public bool Complete => HasRoute && MissingRoles.Count == 0;
}

/// <summary>
/// The authoritative answer to "which pages of an identified route count". Every consumer (gate, assessments, review, overview,
/// verification, face match) goes through <see cref="Eligible"/>, directly or through <see cref="LoadAsync"/>.
/// </summary>
public static class EffectiveRoute
{
    public static async Task<DocumentRouteSelection?> CurrentSelectionAsync(KycDbContext db, Guid sessionId, string requirementKey, CancellationToken ct) =>
        await db.RouteSelections.AsNoTracking().Where(s => s.KycSessionId == sessionId && s.RequirementKey == requirementKey)
            .OrderByDescending(s => s.Seq).FirstOrDefaultAsync(ct);

    /// <summary>
    /// A page counts only when all of this holds: it belongs to the current selection of this session and requirement, it is current,
    /// not deleted, not an intake copy, has identification provenance, is a page the route asks for, and the requirement's progress
    /// (of the same selection) points at it. Anything missing or inconsistent excludes it.
    /// </summary>
    public static IEnumerable<CapturedEvidence> Eligible(DocumentRouteSelection? selection, IEnumerable<CapturedEvidence> evidence,
        IEnumerable<SessionRequirementProgress> progress)
    {
        if (selection is null) return [];
        var roles = RouteCatalogue.RolesFor(selection.DocumentType);
        var held = progress.Where(p => p.KycSessionId == selection.KycSessionId && p.RequirementKey == selection.RequirementKey
                && p.RouteSelectionId == selection.Id && p.CurrentEvidenceId != null && p.Status != RequirementSideStatus.SKIPPED)
            .Select(p => (p.SideKey, p.CurrentEvidenceId!.Value)).ToHashSet();
        return evidence.Where(e => e.KycSessionId == selection.KycSessionId && e.RequirementKey == selection.RequirementKey
            && e.RouteSelectionId == selection.Id && e.IsCurrent && e.DeletedAt == null && e.EvidenceType != EvidenceType.DOCUMENT_INTAKE
            && e.IdentificationAttemptId != null && e.SideKey is not null && roles.Contains(e.SideKey) && held.Contains((e.SideKey, e.Id)));
    }

    public static async Task<EffectiveRouteState> LoadAsync(KycDbContext db, Guid sessionId, string requirementKey, CancellationToken ct)
    {
        var selection = await CurrentSelectionAsync(db, sessionId, requirementKey, ct);
        var evidence = await db.CapturedEvidence.AsNoTracking()
            .Where(e => e.KycSessionId == sessionId && e.RequirementKey == requirementKey && e.DeletedAt == null).ToListAsync(ct);
        if (selection is null)
            return new(null, [], new Dictionary<string, CapturedEvidence>(), evidence.Any(e => e.IsCurrent && e.EvidenceType == EvidenceType.DOCUMENT_INTAKE));
        var progress = await db.SessionRequirementProgress.AsNoTracking()
            .Where(p => p.KycSessionId == sessionId && p.RequirementKey == requirementKey).ToListAsync(ct);
        var held = Eligible(selection, evidence, progress)
            .GroupBy(e => e.SideKey!).ToDictionary(g => g.Key, g => g.OrderByDescending(e => e.Attempt).First());
        return new(selection, RouteCatalogue.RolesFor(selection.DocumentType), held, false);
    }
}
