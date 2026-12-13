using System.Text.Json;
using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Models;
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
public sealed class AutomatedApprovalGate(KycDbContext db, ApprovedVerificationModels approved, ApprovedDocumentRoutes routes)
    : IAutomatedApprovalGate
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public const string Simulated = "SIMULATED_CHECK", NotPassed = "CHECK_NOT_PASSED", NoDocumentReading = "DOCUMENT_NOT_VERIFIED",
        NoSelfie = "SELFIE_MISSING", NoPad = "PAD_NOT_PASSED", NoFaceMatch = "FACE_MATCH_NOT_PASSED",
        PageMissing = "MANDATORY_PAGE_MISSING";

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
        blockers.AddRange(await DocumentBlockersAsync(sessionId, ct));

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
            .Where(p => p.KycSessionId == sessionId && p.CurrentEvidenceId != null && p.Status != RequirementSideStatus.SKIPPED)
            .Select(p => p.RequirementKey).Distinct().ToList();
        if (!matched || submitted.Any(key => db.FaceComparisons.Local.All(c => c.KycSessionId != sessionId || !c.IsCurrent || c.DocumentKey != key))
            || db.FaceComparisons.Local.Any(c => c.KycSessionId == sessionId && c.IsCurrent && !ComparesHeldPages(sessionId, c, evidence)))
            blockers.Add(NoFaceMatch);

        return blockers.Distinct().ToList();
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
    private async Task<IReadOnlyList<string>> DocumentBlockersAsync(Guid sessionId, CancellationToken ct)
    {
        await db.KycSessions.Where(s => s.Id == sessionId).LoadAsync(ct);
        await db.DocumentOcrResults.Include(r => r.Fields).Where(r => r.KycSessionId == sessionId).LoadAsync(ct);
        var session = db.KycSessions.Local.FirstOrDefault(s => s.Id == sessionId);
        var snapshot = session is null ? null : JsonSerializer.Deserialize<WorkflowSnapshot>(session.ConfigurationSnapshotJson, Json);
        var pages = db.SessionRequirementProgress.Local
            .Where(p => p.KycSessionId == sessionId && p.CurrentEvidenceId != null && p.Status != RequirementSideStatus.SKIPPED)
            .ToDictionary(p => (p.RequirementKey, p.SideKey), p => p.CurrentEvidenceId!.Value);
        var readings = db.DocumentOcrResults.Local.Where(r => r.KycSessionId == sessionId).ToList();
        var blockers = new List<string>();
        var required = new List<RequiredPage>();

        // One entry per mandatory requirement; of an alternative group, the member the applicant actually supplied.
        var mandatory = (snapshot?.Requirements ?? []).Where(r => r.IsRequired)
            .GroupBy(r => r.AlternativeGroup ?? "\n" + r.Key)
            .Select(g => g.OrderByDescending(r => pages.Keys.Count(k => k.RequirementKey == r.Key)).ThenBy(r => r.DisplayOrder).First());
        foreach (var requirement in mandatory)
        {
            var type = requirement.DocumentType.ToString();
            var reading = readings.Where(r => r.RequirementKey == requirement.Key)
                .FirstOrDefault(r => requirement.Sides.OrderBy(s => s.Sequence).Take(2).Select((s, i) => (s.SideKey, i))
                    .All(x => pages.TryGetValue((requirement.Key, x.SideKey), out var id)
                        && id == (x.i == 0 ? r.FrontEvidenceId : r.BackEvidenceId)));
            var sides = requirement.Sides.Where(s => s.IsRequired).Select(s => s.SideKey)
                .Union(DocumentAssurance.FixedPages(type)).Union(DocumentAssurance.FixedPages(reading?.DocumentType)).ToList();
            required.AddRange(sides.Select(s => new RequiredPage(requirement.Key, type, s)));
            if (sides.Any(s => !pages.ContainsKey((requirement.Key, s)))) blockers.Add(PageMissing);
            if (reading is not { IsMock: false, RecommendedAction: "PROCEED" }
                || (requirement.DocumentType != RequiredDocumentType.ANY_SUPPORTED && reading.DocumentType != type)
                || DocumentAssurance.ReviewReasons(reading).Any())
                blockers.Add(NoDocumentReading);
        }

        // No component assesses authenticity yet. A route added later has to supply its results here.
        blockers.AddRange(DocumentAssurance.Blockers(required, [], routes));
        return blockers.Distinct().ToList();
    }
}
