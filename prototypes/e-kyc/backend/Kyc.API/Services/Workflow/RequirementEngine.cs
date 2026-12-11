using Kyc.API.Models;

namespace Kyc.API.Services.Workflow;

/// <summary>Progress of one side of one requirement, as stored in <c>SessionRequirementProgress</c>.</summary>
public sealed record SideProgress(string RequirementKey, string SideKey, RequirementSideStatus Status, int AttemptsUsed);

public enum RequirementState { NOT_STARTED, IN_PROGRESS, COMPLETE, NEEDS_RECAPTURE, FAILED, NOT_NEEDED, SKIPPED, UNVERIFIED }

public sealed record SideState(string SideKey, string Label, bool IsRequired, RequirementSideStatus Status, int AttemptsUsed);

public sealed record RequirementEvaluationItem(
    RequirementSnapshot Requirement, RequirementState State, IReadOnlyList<SideState> Sides, bool Mandatory);

public sealed record NextCapture(string RequirementKey, string SideKey);

public sealed record RequirementEvaluation(
    IReadOnlyList<RequirementEvaluationItem> Items, NextCapture? Next, bool Satisfied, bool Blocked, int PercentComplete,
    bool Settled = true, NextCapture? NextOptional = null)
{
    // Satisfied = every MANDATORY requirement is complete (or not needed). Settled = Satisfied and every optional requirement is resolved
    // (complete, skipped, not needed or out of attempts): only then may the Document Capture station complete.
}

public sealed record CaptureDecision(bool Allowed, string? Code, string? Message)
{
    public static readonly CaptureDecision Ok = new(true, null, null);
    public static CaptureDecision Refuse(string code, string message) => new(false, code, message);
}

/// <summary>
/// Pure, deterministic rules for requirement-driven capture. Everything is computed from the session snapshot and the
/// per-side progress rows: evidence captured for one requirement or side never satisfies another, and an alternative
/// group is satisfied by exactly one complete member (the others stop being outstanding).
/// </summary>
public static class RequirementEngine
{
    public static RequirementEvaluation Evaluate(WorkflowSnapshot snapshot, IReadOnlyCollection<SideProgress> progress)
    {
        var requirements = snapshot.Requirements ?? [];
        var lookup = progress.ToDictionary(p => (p.RequirementKey, p.SideKey));

        // 1. Raw state per requirement.
        var raw = requirements.OrderBy(r => r.DisplayOrder).ToDictionary(r => r.Key, r => RawState(r, lookup));

        // 2. Alternative groups: a complete member satisfies the group, every other member is NOT_NEEDED.
        var final = new Dictionary<string, RequirementState>(raw);
        foreach (var g in requirements.Where(r => r.AlternativeGroup is not null).GroupBy(r => r.AlternativeGroup!))
        {
            // A complete member satisfies the group; so does one held for a person (nothing more is asked of the applicant).
            var ordered = g.OrderBy(r => r.DisplayOrder).ToList();
            var winner = ordered.FirstOrDefault(r => raw[r.Key] == RequirementState.COMPLETE)
                ?? ordered.FirstOrDefault(r => raw[r.Key] == RequirementState.UNVERIFIED);
            if (winner is not null)
            {
                // An unverified member stays marked as such: an alternative covering it does not make it verified.
                foreach (var m in g.Where(m => m.Key != winner.Key && final[m.Key] is not (RequirementState.SKIPPED or RequirementState.UNVERIFIED)))
                    final[m.Key] = RequirementState.NOT_NEEDED;
                continue;
            }
            // Merely starting or attempting a member never satisfies the group: only a COMPLETE member does.
        }

        var items = requirements.OrderBy(r => r.DisplayOrder).Select(r => new RequirementEvaluationItem(
            r, final[r.Key],
            r.Sides.OrderBy(s => s.Sequence).Select(s =>
            {
                lookup.TryGetValue((r.Key, s.SideKey), out var p);
                return new SideState(s.SideKey, s.Label, s.IsRequired, p?.Status ?? RequirementSideStatus.PENDING, p?.AttemptsUsed ?? 0);
            }).ToList(),
            r.IsRequired)).ToList();

        // 3. Outstanding = mandatory requirement not complete and not made unnecessary by an alternative.
        // An unverified requirement is held for a person: the applicant has nothing left to do for it.
        var outstanding = items.Where(i => i.Mandatory
            && i.State is not (RequirementState.COMPLETE or RequirementState.NOT_NEEDED or RequirementState.UNVERIFIED)).ToList();
        // A group whose members are all optional never blocks; a mandatory group is outstanding until one member completes.
        // Blocked: a mandatory requirement can no longer be completed and no alternative is left to try.
        var blocked = outstanding.Any(i => i.State == RequirementState.FAILED &&
            !items.Any(o => o != i && SameGroupAs(o, i) && o.State is not (RequirementState.FAILED or RequirementState.NOT_NEEDED)));
        var satisfied = outstanding.Count == 0;

        var next = PickNext(items, outstanding.Where(i => i.State != RequirementState.FAILED).ToList());
        var optionalOpen = items.Where(i => !i.Mandatory && i.State is not (RequirementState.COMPLETE or RequirementState.NOT_NEEDED
            or RequirementState.SKIPPED or RequirementState.FAILED or RequirementState.UNVERIFIED)).ToList();
        var nextOptional = satisfied ? PickNext(items, optionalOpen) : null;

        var requiredSides = items.Where(i => i.Mandatory && i.State != RequirementState.NOT_NEEDED)
            .SelectMany(i => i.Sides.Where(s => s.IsRequired)).ToList();
        // Percentage over the sides that still matter (alternatives not chosen do not dilute progress).
        var total = requiredSides.Count;
        var done = requiredSides.Count(s => IsCaptured(s.Status));
        var percent = satisfied ? 100 : total == 0 ? 0 : (int)Math.Round(100.0 * done / total);
        return new(items, next, satisfied, blocked, percent, satisfied && optionalOpen.Count == 0, nextOptional);
    }

    /// <summary>Whether a capture for the given requirement side is allowed right now.</summary>
    public static CaptureDecision CanCapture(WorkflowSnapshot snapshot, IReadOnlyCollection<SideProgress> progress, string requirementKey, string sideKey)
    {
        var requirement = snapshot.Requirements?.FirstOrDefault(r => r.Key == requirementKey);
        if (requirement is null) return CaptureDecision.Refuse("REQUIREMENT_NOT_IN_WORKFLOW", "This document is not part of the journey.");
        var side = requirement.Sides.FirstOrDefault(s => s.SideKey == sideKey);
        if (side is null) return CaptureDecision.Refuse("SIDE_NOT_IN_REQUIREMENT", "This side is not part of the document.");

        var evaluation = Evaluate(snapshot, progress);
        var item = evaluation.Items.Single(i => i.Requirement.Key == requirementKey);
        if (item.State == RequirementState.NOT_NEEDED)
            return CaptureDecision.Refuse("ALTERNATIVE_ALREADY_CHOSEN", "Another accepted document already covers this requirement.");
        if (item.State == RequirementState.SKIPPED)
            return CaptureDecision.Refuse("REQUIREMENT_SKIPPED", "This optional document was skipped.");
        if (item.State == RequirementState.FAILED)
            return CaptureDecision.Refuse("ATTEMPTS_EXHAUSTED", "No attempts are left for this document.");
        if (item.State == RequirementState.UNVERIFIED)
            return CaptureDecision.Refuse("SIDE_LOCKED", "A person will check this document.");

        // Cross-requirement order: every mandatory requirement ordered before this one must be complete (or made unnecessary by an
        // alternative). Members of the same alternative group do not block one another: the applicant may choose either.
        foreach (var earlier in evaluation.Items.Where(i => i.Mandatory && i.Requirement.DisplayOrder < requirement.DisplayOrder
                     && i.State is not (RequirementState.COMPLETE or RequirementState.NOT_NEEDED or RequirementState.UNVERIFIED)))
        {
            if (earlier.Requirement.AlternativeGroup is not null && earlier.Requirement.AlternativeGroup == requirement.AlternativeGroup) continue;
            return earlier.State == RequirementState.FAILED
                ? CaptureDecision.Refuse("REQUIREMENT_BLOCKED", $"{earlier.Requirement.Name} could not be completed.")
                : CaptureDecision.Refuse("REQUIREMENT_OUT_OF_ORDER", $"Complete {earlier.Requirement.Name} first.");
        }

        var state = item.Sides.Single(s => s.SideKey == sideKey);
        if (state.AttemptsUsed >= requirement.MaxAttempts)
            return CaptureDecision.Refuse("ATTEMPTS_EXHAUSTED", "No attempts are left for this document side.");

        switch (state.Status)
        {
            case RequirementSideStatus.NEEDS_RECAPTURE:
                return CaptureDecision.Ok;
            case RequirementSideStatus.CAPTURED or RequirementSideStatus.VERIFIED:
                return requirement.RecaptureAllowed
                    ? CaptureDecision.Ok
                    : CaptureDecision.Refuse("RECAPTURE_NOT_ALLOWED", "This document cannot be recaptured.");
            case RequirementSideStatus.MANUAL_REVIEW or RequirementSideStatus.FAILED:
                return CaptureDecision.Refuse("SIDE_LOCKED", "This side is waiting for a reviewer.");
        }

        // PENDING: every earlier mandatory side of this requirement must be done first (no skipping ahead).
        foreach (var earlier in item.Sides.TakeWhile(s => s.SideKey != sideKey))
            if (earlier.IsRequired && !IsCaptured(earlier.Status))
                return CaptureDecision.Refuse("WRONG_SIDE_ORDER", $"Capture {earlier.Label} first.");
        return CaptureDecision.Ok;
    }

    /// <summary>
    /// Whether the applicant may skip this requirement. Only optional requirements (members of an optional alternative group are skipped
    /// together by the caller) that are not already complete, not needed or skipped. Skipping never deletes evidence.
    /// </summary>
    public static CaptureDecision CanSkip(WorkflowSnapshot snapshot, IReadOnlyCollection<SideProgress> progress, string requirementKey)
    {
        var requirement = snapshot.Requirements?.FirstOrDefault(r => r.Key == requirementKey);
        if (requirement is null) return CaptureDecision.Refuse("REQUIREMENT_NOT_IN_WORKFLOW", "This document is not part of the journey.");
        var members = requirement.AlternativeGroup is null ? [requirement] : snapshot.Requirements!.Where(r => r.AlternativeGroup == requirement.AlternativeGroup).ToList();
        if (members.Any(m => m.IsRequired))
            return CaptureDecision.Refuse("MANDATORY_CANNOT_BE_SKIPPED", "This document is required and cannot be skipped.");
        var state = Evaluate(snapshot, progress).Items.Single(i => i.Requirement.Key == requirementKey).State;
        return state switch
        {
            RequirementState.COMPLETE => CaptureDecision.Refuse("REQUIREMENT_ALREADY_COMPLETE", "This document is already complete."),
            RequirementState.NOT_NEEDED => CaptureDecision.Refuse("ALTERNATIVE_ALREADY_CHOSEN", "Another accepted document already covers this requirement."),
            RequirementState.SKIPPED => CaptureDecision.Refuse("REQUIREMENT_ALREADY_SKIPPED", "This document was already skipped."),
            RequirementState.FAILED => CaptureDecision.Refuse("ATTEMPTS_EXHAUSTED", "No attempts are left for this document."),
            RequirementState.UNVERIFIED => CaptureDecision.Refuse("SIDE_LOCKED", "A person will check this document."),
            _ => CaptureDecision.Ok,
        };
    }

    /// <summary>
    /// First candidate by display order, except that a not-yet-started member of an alternative group yields to a sibling the
    /// applicant has already started (so the screen keeps asking for the document they are working on).
    /// </summary>
    private static NextCapture? PickNext(IReadOnlyList<RequirementEvaluationItem> all, IReadOnlyList<RequirementEvaluationItem> candidates)
    {
        var ordered = candidates.Where(c => NextSide(c) is not null).ToList();
        var pick = ordered.FirstOrDefault(c => !(c.State == RequirementState.NOT_STARTED && c.Requirement.AlternativeGroup is not null
                && all.Any(o => o != c && SameGroupAs(o, c) && o.State is RequirementState.IN_PROGRESS or RequirementState.NEEDS_RECAPTURE)))
            ?? ordered.FirstOrDefault();
        return pick is null ? null : new(pick.Requirement.Key, NextSide(pick)!);
    }

    public static bool IsDone(RequirementSideStatus s) => s is RequirementSideStatus.CAPTURED or RequirementSideStatus.VERIFIED;

    /// <summary>The applicant has provided it: either usable for verification, or held for a person.</summary>
    public static bool IsCaptured(RequirementSideStatus s) => IsDone(s) || s == RequirementSideStatus.MANUAL_REVIEW;

    private static RequirementState RawState(RequirementSnapshot r, Dictionary<(string, string), SideProgress> lookup)
    {
        var sides = r.Sides.OrderBy(s => s.Sequence).Select(s =>
        {
            lookup.TryGetValue((r.Key, s.SideKey), out var p);
            return (Side: s, Progress: p);
        }).ToList();

        if (sides.Any(x => x.Progress is { Status: RequirementSideStatus.SKIPPED })) return RequirementState.SKIPPED;
        var requiredSides = sides.Where(x => x.Side.IsRequired).ToList();
        if (sides.Any(x => x.Progress is { Status: RequirementSideStatus.MANUAL_REVIEW })
            && requiredSides.All(x => x.Progress is not null && IsCaptured(x.Progress.Status))) return RequirementState.UNVERIFIED;
        if (requiredSides.All(x => x.Progress is not null && IsDone(x.Progress.Status))) return RequirementState.COMPLETE;
        // A mandatory side that needs a retake but has used every attempt (or was marked FAILED) cannot be completed any more.
        if (sides.Any(x => x.Side.IsRequired && x.Progress is { } p &&
            (p.Status == RequirementSideStatus.FAILED || (p.Status == RequirementSideStatus.NEEDS_RECAPTURE && p.AttemptsUsed >= r.MaxAttempts))))
            return RequirementState.FAILED;
        if (sides.Any(x => x.Progress is { Status: RequirementSideStatus.NEEDS_RECAPTURE })) return RequirementState.NEEDS_RECAPTURE;
        if (sides.Any(x => x.Progress is { AttemptsUsed: > 0 } or { Status: not RequirementSideStatus.PENDING })) return RequirementState.IN_PROGRESS;
        return RequirementState.NOT_STARTED;
    }

    private static string? NextSide(RequirementEvaluationItem item)
    {
        // A side waiting for recapture comes first; otherwise the first mandatory side that is not done.
        var recapture = item.Sides.FirstOrDefault(s => s.Status == RequirementSideStatus.NEEDS_RECAPTURE);
        if (recapture is not null) return recapture.SideKey;
        return item.Sides.FirstOrDefault(s => s.IsRequired && !IsCaptured(s.Status))?.SideKey;
    }

    private static bool SameGroupAs(RequirementEvaluationItem a, RequirementEvaluationItem b) =>
        a.Requirement.AlternativeGroup is not null && a.Requirement.AlternativeGroup == b.Requirement.AlternativeGroup;
}
