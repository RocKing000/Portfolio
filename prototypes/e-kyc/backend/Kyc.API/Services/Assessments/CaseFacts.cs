using System.Text.Json;
using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Services.Assessments;

/// <summary>One document the case is about, with the images it holds now and the reading of exactly those images.</summary>
public sealed record CaseDocument(string Key, string? ExpectedType, bool Mandatory, IReadOnlyList<string> RequiredSides,
    IReadOnlyDictionary<string, Guid> Pages, DocumentOcrResult? Reading)
{
    /// <summary>The kind the workflow asked for; for "any supported" and legacy sessions, the kind that was read.</summary>
    public DocumentKind? Kind => Parse(ExpectedType) ?? Parse(Reading?.DocumentType);

    public bool Supplied => Pages.Count > 0;

    /// <summary>An identified-route session whose document type the server has not established. Nothing may pass on its behalf.</summary>
    public bool TypeUnconfirmed { get; init; }

    private static DocumentKind? Parse(string? type) => Enum.TryParse<DocumentKind>(type, out var k) ? k : null;
}

/// <summary>
/// What the database (including changes of the current request) says about a case. The approval gate and the assessment
/// producers both read it, so they cannot disagree about which documents and images a case holds.
/// </summary>
public sealed record CaseFacts(
    KycSession Session, WorkflowSnapshot Snapshot, IReadOnlyList<CaseDocument> Documents,
    IReadOnlyList<CapturedEvidence> Evidence, IReadOnlyList<VerificationResult> Results,
    LivenessAttempt? Liveness, IReadOnlyList<FaceComparison> Comparisons, IReadOnlyList<DocumentPortrait>? Measured = null)
{
    /// <summary>Where the holder photograph was looked for on each document.</summary>
    public IReadOnlyList<DocumentPortrait> Portraits => Measured ?? [];

    /// <summary>The attempt started last, finished or not. <see cref="Liveness"/> is this one only once it has finished.</summary>
    public LivenessAttempt? Newest { get; init; }

    public const string SingleDocumentKey = "DOCUMENT";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public CapturedEvidence? Selfie =>
        Evidence.Where(e => e.EvidenceType == EvidenceType.SELFIE).OrderByDescending(e => e.CapturedAt).FirstOrDefault();

    /// <summary>Images that still count: current and not deleted.</summary>
    public IReadOnlySet<string> HeldEvidence => Evidence.Where(e => e.DeletedAt is null).Select(e => e.Id.ToString()).ToHashSet();

    public static async Task<CaseFacts?> LoadAsync(KycDbContext db, Guid sessionId, CancellationToken ct)
    {
        await db.KycSessions.Where(s => s.Id == sessionId).LoadAsync(ct);
        await db.VerificationResults.Where(r => r.KycSessionId == sessionId).LoadAsync(ct);
        await db.CapturedEvidence.Where(e => e.KycSessionId == sessionId).LoadAsync(ct);
        await db.LivenessAttempts.Where(a => a.KycSessionId == sessionId).LoadAsync(ct);
        await db.FaceComparisons.Where(c => c.KycSessionId == sessionId).LoadAsync(ct);
        await db.DocumentPortraits.Where(p => p.KycSessionId == sessionId).LoadAsync(ct);
        await db.SessionRequirementProgress.Where(p => p.KycSessionId == sessionId).LoadAsync(ct);
        await db.DocumentOcrResults.Include(r => r.Fields).Where(r => r.KycSessionId == sessionId).LoadAsync(ct);
        await db.RouteSelections.Where(s => s.KycSessionId == sessionId).LoadAsync(ct);

        var session = db.KycSessions.Local.FirstOrDefault(s => s.Id == sessionId);
        var snapshot = session is null ? null : JsonSerializer.Deserialize<WorkflowSnapshot>(session.ConfigurationSnapshotJson, Json);
        if (session is null || snapshot is null) return null;
        // An identified route is read through the selection the server established, never through the neutral snapshot requirement.
        var routeKey = snapshot.IsRouted ? snapshot.Requirements?.FirstOrDefault()?.Key : null;
        var selection = routeKey is null ? null : db.RouteSelections.Local.Where(s => s.KycSessionId == sessionId && s.RequirementKey == routeKey)
            .OrderByDescending(s => s.Seq).FirstOrDefault();
        snapshot = Services.Identification.EffectiveRouteSnapshot.Resolve(snapshot, selection?.DocumentType);

        var evidence = db.CapturedEvidence.Local.Where(e => e.KycSessionId == sessionId && e.IsCurrent).ToList();
        var progress = db.SessionRequirementProgress.Local.Where(p => p.KycSessionId == sessionId).ToList();
        // A superseded reading is history. It is never picked up again, even where its images are still the ones held.
        var readings = db.DocumentOcrResults.Local.Where(r => r.KycSessionId == sessionId && r.IsCurrent).ToList();
        if (routeKey is not null)
        {
            // Identified route: a page counts only as undeleted, current evidence of the current selection; a reading only when it
            // was made for that selection. Intake evidence, superseded selections and the neutral row satisfy nothing.
            var held = Services.Identification.EffectiveRoute.Eligible(selection, evidence, progress).Select(e => e.Id).ToHashSet();
            evidence = evidence.Where(e => e.EvidenceType == EvidenceType.SELFIE || held.Contains(e.Id)).ToList();
            progress = progress.Where(p => p.RequirementKey != routeKey
                || (selection is not null && p.RouteSelectionId == selection.Id && p.CurrentEvidenceId is { } id && held.Contains(id))).ToList();
            readings = readings.Where(r => r.RequirementKey != routeKey || (selection is not null && r.RouteSelectionId == selection.Id)).ToList();
        }
        var comparisons = db.FaceComparisons.Local.Where(c => c.KycSessionId == sessionId && c.IsCurrent).ToList();
        if (routeKey is not null)
        {
            // A comparison speaks only for pages that count now (and this selfie); a finding that names no page must be newer than all of them.
            var pages = evidence.Where(e => e.EvidenceType != EvidenceType.SELFIE).ToList();
            var selfie = evidence.Where(e => e.EvidenceType == EvidenceType.SELFIE).OrderByDescending(e => e.CapturedAt).FirstOrDefault();
            comparisons = comparisons.Where(c => c.DocumentKey != routeKey
                || (c.SelfieEvidenceId is null || c.SelfieEvidenceId == selfie?.Id)
                && (c.DocumentEvidenceId is { } compared ? pages.Any(p => p.Id == compared)
                    : pages.Count > 0 && pages.All(p => p.CapturedAt <= c.CreatedAt))).ToList();
        }
        var documents = ResolveDocuments(snapshot, progress, readings, evidence);
        // The current attempt is the one started last, whatever became of it. Starting it ends the earlier ones, so there is no
        // falling back to an older finished attempt while a newer one is open, being measured, or expired.
        var newest = db.LivenessAttempts.Local.Where(a => a.KycSessionId == sessionId).OrderByDescending(a => a.AttemptNumber).FirstOrDefault();
        if (routeKey is not null && selection is null)
            documents = documents.Select(d => d with { TypeUnconfirmed = true }).ToList();
        return new(session, snapshot, documents, evidence,
            db.VerificationResults.Local.Where(r => r.KycSessionId == sessionId && r.IsCurrent).ToList(),
            newest is { State: LivenessAttemptState.FINAL } ? newest : null,
            comparisons,
            db.DocumentPortraits.Local.Where(p => p.KycSessionId == sessionId).ToList()) { Newest = newest };
    }

    private static IReadOnlyList<CaseDocument> ResolveDocuments(WorkflowSnapshot snapshot, List<SessionRequirementProgress> progress,
        List<DocumentOcrResult> readings, List<CapturedEvidence> evidence)
    {
        if (snapshot.Requirements is not { Count: > 0 } requirements) return Legacy(snapshot, readings, evidence);

        var pages = progress.Where(p => p.CurrentEvidenceId != null && p.Status != RequirementSideStatus.SKIPPED)
            .ToDictionary(p => (p.RequirementKey, p.SideKey), p => p.CurrentEvidenceId!.Value);
        // One entry per mandatory requirement; of an alternative group, the member the applicant actually supplied.
        var mandatory = requirements.Where(r => r.IsRequired)
            .GroupBy(r => r.AlternativeGroup ?? "\n" + r.Key)
            .Select(g => g.OrderByDescending(r => pages.Keys.Count(k => k.RequirementKey == r.Key)).ThenBy(r => r.DisplayOrder).First())
            .ToList();
        // What was supplied without being mandatory is assessed too, and never counts as one of the mandatory documents.
        var optional = requirements.Where(r => !r.IsRequired && pages.Keys.Any(k => k.RequirementKey == r.Key));

        return mandatory.Select(r => (Requirement: r, Mandatory: true)).Concat(optional.Select(r => (Requirement: r, Mandatory: false))).Select(x =>
        {
            var requirement = x.Requirement;
            var type = requirement.DocumentType.ToString();
            var reading = readings.Where(r => r.RequirementKey == requirement.Key)
                .FirstOrDefault(r => requirement.Sides.OrderBy(s => s.Sequence).Take(2).Select((s, i) => (s.SideKey, i))
                    .All(y => pages.TryGetValue((requirement.Key, y.SideKey), out var id)
                        && id == (y.i == 0 ? r.FrontEvidenceId : r.BackEvidenceId)));
            var sides = requirement.Sides.Where(s => s.IsRequired).Select(s => s.SideKey)
                .Union(DocumentAssurance.FixedPages(type)).Union(DocumentAssurance.FixedPages(reading?.DocumentType)).ToList();
            return new CaseDocument(requirement.Key, requirement.DocumentType == RequiredDocumentType.ANY_SUPPORTED ? null : type,
                x.Mandatory, sides, pages.Where(p => p.Key.RequirementKey == requirement.Key).ToDictionary(p => p.Key.SideKey, p => p.Value),
                reading);
        }).ToList();
    }

    /// <summary>A session without requirements holds one document. The workflow does not say which was expected.</summary>
    private static IReadOnlyList<CaseDocument> Legacy(WorkflowSnapshot snapshot, List<DocumentOcrResult> readings,
        List<CapturedEvidence> evidence)
    {
        if (!snapshot.Stations.Any(s => s.Key == StationKey.DOCUMENT_CAPTURE && s.IsEnabled)) return [];
        var front = evidence.FirstOrDefault(e => e.EvidenceType == EvidenceType.DOCUMENT_FRONT);
        var back = evidence.FirstOrDefault(e => e.EvidenceType == EvidenceType.DOCUMENT_BACK);
        var reading = readings.FirstOrDefault(r => r.RequirementKey == null && r.FrontEvidenceId == front?.Id);
        var pages = new Dictionary<string, Guid>();
        var passport = reading?.DocumentType == "PASSPORT";
        if (front is not null) pages[passport ? "INFO_PAGE" : "FRONT"] = front.Id;
        if (back is not null) pages[passport ? "ADDRESS_PAGE" : "BACK"] = back.Id;
        var sides = DocumentAssurance.FixedPages(reading?.DocumentType).Union(pages.Keys).DefaultIfEmpty("FRONT").ToList();
        return [new(SingleDocumentKey, null, true, sides, pages, reading)];
    }
}
