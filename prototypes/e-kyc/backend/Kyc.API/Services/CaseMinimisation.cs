using System.Text.Json;
using System.Text.Json.Nodes;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Services.Shadow;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Services;

/// <summary>What one minimisation removed: counts only. <see cref="Deferred"/>: something was left for the next attempt.</summary>
public sealed record MinimisationCounts(int FieldValues, int Texts, int ResultDetails, int Hashes, int BiometricDetails, int ClientAddress,
    bool Deferred)
{
    public int Total => FieldValues + Texts + ResultDetails + Hashes + BiometricDetails + ClientAddress;
}

/// <summary>
/// Owner decision D1: after a final decision nothing that identifies the person stays apart from the minimised decision and
/// audit record. Images, unmasked text and stored identifiers are removed by the purge itself; this removes everything else the
/// entities hold. Outcomes, reason codes, scores, thresholds, versions, actors, timestamps and evidence ids stay.
/// <para>
/// Changes are staged on the context given and not saved, so the same code proves afterwards that nothing is left. Cases
/// created before <see cref="EvidencePreservation.HistoricalCutoff"/> are never touched (decision D13).
/// </para>
/// </summary>
public static class CaseMinimisation
{
    /// <summary>Extracted "fields" that are check results rather than document content. Kept only while they are plain codes.</summary>
    private static readonly HashSet<string> CodeFields = new(StringComparer.Ordinal) { "mrzStatus", "aadhaarFormat" };

    /// <summary>
    /// The only parts of a stored provider response that are kept. An allow list: anything a provider adds later (text lines,
    /// MRZ, code payloads, extracted data, face boxes) is removed unless it is added here.
    /// </summary>
    private static readonly HashSet<string> KeptResultKeys = new(StringComparer.Ordinal)
    {
        "status", "succeeded", "isMock", "provider", "processingTimeMs", "warnings", "timings", "engine",
        "outcome", "reasonCodes", "recaptureTarget", "policyVersion", "contractVersion", "schemaVersion", "catalogueVersion",
        "maskingPolicyVersion", "documentType", "side", "classificationConfidence", "recommendedAction", "fieldCount",
        "reviewReasons", "retryReasons", "rejectReasons", "expiryStatus", "expiryCode", "ocrResultId",
        "identityMatched", "modelAvailable", "thresholdCalibrated", "challengeCompleted",
        "documentDetected", "quality", "codeDetected", "symbology", "mrzDetected", "checksumValid", "riskScore", "riskLevel",
        "signals", "faceCount", "similarity", "isMatch", "referenceThreshold", "livenessScore", "isLive", "method",
    };

    /// <summary>
    /// How long a finished liveness attempt without its selfie link is left alone: the request that stored the selfie writes
    /// that link just after the decision, and changing the row under it would fail that request.
    /// </summary>
    private static readonly TimeSpan LinkGrace = TimeSpan.FromMinutes(1);

    public static async Task<MinimisationCounts> ApplyAsync(KycDbContext db, Guid sessionId, DateTimeOffset now, CancellationToken ct)
    {
        int values = 0, texts = 0, details = 0, hashes = 0, biometric = 0, address = 0;
        var deferred = false;
        var session = await db.KycSessions.SingleOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session is null || EvidencePreservation.IsHistorical(session.CreatedAt)) return new(0, 0, 0, 0, 0, 0, false);

        if (session.ClientIp is not null) { session.ClientIp = null; address++; }

        var readings = await db.DocumentOcrResults.Include(r => r.Fields).Where(r => r.KycSessionId == sessionId).ToListAsync(ct);
        foreach (var reading in readings)
        {
            // An established EXPIRED status and its date are frozen by a database trigger (rule R1): that one date stays.
            if (reading.ExpiryDate is not null && reading.ExpiryStatus != ExpiryStatuses.Expired) { reading.ExpiryDate = null; values++; }
            foreach (var field in reading.Fields)
            {
                if (field.DisplayValue is { } v && !(CodeFields.Contains(field.FieldName) && IsCode(v))) { field.DisplayValue = null; values++; }
                if (field.CandidatesJson is not null) { field.CandidatesJson = null; values++; }
            }
        }

        // The masked full text too: it holds names, dates of birth and addresses in clear.
        var stored = await db.DocumentOcrTexts.Where(t => t.KycSessionId == sessionId).ToListAsync(ct);
        db.DocumentOcrTexts.RemoveRange(stored);
        texts += stored.Count;

        foreach (var result in await db.VerificationResults.Where(r => r.KycSessionId == sessionId && r.ResultJson != null).ToListAsync(ct))
            if (Minimise(result.ResultJson!) is { } smaller) { result.ResultJson = smaller; details++; }

        // Image hashes. An image that could not be deleted keeps its hash until it is: it is still needed to check the file.
        foreach (var e in await db.CapturedEvidence.Where(e => e.KycSessionId == sessionId && e.DeletedAt != null && e.Sha256 != "").ToListAsync(ct))
        {
            e.Sha256 = "";
            hashes++;
        }
        foreach (var p in await db.DocumentPortraits.Where(p => p.KycSessionId == sessionId).ToListAsync(ct))
        {
            if (p.SourceKey.Length > 0) { p.SourceKey = ""; hashes++; }
            p.Region = null; // where the photograph sat is of no use once the image is gone
            if (p.PortraitEvidenceSha256 is not null) { p.PortraitEvidenceSha256 = null; hashes++; }
        }
        foreach (var c in await db.FaceComparisons.Where(c => c.KycSessionId == sessionId).ToListAsync(ct))
        {
            if (c.DocumentEvidenceSha256 is not null) { c.DocumentEvidenceSha256 = null; hashes++; }
            if (c.SelfieEvidenceSha256 is not null) { c.SelfieEvidenceSha256 = null; hashes++; }
            if (c.IdempotencyKey is not null) { c.IdempotencyKey = null; hashes++; } // a hash over both image hashes
        }
        foreach (var a in await db.FaceMatchAttempts.Where(a => a.KycSessionId == sessionId).ToListAsync(ct))
        {
            if (a.PassportEvidenceSha256 is not null) { a.PassportEvidenceSha256 = null; hashes++; }
            if (a.SelfieEvidenceSha256 is not null) { a.SelfieEvidenceSha256 = null; hashes++; }
            if (a.IdempotencyKey is not null) { a.IdempotencyKey = null; hashes++; }
        }
        foreach (var q in await db.ImageQualityComparisons.Where(q => q.KycSessionId == sessionId).ToListAsync(ct))
        {
            if (q.EvidenceSha256.Length > 0) { q.EvidenceSha256 = ""; hashes++; }
            if (q.ShadowEvidenceSha256 is not null) { q.ShadowEvidenceSha256 = null; hashes++; }
            if (WithoutHash(q.BaselineJson) is { } baseline) { q.BaselineJson = baseline; hashes++; }
            if (WithoutHash(q.ShadowJson) is { } shadow) { q.ShadowJson = shadow; hashes++; }
        }

        // Measurements of the face: eye openness, positions, frame hashes. "{}" keeps the mark of a streamed attempt.
        foreach (var a in await db.LivenessAttempts.Where(a => a.KycSessionId == sessionId
                     && (a.ConfidenceJson != null || (a.ProgressJson != null && a.ProgressJson != "{}"))).ToListAsync(ct))
        {
            if (a.EvidenceId is null && a.CompletedAt is { } done && now - done < LinkGrace) { deferred = true; continue; }
            if (a.ConfidenceJson is not null) { a.ConfidenceJson = null; biometric++; }
            if (a.ProgressJson is not (null or "{}")) { a.ProgressJson = "{}"; biometric++; }
        }

        return new(values, texts, details, hashes, biometric, address, deferred);
    }

    /// <summary>The values read from a case that still exist: what staff text must not repeat (decision D19).</summary>
    public static async Task<List<(string Field, string Value)>> ReadValuesAsync(KycDbContext db, Guid sessionId, CancellationToken ct) =>
        (await db.DocumentOcrResults.AsNoTracking().Where(r => r.KycSessionId == sessionId)
            .SelectMany(r => r.Fields).Where(f => f.DisplayValue != null)
            .Select(f => new { Field = f.CanonicalKey ?? f.FieldName, f.DisplayValue }).ToListAsync(ct))
        .Select(f => (f.Field, f.DisplayValue!)).ToList();

    private static bool IsCode(string value) => value.Length is > 0 and <= 40 && value.All(c => c is (>= 'A' and <= 'Z') or '_');

    /// <summary>The response reduced to the allowed keys, or null when it already is. Unreadable content is removed entirely.</summary>
    private static string? Minimise(string json)
    {
        JsonObject? o;
        try { o = JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { o = null; }
        if (o is null) return json == "{}" ? null : "{}";
        var drop = o.Select(p => p.Key).Where(k => !KeptResultKeys.Contains(k)).ToList();
        if (drop.Count == 0) return null;
        foreach (var key in drop) o.Remove(key);
        return o.ToJsonString();
    }

    private static string? WithoutHash(string? json) =>
        ImageQualityResultV1.Parse(json) is { EvidenceSha256.Length: > 0 } r ? (r with { EvidenceSha256 = "" }).ToJson() : null;
}
