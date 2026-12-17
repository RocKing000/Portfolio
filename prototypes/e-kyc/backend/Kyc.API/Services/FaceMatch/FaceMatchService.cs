using System.Security.Cryptography;
using System.Text;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs.Processing;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services.FaceMatch;

public sealed record FaceMatchRun(FaceMatchOutcome Outcome, IReadOnlyList<FaceComparison> Comparisons, bool ModelAvailable, string? DetectorId);

/// <summary>
/// Compares the selfie with the portrait of every submitted identity document, each on its own.
/// * Portrait extraction needs no selfie, so it can run while the applicant is still doing the liveness challenge.
/// * Evidence reads are session-bound, hash-checked and written to the session's event log.
/// * Images are held in memory for one call only. Nothing biometric is persisted: rows reference evidence by id and hash.
/// * A response that does not name exactly the bytes that were sent is refused. A technical failure is never a pass.
/// </summary>
public sealed class FaceMatchService(KycDbContext db, IProcessingClient processing, IEvidenceStorage storage,
    IOptions<FaceMatchOptions> options, TimeProvider clock, ILogger<FaceMatchService> logger)
{
    public const string ContractVersion = "face-match-outcome/2.0";
    private const string ExtractorVersion = "face-match-observation/1.1";
    private const string LegacyDocumentKey = "DOCUMENT";
    private static readonly HashSet<string> CardsWithEitherSide = new(StringComparer.Ordinal) { "AADHAAR", "PAN", "DRIVING_LICENSE", "VOTER_ID" };
    private FaceMatchOptions O => options.Value;

    public bool Enabled => O.Enabled;

    private sealed record Document(string Key, string Type, IReadOnlyList<CapturedEvidence> Pages);
    private sealed record Extraction(DocumentPortrait Portrait, FaceMatchAssessResponse? Response);

    /// <summary>
    /// Measures each document's portrait ahead of the selfie. Safe to repeat; a document that fails is recorded as failed and
    /// tried again next time. With <paramref name="save"/> it saves as it goes, so partial completion survives a restart;
    /// inside a station the rows are committed with the station's result instead.
    /// </summary>
    public async Task<int> PreparePortraitsAsync(KycSession session, Action<object> audit, CancellationToken ct, bool save = true,
        string? correlationId = null)
    {
        var documents = await DocumentsAsync(session.Id, ct);
        var ready = 0;
        foreach (var d in documents)
        {
            var read = await ReadPagesAsync(session.Id, d, audit, ct);
            if (read is null) continue;
            var (extraction, _) = await ExtractAsync(session, d, read, correlationId, ct);
            Clear(read);
            if (save) await db.SaveChangesAsync(ct);
            if (extraction is not null) ready++;
        }
        return ready;
    }

    /// <summary>
    /// Compares every document with the selfie. Rows are added to the change tracker and committed with the station result, so
    /// an interrupted request leaves nothing half decided.
    /// </summary>
    public async Task<FaceMatchRun> RunAsync(StationExecutionContext ctx, string requestId, CancellationToken ct)
    {
        var session = ctx.Session;
        var selfieMeta = await ctx.FindEvidenceAsync(EvidenceType.SELFIE, ct)
            ?? throw new WorkflowViolationException("EVIDENCE_MISSING", "Selfie image is missing.");
        void Audit(object data) => ctx.Runtime.RecordActivity(KycEventType.FACE_MATCH_EVIDENCE_READ, "Evidence read for face matching", data);

        var selfie = await ReadBoundAsync(session.Id, selfieMeta, [EvidenceType.SELFIE], Audit, ct);
        var documents = await DocumentsAsync(session.Id, ct);
        var rows = new List<FaceComparison>();
        var modelAvailable = false;
        string? detector = null;

        var existing = await db.FaceComparisons.Where(c => c.KycSessionId == session.Id).ToListAsync(ct);
        foreach (var old in existing) old.IsCurrent = false;

        var index = 0;
        foreach (var d in documents)
        {
            index++;
            var row = NewRow(session.Id, d, selfieMeta);
            var pages = selfie is null ? null : await ReadPagesAsync(session.Id, d, Audit, ct);
            if (selfie is null || pages is null)
            {
                Finish(row, ComparisonOutcome.UNAVAILABLE, FaceMatchReasons.EvidenceUnavailable, retryable: true);
                rows.Add(Add(row));
                continue;
            }

            var (extraction, failure) = await ExtractAsync(session, d, pages, requestId, ct);
            if (extraction is null)
            {
                Finish(row, ComparisonOutcome.UNAVAILABLE, failure!, retryable: failure != FaceMatchReasons.ImageUnreadable);
                rows.Add(Add(row));
                Clear(pages);
                continue;
            }

            var portrait = extraction.Portrait;
            detector ??= portrait.DetectorId;
            row.PortraitId = portrait.Id;
            row.DocumentEvidenceId = portrait.PortraitEvidenceId;
            row.DocumentEvidenceSha256 = portrait.PortraitEvidenceSha256;
            var status = Enum.Parse<PortraitStatus>(portrait.Status);

            if (status != PortraitStatus.FOUND)
            {
                if (status == PortraitStatus.NOT_FOUND)
                    Finish(row, O.NoPortraitDocumentTypes.Contains(d.Type, StringComparer.OrdinalIgnoreCase)
                        ? ComparisonOutcome.NOT_APPLICABLE : ComparisonOutcome.NO_PORTRAIT, FaceMatchReasons.PortraitNotFound);
                else if (status is PortraitStatus.UNREADABLE or PortraitStatus.FAILED)
                    Finish(row, ComparisonOutcome.UNAVAILABLE, portrait.ReasonCode!, retryable: status == PortraitStatus.FAILED);
                else
                    Finish(row, ComparisonOutcome.INCONCLUSIVE, portrait.ReasonCode!);
                rows.Add(Add(row));
                Clear(pages);
                continue;
            }

            var page = pages.Single(p => p.Meta.Id == portrait.PortraitEvidenceId);
            var key = Key(session.Id, d.Key, $"{page.Meta.Id:N}:{page.Meta.Sha256}", $"{selfieMeta.Id:N}:{selfieMeta.Sha256}");
            var earlier = existing.FirstOrDefault(c => c.IdempotencyKey == key);
            if (earlier is not null)
            {
                // The same images under the same model, threshold and policy: the recorded answer stands.
                earlier.IsCurrent = true;
                rows.Add(earlier);
                Clear(pages);
                continue;
            }

            var (response, error) = await CallAsync(new FaceMatchAssessRequest($"{requestId}-D{index}", d.Type,
                [Payload(page.Bytes)], Payload(selfie)), ct);
            if (response is not null && !Belongs(response, [page.Meta.Sha256], selfieMeta.Sha256))
            {
                logger.LogError("Face-match response for session {Session} did not match the images sent", session.Reference);
                (response, error) = (null, FaceMatchReasons.InvalidResponse);
            }

            if (response is null)
                Finish(row, error == FaceMatchReasons.ImageUnreadable ? ComparisonOutcome.INCONCLUSIVE : ComparisonOutcome.UNAVAILABLE, error!,
                    retryable: error != FaceMatchReasons.ImageUnreadable);
            else
            {
                modelAvailable |= response.Embedder.Available;
                var decision = FaceMatchPolicy.Compare(response, O);
                row.ModelId = response.Embedder.ModelId;
                row.ModelVersion = response.Embedder.ModelVersion;
                row.Score = decision.Score;
                row.Threshold = decision.Score is null ? null : O.CalibratedThreshold;
                row.ThresholdVersion = decision.Score is null ? null : O.ThresholdEvaluationId;
                Finish(row, decision.Outcome, decision.Reason);
                // Only a real answer is remembered; "no model yet" must be re-evaluated once there is one.
                if (decision.Score is not null) row.IdempotencyKey = key;
            }
            rows.Add(Add(row));
            Clear(pages);
        }
        if (selfie is not null) Array.Clear(selfie);

        var outcome = FaceMatchPolicy.Combine(rows.Select(r => (Enum.Parse<ComparisonOutcome>(r.Outcome), r.ReasonCode)).ToList());
        return new(outcome, rows, modelAvailable, detector);

        FaceComparison Add(FaceComparison r) { db.FaceComparisons.Add(r); return r; }
    }

    // documents

    /// <summary>Every identity document the applicant actually submitted: each completed requirement, or the single document.</summary>
    private async Task<List<Document>> DocumentsAsync(Guid sessionId, CancellationToken ct)
    {
        await db.DocumentOcrResults.Where(r => r.KycSessionId == sessionId).LoadAsync(ct);
        await db.CapturedEvidence.Where(e => e.KycSessionId == sessionId).LoadAsync(ct);
        await db.SessionRequirementProgress.Where(p => p.KycSessionId == sessionId).LoadAsync(ct);
        var ocr = db.DocumentOcrResults.Local.Where(r => r.KycSessionId == sessionId && r.IsCurrent).OrderByDescending(r => r.CreatedAt).ToList();
        var evidence = db.CapturedEvidence.Local.Where(e => e.KycSessionId == sessionId && e.IsCurrent
            && e.EvidenceType is EvidenceType.DOCUMENT_FRONT or EvidenceType.DOCUMENT_BACK).ToList();
        var progress = db.SessionRequirementProgress.Local.Where(p => p.KycSessionId == sessionId).ToList();
        // Identified route: only the pages that count for the current selection may supply a portrait.
        foreach (var requirementKey in await db.RouteSelections.Where(s => s.KycSessionId == sessionId).Select(s => s.RequirementKey).Distinct().ToListAsync(ct))
        {
            var selection = await Identification.EffectiveRoute.CurrentSelectionAsync(db, sessionId, requirementKey, ct);
            var held = Identification.EffectiveRoute.Eligible(selection, evidence, progress).Select(e => e.Id).ToHashSet();
            evidence = evidence.Where(e => e.RequirementKey != requirementKey || held.Contains(e.Id)).ToList();
            progress = progress.Where(p => p.RequirementKey != requirementKey || p.CurrentEvidenceId is { } id && held.Contains(id)).ToList();
            ocr = ocr.Where(r => r.RequirementKey != requirementKey || r.RouteSelectionId == selection?.Id).ToList();
        }

        // The passport address page is never a portrait target: it is not read, sent or measured. A back page is used only for
        // card types known not to be a passport, so an unclassified document is searched on its first page alone.
        static IReadOnlyList<CapturedEvidence> PortraitPages(IEnumerable<CapturedEvidence> e, params string[] types)
        {
            var backAllowed = types.All(CardsWithEitherSide.Contains);
            return e.Where(x => x.SideKey != "ADDRESS_PAGE" && (backAllowed || x.EvidenceType == EvidenceType.DOCUMENT_FRONT))
                .OrderBy(x => x.EvidenceType).ThenBy(x => x.CapturedAt).ToList();
        }

        if (progress.Count == 0)
        {
            var type = ocr.FirstOrDefault(r => r.RequirementKey == null)?.DocumentType ?? "UNKNOWN";
            return evidence.Count == 0 ? [] : [new(LegacyDocumentKey, type, PortraitPages(evidence, type))];
        }

        var documents = new List<Document>();
        foreach (var group in progress.Where(p => p.CurrentEvidenceId != null && p.Status != RequirementSideStatus.SKIPPED)
                     .GroupBy(p => p.RequirementKey).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var ids = group.Select(p => p.CurrentEvidenceId!.Value).ToHashSet();
            var expected = group.First().ExpectedDocumentType;
            // A reading counts only if it was made for the same route selection as the pages being compared (null: legacy session).
            var selection = evidence.Where(e => ids.Contains(e.Id)).Select(e => e.RouteSelectionId).FirstOrDefault(s => s is not null);
            var type = ocr.FirstOrDefault(r => r.RequirementKey == group.Key && (r.RouteSelectionId is null ? selection is null : r.RouteSelectionId == selection))?.DocumentType ?? expected;
            // What was asked for counts too: a passport requirement misread as a card is still a passport.
            var pages = PortraitPages(evidence.Where(e => ids.Contains(e.Id)),
                expected == nameof(RequiredDocumentType.ANY_SUPPORTED) ? [type] : [type, expected]);
            // A submitted document whose images are gone still gets a row (it will be UNAVAILABLE), never silently nothing.
            documents.Add(new(group.Key, type, pages));
        }
        return documents;
    }

    // portrait

    private async Task<(Extraction? Result, string? Failure)> ExtractAsync(KycSession session, Document d,
        List<(CapturedEvidence Meta, byte[] Bytes)> pages, string? correlationId, CancellationToken ct)
    {
        // Bound to these evidence records, not only to their bytes: the same picture submitted again is a new page with its own portrait row.
        var sourceKey = Hash($"{ExtractorVersion}|{d.Type}|{string.Join(',', pages.Select(p => $"{p.Meta.Id:N}:{p.Meta.Sha256}"))}");
        var known = db.DocumentPortraits.Local.FirstOrDefault(p => p.KycSessionId == session.Id && p.SourceKey == sourceKey && p.DocumentKey == d.Key)
            ?? await db.DocumentPortraits.FirstOrDefaultAsync(p => p.KycSessionId == session.Id && p.SourceKey == sourceKey && p.DocumentKey == d.Key, ct);
        if (known is not null && known.Status != nameof(PortraitStatus.FAILED)) return (new(known, null), null);

        DocumentPortrait Row()
        {
            var row = known ?? new DocumentPortrait
            {
                Id = Guid.NewGuid(), KycSessionId = session.Id, DocumentKey = d.Key, DocumentType = d.Type, SourceKey = sourceKey,
                Status = nameof(PortraitStatus.FAILED),
            };
            if (known is null) db.DocumentPortraits.Add(row);
            row.PageEvidenceRefs = string.Join(',', pages.Select(p => p.Meta.Id));
            row.CorrelationId = correlationId is { Length: > 96 } ? correlationId[..96] : correlationId;
            row.CreatedAt = clock.GetUtcNow();
            return row;
        }

        (Extraction?, string) Failed(string reason)
        {
            var row = Row();
            row.Status = reason == FaceMatchReasons.ImageUnreadable ? nameof(PortraitStatus.UNREADABLE) : nameof(PortraitStatus.FAILED);
            row.ReasonCode = reason;
            return (null, reason);
        }

        var (response, error) = await CallAsync(new FaceMatchAssessRequest($"{session.Reference}-PORTRAIT-{sourceKey[..8]}", d.Type,
            pages.Select(p => Payload(p.Bytes)).ToList(), null), ct);
        if (response is null) return Failed(error!);
        if (!Belongs(response, pages.Select(p => p.Meta.Sha256).ToList(), null))
        {
            logger.LogError("Portrait response for session {Session} did not match the images sent", session.Reference);
            return Failed(FaceMatchReasons.InvalidResponse);
        }

        var finding = FaceMatchPolicy.Portrait(response);
        var found = finding.PageIndex is { } i ? pages[i].Meta : null;
        var measured = finding.PageIndex is { } at ? response.Pages.FirstOrDefault(p => p.PageIndex == at) : response.Pages.FirstOrDefault();
        var codes = string.Join(',', response.Pages.SelectMany(p => p.Issues).Distinct().Order(StringComparer.Ordinal));
        var portrait = Row();
        portrait.PortraitEvidenceId = found?.Id;
        portrait.PortraitEvidenceSha256 = found?.Sha256;
        portrait.Status = finding.Status.ToString();
        portrait.ReasonCode = finding.Reason;
        portrait.DetectorId = response.Provider;
        portrait.ExtractorVersion = response.SchemaVersion;
        portrait.ConfigurationVersion = measured?.ProfileVersion;
        portrait.QualityCodes = codes.Length == 0 ? null : codes[..Math.Min(codes.Length, 200)];
        portrait.Region = found is not null && measured?.Region is { Count: 4 } box
            ? string.Join(',', box.Select(v => Math.Clamp(v, 0, 1).ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)))
            : null;
        return (new(portrait, response), null);
    }

    // plumbing

    /// <summary>One measurement call with a time budget and a bounded retry. A failure is a reason code, never a result.</summary>
    private async Task<(FaceMatchAssessResponse? Response, string? Error)> CallAsync(FaceMatchAssessRequest request, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(TimeSpan.FromSeconds(O.AssessmentTimeoutSeconds));
                var r = await processing.AssessFaceMatchAsync(request, budget.Token);
                return r.Succeeded ? (r, null) : (null, FaceMatchReasons.InvalidResponse);
            }
            catch (ProcessingRejectedException) { return (null, FaceMatchReasons.ImageUnreadable); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Face-match measurement failed ({Type}), attempt {Attempt}", ex.GetType().Name, attempt + 1);
                if (attempt >= O.TechnicalRetries) return (null, FaceMatchReasons.ServiceUnavailable);
            }
        }
    }

    private static bool Belongs(FaceMatchAssessResponse r, IReadOnlyList<string> documentSha, string? selfieSha) =>
        r.DocumentSha256.Count == documentSha.Count
        && r.DocumentSha256.Zip(documentSha).All(p => string.Equals(p.First, p.Second, StringComparison.OrdinalIgnoreCase))
        && (selfieSha is null || string.Equals(r.SelfieSha256, selfieSha, StringComparison.OrdinalIgnoreCase))
        && r.Pages.Count == documentSha.Count && r.Pages.All(p => p.PageIndex >= 0 && p.PageIndex < documentSha.Count);

    private async Task<List<(CapturedEvidence Meta, byte[] Bytes)>?> ReadPagesAsync(Guid sessionId, Document d, Action<object> audit, CancellationToken ct)
    {
        var pages = new List<(CapturedEvidence, byte[])>();
        foreach (var meta in d.Pages)
        {
            var bytes = await ReadBoundAsync(sessionId, meta, [EvidenceType.DOCUMENT_FRONT, EvidenceType.DOCUMENT_BACK], audit, ct);
            if (bytes is null) { Clear(pages); return null; }
            pages.Add((meta, bytes));
        }
        return pages.Count == 0 ? null : pages;
    }

    /// <summary>Loads evidence only if it belongs to THIS session, is of an allowed type, is not deleted and is intact.</summary>
    private async Task<byte[]?> ReadBoundAsync(Guid sessionId, CapturedEvidence meta, EvidenceType[] allowed, Action<object> audit, CancellationToken ct)
    {
        byte[]? Done(string result, byte[]? bytes)
        {
            audit(new { evidenceId = meta.Id, evidenceType = meta.EvidenceType.ToString(), purpose = "FACE_MATCH", result });
            return bytes;
        }
        if (meta.KycSessionId != sessionId) return Done("WRONG_SESSION", null);
        if (!allowed.Contains(meta.EvidenceType)) return Done("WRONG_TYPE", null);
        if (meta.DeletedAt is not null) return Done("DELETED", null);
        if (meta.SizeBytes > O.MaxImageBytes) return Done("TOO_LARGE", null);
        byte[] bytes;
        try { bytes = await storage.ReadAsync(meta.StorageKey, ct); }
        catch (Exception ex) when (ex is EvidenceUnavailableException or EvidenceDeletedException) { return Done("UNAVAILABLE", null); }
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), meta.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            Array.Clear(bytes);
            return Done("INTEGRITY_FAILED", null);
        }
        return Done("READ", bytes);
    }

    private FaceComparison NewRow(Guid sessionId, Document d, CapturedEvidence selfie) => new()
    {
        Id = Guid.NewGuid(), KycSessionId = sessionId, DocumentKey = d.Key, DocumentType = d.Type,
        SelfieEvidenceId = selfie.Id, SelfieEvidenceSha256 = selfie.Sha256, Outcome = nameof(ComparisonOutcome.UNAVAILABLE),
        ReasonCode = FaceMatchReasons.ServiceUnavailable, PolicyVersion = O.PolicyVersion, ContractVersion = ContractVersion,
        CreatedAt = clock.GetUtcNow(),
    };

    private static void Finish(FaceComparison row, ComparisonOutcome outcome, string reason, bool retryable = false)
    {
        row.Outcome = outcome.ToString();
        row.ReasonCode = reason;
        if (retryable) row.IdempotencyKey = null;
    }

    private string Key(Guid sessionId, string documentKey, string documentSha, string selfieSha) =>
        Hash($"{sessionId:N}|{documentKey}|{documentSha}|{selfieSha}|{O.PolicyVersion}|{O.ApprovedModelId}|{O.CalibratedThreshold:R}|{O.ThresholdEvaluationId}|{ContractVersion}");

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    private static void Clear(List<(CapturedEvidence Meta, byte[] Bytes)> pages) { foreach (var p in pages) Array.Clear(p.Bytes); }
    private static ImagePayload Payload(byte[] b) => StationExecutionContext.Payload(b);
}
