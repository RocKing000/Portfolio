using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.DTOs.Processing;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Assessments;
using Kyc.API.Services.Validation;
using Kyc.API.Services.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services.Ocr;

/// <summary>The full identifier is not stored (never for Aadhaar, or purged with the evidence). HTTP 410.</summary>
public sealed class IdentifierUnavailableException(string message) : Exception(message);

public interface IDocumentOcrService
{
    Task<DocumentOcrResult?> FindForAttemptAsync(Guid sessionId, int attempt, Guid frontEvidenceId, CancellationToken ct);
    /// <summary>Masks, encrypts and stages (does not save) a new analysis; earlier results stop being current.</summary>
    Task<DocumentOcrResult> RecordAsync(Guid sessionId, int attempt, Guid frontEvidenceId, Guid? backEvidenceId,
        DocumentAnalyzeResponse response, CancellationToken ct, string? requirementKey = null, Guid? routeSelectionId = null);
    /// <summary>Stage 5 idempotency: the current analysis of this requirement for exactly these evidence ids, if one exists.</summary>
    Task<DocumentOcrResult?> FindForRequirementEvidenceAsync(Guid sessionId, string requirementKey, Guid frontEvidenceId, Guid? backEvidenceId, CancellationToken ct);
    /// <summary>Stages "no longer current" for the requirements' analyses (skipped optional document, reviewer recapture). Nothing is deleted.</summary>
    Task SupersedeForRequirementsAsync(Guid sessionId, IReadOnlyCollection<string>? requirementKeys, CancellationToken ct);
    /// <summary>Current analyses of a session's requirements, without fields (metadata and codes only).</summary>
    Task<List<DocumentOcrResult>> GetCurrentForRequirementsAsync(Guid sessionId, CancellationToken ct);
    Task<OcrResultDto?> GetCurrentAsync(Guid sessionId, bool isAdministrator, CancellationToken ct);
    Task<List<OcrResultDto>> GetAllAsync(Guid sessionId, bool isAdministrator, CancellationToken ct);
    Task<UnmaskIdentifierResponse> UnmaskAsync(Guid sessionId, Guid resultId, UnmaskIdentifierRequest request, AdminActor actor,
        bool isAdministrator, CancellationToken ct);
    /// <summary>Stages deletion of stored full identifiers read from the given (deleted) images.</summary>
    Task<int> PurgeForEvidenceAsync(Guid sessionId, IReadOnlyCollection<Guid> evidenceIds, AdminActor actor, CancellationToken ct);
    /// <summary>Stages removal of every unmasked text and stored identifier of the session (final decision). Does not save.</summary>
    Task<int> PurgeSessionAsync(Guid sessionId, AdminActor actor, CancellationToken ct);
    Task<DocumentTypesDto> GetDocumentTypesAsync(CancellationToken ct);
    /// <summary>
    /// Rule R1 approval guard, called before a reviewer's APPROVE. Throws <see cref="WorkflowViolationException"/>
    /// (409 DOCUMENT_EXPIRED or EXPIRY_RESOLUTION_REQUIRED) after saving an audit record when the session's
    /// driving licence is expired or its expiry is unresolved; otherwise stages the (possibly reviewer-resolved)
    /// expiry decision for the caller to save with the approval.
    /// </summary>
    Task EnsureApprovableAsync(Guid sessionId, AdminActor actor, CancellationToken ct);
    Task<OcrConfigurationDto> GetConfigurationAsync(CancellationToken ct);
    /// <summary>Masked recognised text of one analysis (staff). Every view is audited.</summary>
    Task<OcrTextDto> GetTextAsync(Guid sessionId, Guid resultId, AdminActor actor, CancellationToken ct);
    /// <summary>Unmasked recognised text while the case is pending (Administrator, with reason). Audited.</summary>
    Task<OcrTextDto> UnmaskTextAsync(Guid sessionId, Guid resultId, string reason, AdminActor actor, bool isAdministrator, CancellationToken ct);
}

public sealed class DocumentOcrService(
    KycDbContext db,
    IMaskingPolicyService masking,
    IdentifierVault vault,
    IAuditService audit,
    IProcessingClient processing,
    TimeProvider clock,
    IOptions<ProcessingOptions> processingOptions,
    EvidencePreservation preservation,
    ILogger<DocumentOcrService> logger) : IDocumentOcrService
{
    public const string DrivingLicence = "DRIVING_LICENSE";
    public const string VerificationLabel = "OCR: text extracted, not verified";
    public const int UnmaskDisplaySeconds = 60;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<DocumentOcrResult?> FindForAttemptAsync(Guid sessionId, int attempt, Guid frontEvidenceId, CancellationToken ct) =>
        db.DocumentOcrResults.Include(r => r.Fields)
            .SingleOrDefaultAsync(r => r.KycSessionId == sessionId && r.Attempt == attempt && r.FrontEvidenceId == frontEvidenceId, ct);

    public Task<DocumentOcrResult?> FindForRequirementEvidenceAsync(Guid sessionId, string requirementKey, Guid frontEvidenceId, Guid? backEvidenceId, CancellationToken ct) =>
        db.DocumentOcrResults.Include(r => r.Fields).OrderByDescending(r => r.CreatedAt).FirstOrDefaultAsync(r =>
            r.KycSessionId == sessionId && r.RequirementKey == requirementKey && r.IsCurrent && r.RequirementOutcome != null
            && r.FrontEvidenceId == frontEvidenceId && r.BackEvidenceId == backEvidenceId, ct);

    public async Task SupersedeForRequirementsAsync(Guid sessionId, IReadOnlyCollection<string>? requirementKeys, CancellationToken ct)
    {
        var current = await db.DocumentOcrResults.Where(x => x.KycSessionId == sessionId && x.IsCurrent && x.RequirementKey != null).ToListAsync(ct);
        foreach (var r in current.Where(r => requirementKeys is null || requirementKeys.Contains(r.RequirementKey!)))
            r.IsCurrent = false;
    }

    public Task<List<DocumentOcrResult>> GetCurrentForRequirementsAsync(Guid sessionId, CancellationToken ct) =>
        db.DocumentOcrResults.AsNoTracking().Where(r => r.KycSessionId == sessionId && r.IsCurrent && r.RequirementKey != null).ToListAsync(ct);

    public async Task<DocumentOcrResult> RecordAsync(Guid sessionId, int attempt, Guid frontEvidenceId, Guid? backEvidenceId,
        DocumentAnalyzeResponse r, CancellationToken ct, string? requirementKey = null, Guid? routeSelectionId = null)
    {
        // Only this requirement's earlier analysis stops being current (legacy sessions: requirementKey is null, so exactly as before).
        // A reading bound to a route selection that is no longer the current one (the applicant replaced the document while this
        // was being read) is kept for the record but never becomes current, and never displaces the reading of the live selection.
        var stale = false;
        if (routeSelectionId is { } bound)
        {
            var currentSelection = await db.RouteSelections.AsNoTracking().Where(s => s.KycSessionId == sessionId)
                .OrderByDescending(s => s.Seq).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
            stale = currentSelection != bound;
        }
        if (!stale)
            foreach (var previous in await db.DocumentOcrResults.Where(x => x.KycSessionId == sessionId && x.IsCurrent && x.RequirementKey == requirementKey).ToListAsync(ct))
                previous.IsCurrent = false;

        var now = clock.GetUtcNow();
        var docType = r.DocumentType;
        var entity = new DocumentOcrResult
        {
            Id = Guid.NewGuid(),
            KycSessionId = sessionId,
            Attempt = attempt,
            FrontEvidenceId = frontEvidenceId,
            BackEvidenceId = backEvidenceId,
            RequirementKey = requirementKey,
            DocumentType = docType,
            ClassificationConfidence = Clamp(r.ClassificationConfidence),
            RecommendedAction = r.RecommendedAction,
            Engine = Cut(r.Engine.Name, 32),
            EngineVersion = Cut(r.Engine.Version, 32),
            IsMock = r.IsMock,
            SchemaVersion = Cut(r.SchemaVersion, 32),
            CatalogueVersion = Cut(r.CatalogueVersion, 32),
            MaskingPolicyVersion = masking.Version,
            ReviewReasonsJson = Codes(r.ReviewReasons),
            RetryReasonsJson = Codes(r.RetryReasons),
            WarningsJson = Codes(r.Warnings),
            RejectReasonsJson = Codes(r.RejectReasons),
            QualityJson = Cut(JsonSerializer.Serialize(r.Sides.Select(s => new
            {
                s.Side, s.Quality.Width, s.Quality.Height, s.Quality.Brightness, s.Quality.Contrast, s.Quality.Sharpness,
                s.Quality.Issues, s.BoundaryFound, s.Rotation, s.PreprocessingSteps, s.LineCount,
            }), Json), 2048),
            PreprocessMs = r.Timings.GetValueOrDefault("preprocessMs"),
            OcrMs = r.Timings.GetValueOrDefault("ocrMs"),
            ExtractionMs = r.Timings.GetValueOrDefault("extractionMs"),
            TotalMs = r.Timings.GetValueOrDefault("totalMs"),
            IsCurrent = !stale,
            RouteSelectionId = routeSelectionId,
            CreatedAt = now,
            RegistryVersion = r.RegistryVersion.Length == 0 ? null : Cut(r.RegistryVersion, 32),
            FieldNotesJson = r.FieldNotes.Count == 0 ? null : Cut(JsonSerializer.Serialize(r.FieldNotes.Take(30), Json), 2048),
        };

        var order = 0;
        var unmaskedCandidates = new List<StoredCandidate>();
        var maskedCandidates = new List<StoredCandidate>();
        foreach (var f in r.Fields)
        {
            // "primary" here means "an identification number": primary and secondary ones are masked and encrypted alike.
            var primary = OcrRegistry.IsIdentifier(f.Sensitivity) || masking.IsPrimaryIdentifier(docType, f.Name);
            var display = f.Value is null ? null : primary ? masking.MaskIdentifier(docType, f.Value) : masking.Display(docType, f.Name, f.Value);
            var candidates = (f.Candidates ?? []).Select(c => new OcrCandidateDto(c.Source,
                c.Value is null ? null : primary ? masking.MaskIdentifier(docType, c.Value) : masking.Display(docType, f.Name, c.Value),
                c.Status)).ToList();
            maskedCandidates.AddRange(candidates.Select(c => new StoredCandidate(f.Name, c.Source, c.Value, c.Status)));
            unmaskedCandidates.AddRange((f.Candidates ?? []).Select(c => new StoredCandidate(f.Name, c.Source,
                c.Value is null ? null : OcrFullText.GuardAadhaar(docType, c.Value), c.Status)));
            entity.Fields.Add(new DocumentOcrField
            {
                CanonicalKey = f.CanonicalKey.Length == 0 ? null : Cut(f.CanonicalKey, 64),
                FieldStatus = f.Status is null ? null : Cut(f.Status, 16),
                Source = f.Source is null ? null : Cut(f.Source, 16),
                Reconciliation = f.Reconciliation is null ? null : Cut(f.Reconciliation, 24),
                CandidatesJson = candidates.Count == 0 ? null : JsonSerializer.Serialize(candidates, Json),
                NotesJson = f.Notes is { Count: > 0 } n ? Cut(JsonSerializer.Serialize(n, Json), 512) : null,
                Id = Guid.NewGuid(),
                FieldName = Cut(f.Name, 64),
                Label = Cut(f.Label, 80),
                DisplayValue = display is null ? null : Cut(display, 512),
                IsPrimaryIdentifier = primary,
                IsMasked = primary && display is not null,
                Sensitivity = Cut(f.Sensitivity, 32),
                OcrConfidence = Clamp(f.OcrConfidence),
                ExtractionConfidence = Clamp(f.ExtractionConfidence),
                Band = Cut(f.Band, 16),
                ValidationStatus = Cut(f.ValidationStatus, 32),
                ValidationCode = f.ValidationCode is null ? null : Cut(f.ValidationCode, 64),
                Required = f.Required,
                Side = f.Side,
                SortOrder = order++,
            });

            // Decision D2 = B: full non-Aadhaar identifiers are kept only encrypted. Aadhaar never (decision D3).
            if (primary && f.Value is { Length: > 0 and <= 64 } value && docType is not null
                && !MaskingPolicyRegistry.NeverUnmaskable.Contains(docType))
            {
                var (keyId, nonce, tag, cipher) = vault.Protect(entity.Id, f.Name, MaskingPolicyService.Normalise(value));
                db.RestrictedIdentifiers.Add(new RestrictedIdentifier
                {
                    Id = Guid.NewGuid(),
                    DocumentOcrResultId = entity.Id,
                    KycSessionId = sessionId,
                    FieldName = Cut(f.Name, 64),
                    DocumentType = docType,
                    KeyId = keyId, Nonce = nonce, Tag = tag, Ciphertext = cipher,
                    CreatedAt = now,
                });
            }
        }
        RecordText(entity, r, sessionId, now, maskedCandidates, unmaskedCandidates);
        RecordExpiry(entity, r, sessionId, now);
        db.DocumentOcrResults.Add(entity);
        return entity;
    }

    /// <summary>Encrypts the recognised text and source readings; nothing of it is stored in clear.</summary>
    private void RecordText(DocumentOcrResult entity, DocumentAnalyzeResponse r, Guid sessionId, DateTimeOffset now,
        List<StoredCandidate> masked, List<StoredCandidate> unmasked)
    {
        if (r.Pages.Count == 0) return;
        var m = vault.Protect(entity.Id, OcrFullText.MaskedPurpose,
            JsonSerializer.Serialize(OcrFullText.Build(entity.DocumentType, r.Pages, masked: true, masked), OcrFullText.Json));
        var u = vault.Protect(entity.Id, OcrFullText.UnmaskedPurpose,
            JsonSerializer.Serialize(OcrFullText.Build(entity.DocumentType, r.Pages, masked: false, unmasked), OcrFullText.Json));
        db.DocumentOcrTexts.Add(new DocumentOcrText
        {
            Id = Guid.NewGuid(), DocumentOcrResultId = entity.Id, KycSessionId = sessionId, KeyId = m.KeyId,
            MaskedNonce = m.Nonce, MaskedTag = m.Tag, MaskedCiphertext = m.Ciphertext,
            UnmaskedNonce = u.Nonce, UnmaskedTag = u.Tag, UnmaskedCiphertext = u.Ciphertext,
            CreatedAt = now,
        });
    }

    public async Task<OcrTextDto> GetTextAsync(Guid sessionId, Guid resultId, AdminActor actor, CancellationToken ct)
    {
        var (result, row) = await FindTextAsync(sessionId, resultId, ct);
        var text = Decrypt(resultId, OcrFullText.MaskedPurpose, row.KeyId, row.MaskedNonce, row.MaskedTag, row.MaskedCiphertext);
        audit.Record(actor, "OCR_TEXT_VIEWED", nameof(DocumentOcrResult), resultId.ToString(), null,
            new { sessionId, resultId, documentType = result.DocumentType });
        await db.SaveChangesAsync(ct);
        return ToTextDto(result, row, text, unmasked: false, null, "Identification numbers are masked.");
    }

    public async Task<OcrTextDto> UnmaskTextAsync(Guid sessionId, Guid resultId, string reason, AdminActor actor, bool isAdministrator,
        CancellationToken ct)
    {
        var (result, row) = await FindTextAsync(sessionId, resultId, ct);
        reason = reason.Trim();
        async Task Deny(string why)
        {
            audit.Record(actor, "OCR_TEXT_UNMASK_DENIED", nameof(DocumentOcrResult), resultId.ToString(), null,
                new { sessionId, resultId, documentType = result.DocumentType, reason, denial = why });
            await db.SaveChangesAsync(ct);
        }

        if (!isAdministrator)
        {
            await Deny("NOT_ADMINISTRATOR");
            throw new UnauthorizedAccessException("Only an Administrator can reveal unmasked text.");
        }
        if (reason.Length < 10)
        {
            await Deny("REASON_TOO_SHORT");
            throw new WorkflowViolationException("UNMASK_REASON_REQUIRED", "A reason of at least 10 characters is required.");
        }
        if (row.UnmaskedCiphertext is null || row.UnmaskedNonce is null || row.UnmaskedTag is null)
        {
            await Deny("PURGED");
            throw new IdentifierUnavailableException("The unmasked text was deleted together with the images.");
        }
        var text = Decrypt(resultId, OcrFullText.UnmaskedPurpose, row.KeyId, row.UnmaskedNonce, row.UnmaskedTag, row.UnmaskedCiphertext);
        audit.Record(actor, "OCR_TEXT_UNMASKED", nameof(DocumentOcrResult), resultId.ToString(), null,
            new { sessionId, resultId, documentType = result.DocumentType, reason });
        await db.SaveChangesAsync(ct);
        return ToTextDto(result, row, text, unmasked: true, UnmaskDisplaySeconds,
            "This access has been recorded in the audit log. Do not copy, store or share the text.");
    }

    private async Task<(DocumentOcrResult, DocumentOcrText)> FindTextAsync(Guid sessionId, Guid resultId, CancellationToken ct)
    {
        var result = await db.DocumentOcrResults.AsNoTracking().SingleOrDefaultAsync(r => r.Id == resultId && r.KycSessionId == sessionId, ct)
            ?? throw new KeyNotFoundException("OCR result not found.");
        var row = await db.DocumentOcrTexts.AsNoTracking().SingleOrDefaultAsync(t => t.DocumentOcrResultId == resultId, ct)
            ?? throw new KeyNotFoundException("No recognised text is stored for this result.");
        return (result, row);
    }

    private StoredText Decrypt(Guid resultId, string purpose, byte[] keyId, byte[] nonce, byte[] tag, byte[] cipher)
    {
        try
        {
            return JsonSerializer.Deserialize<StoredText>(vault.Reveal(resultId, purpose, keyId, nonce, tag, cipher), OcrFullText.Json)!;
        }
        catch (CryptographicException)
        {
            logger.LogError("Recognised text of OCR result {ResultId} failed decryption", resultId);
            throw new IdentifierUnavailableException("The stored text could not be decrypted. The incident was logged.");
        }
    }

    private static OcrTextDto ToTextDto(DocumentOcrResult r, DocumentOcrText row, StoredText text, bool unmasked, int? expires, string notice) =>
        new(r.Id, r.DocumentType, unmasked, row.UnmaskedCiphertext is not null, row.UnmaskedPurgedAt,
            text.Pages.Select(p => new OcrTextPageDto(p.Side, p.Lines.OrderBy(l => l.Order)
                .Select(l => new OcrTextLineDto(l.Order, l.Text, l.Score, l.Box)).ToList())).ToList(),
            text.Candidates.Select(c => new OcrTextCandidateDto(c.Field, c.Source, c.Value, c.Status)).ToList(), expires, notice);

    /// <summary>Stores the processing service's expiry decision (R1) and appends an audit record (no identifier).</summary>
    private void RecordExpiry(DocumentOcrResult entity, DocumentAnalyzeResponse r, Guid sessionId, DateTimeOffset now)
    {
        if (r.Expiry is { } x)
        {
            entity.ExpiryStatus = Cut(x.Status, 16);
            entity.ExpiryCode = Cut(x.Code, 64);
            entity.ExpiryTimeZone = Cut(x.TimeZone, 64);
            entity.ExpiryEvaluatedOn = ParseDate(x.EvaluatedOn);
            if (x.Status != ExpiryStatuses.Unresolved)
                entity.ExpiryDate = ParseDate(r.Fields.FirstOrDefault(f => f.Name == x.Field)?.Value);
        }
        else if (entity.DocumentType == DrivingLicence)
        {
            // A licence analysed without an expiry decision (e.g. an older processing service) is never trusted.
            entity.ExpiryStatus = ExpiryStatuses.Unresolved;
            entity.ExpiryCode = "EXPIRY_NOT_EVALUATED";
            entity.ExpiryTimeZone = Cut(processingOptions.Value.DocumentTimeZone, 64);
            entity.ExpiryEvaluatedOn = Today();
        }
        else return;
        // An expiry status that contradicts the recommendation is resolved towards safety.
        if (entity.ExpiryStatus == ExpiryStatuses.Expired) entity.RecommendedAction = "REJECT";
        entity.ExpiryDecidedBy = "OCR";
        entity.ExpiryDecidedAt = now;
        audit.Record(SystemActors.DocumentExpiry, "DOCUMENT_EXPIRY_CHECKED", nameof(DocumentOcrResult), entity.Id.ToString(), null, new
        {
            sessionId, resultId = entity.Id, documentType = entity.DocumentType, status = entity.ExpiryStatus, code = entity.ExpiryCode,
            rule = r.Expiry?.Rule ?? ExpiryStatuses.Rule, evaluatedOn = entity.ExpiryEvaluatedOn, timeZone = entity.ExpiryTimeZone,
            decidedBy = "OCR",
        });
    }

    public async Task EnsureApprovableAsync(Guid sessionId, AdminActor actor, CancellationToken ct)
    {
        var results = await db.DocumentOcrResults.Include(r => r.Fields).Where(r => r.KycSessionId == sessionId)
            .OrderByDescending(r => r.CreatedAt).ToListAsync(ct);
        // Stage 5: every requirement has its own current analysis and each must be approvable (a legacy session has exactly one).
        // No OCR in the session (OCR disabled): nothing to check.
        foreach (var current in results.Where(r => r.IsCurrent).ToList())
            await EnsureApprovableAsync(sessionId, results, current, actor, ct);
    }

    private async Task EnsureApprovableAsync(Guid sessionId, List<DocumentOcrResult> results, DocumentOcrResult current, AdminActor actor, CancellationToken ct)
    {
        var today = Today();
        var tz = processingOptions.Value.DocumentTimeZone;

        async Task Block(string code, string message, object details)
        {
            audit.Record(actor, "REVIEW_APPROVAL_BLOCKED", "KycSession", sessionId.ToString(), null, details);
            await db.SaveChangesAsync(ct);
            logger.LogWarning("Approval of session {SessionId} blocked: {Code}", sessionId, code);
            throw new WorkflowViolationException(code, message);
        }

        // Reviewers enter no values: the only change made here is the automatic expiry of a licence that lapsed while waiting.
        void Expire(DocumentOcrResult r)
        {
            var before = new { status = r.ExpiryStatus, code = r.ExpiryCode };
            r.ExpiryStatus = ExpiryStatuses.Expired;
            r.ExpiryCode = "DOCUMENT_EXPIRED";
            r.ExpiryEvaluatedOn = today;
            r.ExpiryTimeZone = Cut(tz, 64);
            r.ExpiryDecidedBy = Cut(SystemActors.DocumentExpiry.UserName, 64);
            r.ExpiryDecidedAt = clock.GetUtcNow();
            audit.Record(SystemActors.DocumentExpiry, "DOCUMENT_EXPIRY_CHECKED", nameof(DocumentOcrResult), r.Id.ToString(), before, new
            {
                sessionId, resultId = r.Id, documentType = r.DocumentType, status = r.ExpiryStatus, code = r.ExpiryCode,
                rule = ExpiryStatuses.Rule, evaluatedOn = today, timeZone = tz, decidedBy = SystemActors.DocumentExpiry.UserName,
            });
        }

        const string expiredMessage = "The driving licence has expired. An expired licence cannot be approved; " +
                                      "reject the session or request a different, valid document.";

        // 1. An expired licence seen earlier in this session blocks approval while the current document could be the same
        //    licence (an expired status is never overridden by recapturing the same card in worse conditions).
        if (current.DocumentType == DrivingLicence)
        {
            foreach (var earlier in results.Where(r => r.Id != current.Id && r.ExpiryStatus == ExpiryStatuses.Expired))
            {
                if (!await ProvablyDifferentLicenceAsync(earlier, current, ct))
                    await Block("DOCUMENT_EXPIRED", expiredMessage, new
                    {
                        sessionId, resultId = current.Id, expiredResultId = earlier.Id, code = "EXPIRED_LICENCE_PRESENTED_AGAIN",
                    });
            }
        }

        var status = current.ExpiryStatus;
        if (status is null && current.DocumentType != DrivingLicence) return; // no expiry rule for this document type
        if (current.DocumentType != DrivingLicence && status != ExpiryStatuses.Expired) return;

        // 2. Established EXPIRED: final.
        if (status == ExpiryStatuses.Expired)
            await Block("DOCUMENT_EXPIRED", expiredMessage, new
            {
                sessionId, resultId = current.Id, code = current.ExpiryCode, decidedBy = current.ExpiryDecidedBy,
            });

        if (status == ExpiryStatuses.Valid)
        {
            // 3. Re-check a VALID licence against today: it may have expired while the session waited for review.
            if (current.ExpiryDate is { } d && d < today)
            {
                Expire(current);
                current.RecommendedAction = "REJECT";
                await Block("DOCUMENT_EXPIRED", expiredMessage, new { sessionId, resultId = current.Id, code = "EXPIRED_WHILE_IN_REVIEW" });
            }
            if (current.ExpiryDate is not null) return;
        }

        // 4. UNRESOLVED (or a VALID decision without a stored date): nobody types the date in, so it cannot be approved.
        await Block("EXPIRY_RESOLUTION_REQUIRED",
            "The licence's expiry date could not be established automatically, so it cannot be approved. Reject the session; " +
            "values read from a document are never entered by hand.",
            new { sessionId, resultId = current.Id, code = current.ExpiryCode ?? "EXPIRY_NOT_EVALUATED" });
    }

    /// <summary>True only when both licence numbers are available and differ (compared in memory, never logged).</summary>
    private async Task<bool> ProvablyDifferentLicenceAsync(DocumentOcrResult a, DocumentOcrResult b, CancellationToken ct)
    {
        var rows = await db.RestrictedIdentifiers.AsNoTracking()
            .Where(x => x.DocumentOcrResultId == a.Id || x.DocumentOcrResultId == b.Id).ToListAsync(ct);
        var ra = rows.FirstOrDefault(x => x.DocumentOcrResultId == a.Id);
        var rb = rows.FirstOrDefault(x => x.DocumentOcrResultId == b.Id);
        if (ra is null || rb is null) return false;
        try
        {
            var va = vault.Reveal(a.Id, ra.FieldName, ra.KeyId, ra.Nonce, ra.Tag, ra.Ciphertext);
            var vb = vault.Reveal(b.Id, rb.FieldName, rb.KeyId, rb.Nonce, rb.Tag, rb.Ciphertext);
            return !CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(MaskingPolicyService.Normalise(va)),
                System.Text.Encoding.UTF8.GetBytes(MaskingPolicyService.Normalise(vb)));
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private DateOnly Today()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(processingOptions.Value.DocumentTimeZone);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
    }

    private static DateOnly? ParseDate(string? iso) =>
        iso is not null && DateOnly.TryParseExact(iso, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    public async Task<OcrResultDto?> GetCurrentAsync(Guid sessionId, bool isAdministrator, CancellationToken ct)
    {
        var current = await db.DocumentOcrResults.AsNoTracking().Include(r => r.Fields)
            .Where(r => r.KycSessionId == sessionId && r.IsCurrent).OrderByDescending(r => r.CreatedAt).FirstOrDefaultAsync(ct);
        if (current is null) return null;
        var stored = await StoredIdentifierResultIds(sessionId, ct);
        // The applicant-facing view: no source readings, no text indicators.
        return (await WithDetailsAsync(sessionId, [ToDto(current, isAdministrator && stored.Contains(current.Id), staff: false)], ct))[0];
    }

    /// <summary>Adds what the gate would decide about each detail, to the readings it is deciding on.</summary>
    private async Task<List<OcrResultDto>> WithDetailsAsync(Guid sessionId, List<OcrResultDto> results, CancellationToken ct)
    {
        if (await CaseFacts.LoadAsync(db, sessionId, ct) is not { } facts) return results;
        var details = DetailValidation.For(facts, Today()).Where(d => d.ReadingId != null).ToDictionary(d => d.ReadingId!.Value);
        return results.Select(r => !details.TryGetValue(r.Id, out var d) ? r : r with
        {
            DetailRuleset = d.Ruleset,
            DetailChecks = d.Checks.Select(c => new DetailCheckDto(c.Rule, c.Fields, c.Outcome.ToString(), c.Reason,
                DetailValidation.Explain(c.Outcome, c.Reason))).ToList(),
            Fields = r.Fields.Select(f => d.Fields.FirstOrDefault(v => v.Field == f.Name) is not { } v ? f : f with
            {
                Mandatory = v.Mandatory, DetailOutcome = v.Outcome.ToString(), DetailReason = v.Reason,
                DetailExplanation = DetailValidation.Explain(v.Outcome, v.Reason),
            }).ToList(),
        }).ToList();
    }

    public async Task<List<OcrResultDto>> GetAllAsync(Guid sessionId, bool isAdministrator, CancellationToken ct)
    {
        var all = await db.DocumentOcrResults.AsNoTracking().Include(r => r.Fields)
            .Where(r => r.KycSessionId == sessionId).OrderByDescending(r => r.CreatedAt).ToListAsync(ct);
        var stored = await StoredIdentifierResultIds(sessionId, ct);
        var texts = await db.DocumentOcrTexts.AsNoTracking().Where(t => t.KycSessionId == sessionId)
            .Select(t => new { t.DocumentOcrResultId, Unmasked = t.UnmaskedCiphertext != null })
            .ToDictionaryAsync(t => t.DocumentOcrResultId, t => t.Unmasked, ct);
        return await WithDetailsAsync(sessionId, all.Select(r => ToDto(r, isAdministrator && stored.Contains(r.Id)) with
        {
            HasText = texts.ContainsKey(r.Id),
            CanUnmaskText = isAdministrator && texts.GetValueOrDefault(r.Id),
        }).ToList(), ct);
    }

    public async Task<UnmaskIdentifierResponse> UnmaskAsync(Guid sessionId, Guid resultId, UnmaskIdentifierRequest request,
        AdminActor actor, bool isAdministrator, CancellationToken ct)
    {
        var result = await db.DocumentOcrResults.AsNoTracking().Include(r => r.Fields)
            .SingleOrDefaultAsync(r => r.Id == resultId && r.KycSessionId == sessionId, ct)
            ?? throw new KeyNotFoundException("OCR result not found.");
        var reason = request.Reason.Trim();
        var field = result.Fields.SingleOrDefault(f => f.FieldName == request.FieldName);
        var details = new { sessionId, resultId, fieldName = request.FieldName, documentType = result.DocumentType, reason };

        void Deny(string why)
        {
            audit.Record(actor, "IDENTIFIER_UNMASK_DENIED", nameof(DocumentOcrResult), resultId.ToString(), null, new
            {
                details.sessionId, details.resultId, details.fieldName, details.documentType, details.reason, denial = why,
            });
        }

        if (!isAdministrator)
        {
            Deny("NOT_ADMINISTRATOR");
            await db.SaveChangesAsync(ct);
            throw new UnauthorizedAccessException("Only an Administrator can reveal a full identifier.");
        }
        if (reason.Length < 10)
        {
            Deny("REASON_TOO_SHORT");
            await db.SaveChangesAsync(ct);
            throw new WorkflowViolationException("UNMASK_REASON_REQUIRED", "A reason of at least 10 characters is required.");
        }
        if (result.DocumentType is { } t && MaskingPolicyRegistry.NeverUnmaskable.Contains(t))
        {
            Deny("DOCUMENT_TYPE_NEVER_UNMASKABLE");
            await db.SaveChangesAsync(ct);
            throw new WorkflowViolationException("IDENTIFIER_NOT_UNMASKABLE",
                "Aadhaar numbers are never stored beyond the last 4 digits and cannot be revealed.");
        }
        if (field is null || !field.IsPrimaryIdentifier)
        {
            Deny("NOT_A_PRIMARY_IDENTIFIER");
            await db.SaveChangesAsync(ct);
            throw new WorkflowViolationException("NOT_UNMASKABLE", "Only the document's primary identification number is masked.");
        }

        var row = await db.RestrictedIdentifiers.AsNoTracking()
            .SingleOrDefaultAsync(x => x.DocumentOcrResultId == resultId && x.FieldName == field.FieldName, ct);
        if (row is null)
        {
            Deny("NOT_STORED_OR_PURGED");
            await db.SaveChangesAsync(ct);
            throw new IdentifierUnavailableException("The full identifier is no longer stored (it is deleted together with the images).");
        }

        string value;
        try
        {
            value = vault.Reveal(resultId, row.FieldName, row.KeyId, row.Nonce, row.Tag, row.Ciphertext);
        }
        catch (CryptographicException)
        {
            logger.LogError("Restricted identifier of OCR result {ResultId} failed decryption", resultId);
            Deny("DECRYPTION_FAILED");
            await db.SaveChangesAsync(ct);
            throw new IdentifierUnavailableException("The stored identifier could not be decrypted. The incident was logged.");
        }

        audit.Record(actor, "IDENTIFIER_UNMASKED", nameof(DocumentOcrResult), resultId.ToString(), null, details);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Identifier field {Field} of OCR result {ResultId} revealed to {User}", field.FieldName, resultId, actor.UserName);
        return new UnmaskIdentifierResponse(field.FieldName, value, UnmaskDisplaySeconds,
            "This access has been recorded in the audit log. Do not copy, store or share the value.");
    }

    public async Task<int> PurgeForEvidenceAsync(Guid sessionId, IReadOnlyCollection<Guid> evidenceIds, AdminActor actor, CancellationToken ct)
    {
        if (evidenceIds.Count == 0) return 0;
        preservation.ThrowIfActive();
        var resultIds = await db.DocumentOcrResults.Where(r => r.KycSessionId == sessionId
                && (evidenceIds.Contains(r.FrontEvidenceId) || (r.BackEvidenceId != null && evidenceIds.Contains(r.BackEvidenceId.Value))))
            .Select(r => r.Id).ToListAsync(ct);
        if (resultIds.Count == 0) return 0;
        var texts = await db.DocumentOcrTexts.Where(t => resultIds.Contains(t.DocumentOcrResultId) && t.UnmaskedCiphertext != null)
            .ToListAsync(ct);
        foreach (var t in texts)
        {
            t.UnmaskedNonce = t.UnmaskedTag = t.UnmaskedCiphertext = null;
            t.UnmaskedPurgedAt = clock.GetUtcNow();
            audit.Record(actor, "OCR_TEXT_PURGED", nameof(DocumentOcrResult), t.DocumentOcrResultId.ToString(), null,
                new { sessionId, resultId = t.DocumentOcrResultId, reason = "Source images deleted" });
        }
        var rows = await db.RestrictedIdentifiers.Where(x => resultIds.Contains(x.DocumentOcrResultId)).ToListAsync(ct);
        foreach (var row in rows)
        {
            db.RestrictedIdentifiers.Remove(row);
            audit.Record(actor, "IDENTIFIER_PURGED", nameof(DocumentOcrResult), row.DocumentOcrResultId.ToString(), null,
                new { sessionId, resultId = row.DocumentOcrResultId, row.FieldName, row.DocumentType, reason = "Source images deleted" });
        }
        return rows.Count + texts.Count;
    }

    public async Task<int> PurgeSessionAsync(Guid sessionId, AdminActor actor, CancellationToken ct)
    {
        const string reason = "Final decision";
        preservation.ThrowIfActive();
        var texts = await db.DocumentOcrTexts.Where(t => t.KycSessionId == sessionId && t.UnmaskedCiphertext != null).ToListAsync(ct);
        foreach (var t in texts)
        {
            t.UnmaskedNonce = t.UnmaskedTag = t.UnmaskedCiphertext = null;
            t.UnmaskedPurgedAt = clock.GetUtcNow();
            audit.Record(actor, "OCR_TEXT_PURGED", nameof(DocumentOcrResult), t.DocumentOcrResultId.ToString(), null,
                new { sessionId, resultId = t.DocumentOcrResultId, reason });
        }
        var rows = await db.RestrictedIdentifiers.Where(x => x.KycSessionId == sessionId).ToListAsync(ct);
        foreach (var row in rows)
        {
            db.RestrictedIdentifiers.Remove(row);
            audit.Record(actor, "IDENTIFIER_PURGED", nameof(DocumentOcrResult), row.DocumentOcrResultId.ToString(), null,
                new { sessionId, resultId = row.DocumentOcrResultId, row.FieldName, row.DocumentType, reason });
        }
        return rows.Count + texts.Count;
    }

    public async Task<DocumentTypesDto> GetDocumentTypesAsync(CancellationToken ct)
    {
        var catalogue = await processing.GetDocumentCatalogueAsync(ct);
        var docs = MaskingPolicyRegistry.PrimaryIdentifiers.Select(kv =>
        {
            var c = catalogue?.Documents.FirstOrDefault(d => d.Id == kv.Key);
            return new DocumentTypeDto(kv.Key, c?.DisplayName ?? kv.Key, kv.Value, MaskingPolicyRegistry.DisplayFormats[kv.Key],
                !MaskingPolicyRegistry.NeverUnmaskable.Contains(kv.Key),
                c?.Fields.Select(f => new DocumentTypeFieldDto(f.Name, f.Label, f.Type, f.Required, f.Sensitivity, f.Validator)).ToList()
                ?? []);
        }).ToList();
        return new DocumentTypesDto(catalogue?.Version ?? "unavailable", masking.Version, catalogue is not null, docs);
    }

    public async Task<OcrConfigurationDto> GetConfigurationAsync(CancellationToken ct)
    {
        var health = await processing.GetHealthAsync(ct);
        var catalogue = await processing.GetDocumentCatalogueAsync(ct);
        var o = health?.Ocr;
        return new OcrConfigurationDto(masking.Version, MaskingCanBeDisabled: false, [Roles.Administrator],
            MaskingPolicyRegistry.NeverUnmaskable.ToList(), 10, o?.Engine, o?.Version, o?.State, o?.IsMock,
            o?.CatalogueVersion ?? catalogue?.Version, o?.SchemaVersion, catalogue?.Thresholds, o?.MaxConcurrency, o?.TimeoutSeconds,
            health is not null);
    }

    // mapping

    public static OcrResultDto ToDto(DocumentOcrResult r, bool canUnmask, bool staff = true)
    {
        var warnings = Parse(r.WarningsJson);
        var review = Parse(r.ReviewReasonsJson);
        var retry = Parse(r.RetryReasonsJson);
        var reject = Parse(r.RejectReasonsJson);
        return new OcrResultDto(
            r.Id, r.Attempt, r.IsCurrent, r.DocumentType, (double)r.ClassificationConfidence, r.RecommendedAction, VerificationLabel,
            r.IsMock, r.Engine, r.EngineVersion, r.SchemaVersion, r.CatalogueVersion, r.MaskingPolicyVersion,
            r.Fields.OrderBy(f => f.SortOrder).Select(f => ToDto(f, staff)).ToList(), warnings, review, retry,
            Guidance(warnings.Concat(retry), reject, review),
            new Dictionary<string, int>
            {
                ["preprocessMs"] = r.PreprocessMs, ["ocrMs"] = r.OcrMs, ["extractionMs"] = r.ExtractionMs, ["totalMs"] = r.TotalMs,
            },
            canUnmask && r.DocumentType is not null && !MaskingPolicyRegistry.NeverUnmaskable.Contains(r.DocumentType),
            r.CreatedAt, reject, r.ExpiryStatus, r.ExpiryCode, r.ExpiryEvaluatedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            r.ExpiryTimeZone, r.RequirementKey, r.RequirementOutcome, r.OutcomeReasonsJson is null ? null : Parse(r.OutcomeReasonsJson),
            r.RegistryVersion, Parse(r.FieldNotesJson));
    }

    private static OcrFieldDto ToDto(DocumentOcrField f, bool staff) => new(
        f.FieldName, f.Label,
        Value: f.IsPrimaryIdentifier ? null : f.DisplayValue,
        MaskedValue: f.IsPrimaryIdentifier ? f.DisplayValue : null,
        f.IsPrimaryIdentifier, f.Sensitivity, (double)f.OcrConfidence, (double)f.ExtractionConfidence, f.Band,
        f.ValidationStatus, f.ValidationCode, f.Required, f.Side, f.CanonicalKey, f.FieldStatus, f.Source, f.Reconciliation,
        staff && f.CandidatesJson is not null ? JsonSerializer.Deserialize<List<OcrCandidateDto>>(f.CandidatesJson, Json) : null,
        f.NotesJson is null ? null : Parse(f.NotesJson));

    /// <summary>Applicant-facing advice for the codes returned by the OCR service. Contains no extracted values.</summary>
    public static List<string> Guidance(IEnumerable<string> codes, IEnumerable<string>? rejectCodes = null,
        IEnumerable<string>? reviewCodes = null)
    {
        var review = (reviewCodes ?? []).ToHashSet();
        // Only a recapture request asks for a new photo; an unread value that goes to a reviewer is not the applicant's to fix.
        var set = codes.Concat(review.Where(c => !IsUnreadCode(c))).ToHashSet();
        var g = new List<string>();
        if (rejectCodes?.Contains("DOCUMENT_EXPIRED") == true)
        {
            g.Add("This driving licence has expired and cannot be accepted. Please use a valid, unexpired identity document.");
            return g;
        }
        if (set.Contains("FULL_AADHAAR_VISIBLE"))
            g.Add("Your Aadhaar shows the full 12-digit number. For your privacy, please use a masked Aadhaar (only the last 4 digits " +
                  "visible), which you can download from UIDAI. Only the last 4 digits were kept.");
        if (set.Contains("UNSUPPORTED_DOCUMENT") || set.Contains("TEXT_NOT_FOUND"))
            g.Add("The document could not be recognised. Supported documents: Aadhaar, PAN card, Indian passport, driving licence, voter ID.");
        if (set.Contains("IMAGE_GLARE")) g.Add("Glare was detected. Tilt the card slightly or move away from direct light.");
        if (set.Contains("IMAGE_BLURRY")) g.Add("The photo looks blurred. Hold the card steady and let the camera focus.");
        if (set.Contains("IMAGE_LOW_RESOLUTION")) g.Add("Move the card closer so that it fills most of the frame.");
        if (set.Contains("IMAGE_TOO_DARK") || set.Contains("IMAGE_LOW_CONTRAST")) g.Add("Use more light, and avoid shadows on the card.");
        if (set.Contains("DOCUMENT_EXPIRED")) g.Add("The document appears to have expired. A reviewer will check it.");
        if (set.Contains("EXPIRY_DATE_INVALID") || set.Contains("EXPIRY_DATE_AMBIGUOUS") || set.Contains("EXPIRY_UNCERTAIN"))
            g.Add("The licence's validity date could not be read with certainty. A reviewer will check it.");
        if (set.Any(IsUnreadCode))
            g.Add("Some details could not be read clearly. Please retake the photo with the whole card in view.");
        else if (review.Any(IsUnreadCode))
            g.Add("Some details could not be read with certainty. A reviewer will check them.");
        return g;
    }

    private static bool IsUnreadCode(string c) =>
        !c.StartsWith("EXPIRY_", StringComparison.Ordinal) && (c.EndsWith("_NOT_READ") || c.EndsWith("_LOW_CONFIDENCE")
            || c.EndsWith("_CHECKSUM_FAILED") || c.EndsWith("_INVALID_FORMAT"));

    /// <summary>Applicant-facing station failure message for an expired driving licence (REJECT, rule R1).</summary>
    public const string ExpiredLicenceMessage =
        "The driving licence has expired (its validity date has passed). An expired licence cannot be accepted. " +
        "Please capture a valid, unexpired identity document.";

    /// <summary>Applicant-facing station failure message for a RETRY recommendation (no values).</summary>
    public static string RetryMessage(DocumentAnalyzeResponse r)
    {
        if (r.RetryReasons.Contains("UNSUPPORTED_DOCUMENT") || r.RetryReasons.Contains("TEXT_NOT_FOUND"))
            return "The document could not be recognised as a supported identity document (Aadhaar, PAN, passport, driving licence or voter ID).";
        var unreadable = r.Fields.Where(f => f.Required && r.RetryReasons.Any(c => c.StartsWith(f.Name.ToUpperInvariant() + "_")))
            .Select(f => f.Label.ToLowerInvariant()).Distinct().ToList();
        var what = unreadable.Count > 0 ? $" ({string.Join(", ", unreadable)})" : "";
        return $"Some document details could not be read reliably{what}. Please retake the photo in good light, avoiding glare.";
    }

    private async Task<HashSet<Guid>> StoredIdentifierResultIds(Guid sessionId, CancellationToken ct) =>
        (await db.RestrictedIdentifiers.AsNoTracking().Where(x => x.KycSessionId == sessionId)
            .Select(x => x.DocumentOcrResultId).ToListAsync(ct)).ToHashSet();

    private static List<string> Parse(string? json) =>
        json is null ? [] : JsonSerializer.Deserialize<List<string>>(json, Json) ?? [];

    private static string? Codes(List<string> codes) =>
        codes.Count == 0 ? null : JsonSerializer.Serialize(codes.Take(12).Select(c => Cut(c, 64)), Json);

    private static decimal Clamp(double v) => Math.Round((decimal)Math.Clamp(v, 0, 1), 4);

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];
}
