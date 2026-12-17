using Kyc.API.Services.Validation;
using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Assessments;
using Kyc.API.Services.FaceMatch;
using Kyc.API.Services.Liveness;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Services.Workflow;

/// <summary>
/// The verification models a person has reviewed and approved. Part of the code on purpose: approving one is a reviewed change,
/// never a setting. Both lists are empty, so no case can be approved automatically.
/// </summary>
public sealed record ApprovedVerificationModels(IReadOnlySet<string> Pad, IReadOnlySet<string> FaceMatch)
{
    /// <summary>Approved liveness-challenge policies and replay detectors. Both empty in the product.</summary>
    public IReadOnlySet<string> Liveness { get; init; } = new HashSet<string>();
    public IReadOnlySet<string> Injection { get; init; } = new HashSet<string>();
    /// <summary>Approved spoken-response correspondence methods (AD-3). Empty: the product has no recogniser.</summary>
    public IReadOnlySet<string> SpokenResponse { get; init; } = new HashSet<string>();

    public static readonly ApprovedVerificationModels None = new(new HashSet<string>(), new HashSet<string>());
}

/// <summary>Why a session may NOT be approved without a person. Empty only when every mandatory check really passed.</summary>
public interface IAutomatedApprovalGate
{
    Task<IReadOnlyList<string>> BlockersAsync(Guid sessionId, CancellationToken ct);
}

/// <summary>
/// Approval needs positive evidence. The absence of a review flag is not enough: each mandatory capability must have produced a
/// real, passing result from an approved model for the images the case currently holds. It reads no configuration.
/// </summary>
public sealed class AutomatedApprovalGate(KycDbContext db, ApprovedVerificationModels approved, ApprovedDocumentRoutes routes,
    DocumentCalendar calendar) : IAutomatedApprovalGate
{
    public const string Simulated = "SIMULATED_CHECK", NotPassed = "CHECK_NOT_PASSED", NoDocumentReading = "DOCUMENT_NOT_VERIFIED",
        NoSelfie = "SELFIE_MISSING", NoPad = "PAD_NOT_PASSED", NoFaceMatch = "FACE_MATCH_NOT_PASSED",
        PageMissing = "MANDATORY_PAGE_MISSING", TypeUnconfirmed = "DOCUMENT_TYPE_UNCONFIRMED";

    public async Task<IReadOnlyList<string>> BlockersAsync(Guid sessionId, CancellationToken ct)
    {
        // Loaded into the change tracker and read from it, so that results of the current request (not yet saved) count.
        await db.VerificationResults.Where(r => r.KycSessionId == sessionId).LoadAsync(ct);
        await db.CapturedEvidence.Where(e => e.KycSessionId == sessionId).LoadAsync(ct);
        await db.LivenessAttempts.Where(a => a.KycSessionId == sessionId).LoadAsync(ct);
        await db.FaceComparisons.Where(c => c.KycSessionId == sessionId).LoadAsync(ct);
        await db.SessionRequirementProgress.Where(p => p.KycSessionId == sessionId).LoadAsync(ct);

        var results = db.VerificationResults.Local.Where(r => r.KycSessionId == sessionId && r.IsCurrent).ToList();
        var evidence = db.CapturedEvidence.Local.Where(e => e.KycSessionId == sessionId && e.IsCurrent).ToList();
        var blockers = new List<string>();

        if (results.Any(r => r.IsMock)) blockers.Add(Simulated);
        // A skipped check is not a passed one.
        if (results.Any(r => r.Status != CheckStatus.PASSED)) blockers.Add(NotPassed);
        if (!results.Any(r => r.CheckType == CheckType.OCR && r.Status == CheckStatus.PASSED && !r.IsMock)) blockers.Add(NoDocumentReading);
        var facts = await CaseFacts.LoadAsync(db, sessionId, ct);
        var recorded = await AssessmentOrchestrator.LatestAsync(db, sessionId, ct);
        if (facts is not null) blockers.AddRange(AssessmentGate.Blockers(facts, recorded, approved, routes));
        blockers.AddRange(DocumentBlockers(facts, recorded));
        // The details read must satisfy the workflow field by field; a reading that "proceeds" is not enough.
        if (facts is not null) blockers.AddRange(DetailValidation.Blockers(DetailValidation.For(facts, calendar.Today())));
        if (facts is { Snapshot.IsRouted: true }) blockers.AddRange(await RouteBlockersAsync(facts, ct));

        // Routed: from here on only the selfie and the pages that count for the current selection exist.
        var routed = facts is { Snapshot.IsRouted: true };
        if (routed) evidence = facts!.Evidence.ToList();
        var selfie = evidence.Where(e => e.EvidenceType == EvidenceType.SELFIE).OrderByDescending(e => e.CapturedAt).FirstOrDefault();
        if (selfie is null)
        {
            blockers.AddRange([NoSelfie, NoPad, NoFaceMatch]);
            return blockers;
        }

        var live = db.LivenessAttempts.Local.Where(a => a.KycSessionId == sessionId)
            .OrderByDescending(a => a.AttemptNumber).FirstOrDefault();
        if (live is not { Outcome: nameof(LivenessOutcome.LIVE_CONFIRMED), PadModelId: { } pad, PadScore: { } score, PadMinimum: { } minimum }
            || live.EvidenceId != selfie.Id || !approved.Pad.Contains(pad) || !(score >= minimum))
            blockers.Add(NoPad);

        var comparisons = db.FaceComparisons.Local.Where(c => c.KycSessionId == sessionId && c.IsCurrent
            && c.Outcome != nameof(ComparisonOutcome.NOT_APPLICABLE)).ToList();
        var matched = comparisons.Count > 0 && comparisons.All(c =>
            c.Outcome == nameof(ComparisonOutcome.PASSED) && c.SelfieEvidenceId == selfie.Id
            && c.ModelId is { } model && approved.FaceMatch.Contains(model)
            && c.Score is { } s && c.Threshold is { } t && s >= t);
        // Every submitted document needs its own comparison: one that is simply absent is not a pass.
        var submitted = db.SessionRequirementProgress.Local
            .Where(p => p.KycSessionId == sessionId && p.CurrentEvidenceId != null && p.Status != RequirementSideStatus.SKIPPED
                && (!routed || evidence.Any(e => e.Id == p.CurrentEvidenceId)))
            .Select(p => p.RequirementKey).Distinct().ToList();
        if (!matched || submitted.Any(key => db.FaceComparisons.Local.All(c => c.KycSessionId != sessionId || !c.IsCurrent || c.DocumentKey != key))
            || db.FaceComparisons.Local.Any(c => c.KycSessionId == sessionId && c.IsCurrent && !ComparesHeldPages(sessionId, c, evidence)))
            blockers.Add(NoFaceMatch);

        return blockers.Distinct().ToList();
    }

    /// <summary>
    /// An identified route stands only on a completed IDENTIFIED attempt that named the selected type and primary page, made against the
    /// route catalogue this build holds. No selection, a selection without such an attempt, or a stale catalogue leaves the type
    /// unconfirmed, and nothing else (a side list, a cached reading, an assessment) can make up for it.
    /// </summary>
    private async Task<IReadOnlyList<string>> RouteBlockersAsync(CaseFacts facts, CancellationToken ct)
    {
        var key = facts.Snapshot.Requirements!.First().Key;
        var selection = db.RouteSelections.Local.Where(s => s.KycSessionId == facts.Session.Id && s.RequirementKey == key)
            .OrderByDescending(s => s.Seq).FirstOrDefault();
        if (selection is null || facts.Documents.Any(d => d.TypeUnconfirmed)) return [TypeUnconfirmed];
        var attempt = await db.IdentificationAttempts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == selection.IdentificationAttemptId, ct);
        var valid = attempt is { IsCompleted: true, Outcome: "IDENTIFIED" } && attempt.DocumentType == selection.DocumentType
            && attempt.KycSessionId == selection.KycSessionId && attempt.PageRole == Identification.RouteCatalogue.PrimaryRole(selection.DocumentType)
            && attempt.RouteCatalogueHash == Identification.RouteCatalogue.Hash;
        if (!valid) return [TypeUnconfirmed];
        // Every page that counts must rest on its own completed identification of that type and page.
        foreach (var page in facts.Evidence.Where(e => e.RouteSelectionId == selection.Id))
        {
            var own = await db.IdentificationAttempts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == page.IdentificationAttemptId, ct);
            if (own is not { IsCompleted: true, Outcome: "IDENTIFIED" } || own.EvidenceId != page.Id || own.KycSessionId != page.KycSessionId
                || own.DocumentType != selection.DocumentType || own.PageRole != page.SideKey)
                return [TypeUnconfirmed];
        }
        return [];
    }

    /// <summary>
    /// A comparison speaks only for the images its document holds now: after a recapture the old result counts for nothing.
    /// A finding that names no image (no portrait expected) must be newer than every page it could have looked at.
    /// </summary>
    private bool ComparesHeldPages(Guid sessionId, Entities.FaceComparison comparison, IReadOnlyList<Entities.CapturedEvidence> current)
    {
        var rows = db.SessionRequirementProgress.Local.Where(p => p.KycSessionId == sessionId).ToList();
        var held = rows.Where(p => p.RequirementKey == comparison.DocumentKey && p.Status != RequirementSideStatus.SKIPPED)
            .Select(p => p.CurrentEvidenceId).ToHashSet();
        // Without requirement rows the session has a single document: whatever front and back are current.
        var pages = current.Where(e => e.EvidenceType is EvidenceType.DOCUMENT_FRONT or EvidenceType.DOCUMENT_BACK
            && (rows.Count == 0 || held.Contains(e.Id))).ToList();
        if (comparison.DocumentEvidenceId is { } compared) return pages.Any(p => p.Id == compared);
        return comparison.Outcome == nameof(ComparisonOutcome.NOT_APPLICABLE)
            && pages.Count > 0 && pages.All(p => p.CapturedAt <= comparison.CreatedAt);
    }

    /// <summary>Every mandatory document and page, each on its own evidence: present, read, and passed by an approved route.</summary>
    private IReadOnlyList<string> DocumentBlockers(CaseFacts? facts, IReadOnlyDictionary<string, AssessmentRecord> recorded)
    {
        var blockers = new HashSet<string>();
        var required = new List<RequiredPage>();
        // A session without requirements defines no mandatory document: nothing can be shown to have passed.
        var documents = facts?.Snapshot.Requirements is null ? [] : facts.Documents.Where(d => d.Mandatory).ToList();
        foreach (var document in documents)
        {
            var requirement = facts!.Snapshot.Requirements!.Single(r => r.Key == document.Key);
            required.AddRange(document.RequiredSides.Select(s => new RequiredPage(document.Key, requirement.DocumentType.ToString(), s)));
            if (document.RequiredSides.Any(s => !document.Pages.ContainsKey(s))) blockers.Add(PageMissing);
            if (document.Reading is not { IsMock: false, RecommendedAction: "PROCEED" } reading
                || (document.ExpectedType is { } expected && reading.DocumentType != expected)
                || DocumentAssurance.ReviewReasons(reading).Any())
                blockers.Add(NoDocumentReading);
        }

        var assessments = facts is null || documents.Count == 0 ? [] : AssessmentGate.Documents(facts, recorded, routes);
        blockers.UnionWith(DocumentAssurance.Blockers(required, assessments, routes));
        return blockers.ToList();
    }
}
