using System.Text.Json;
using Kyc.API.DTOs;
using Kyc.API.DTOs.Processing;
using Kyc.API.Entities;
using Kyc.API.Configuration;
using Kyc.API.Interfaces;
using Kyc.API.Services.FaceMatch;
using Kyc.API.Services.Liveness;
using Microsoft.Extensions.Options;
using Kyc.API.Models;
using Kyc.API.Services.Ocr;
using Kyc.API.Services.Shadow;

namespace Kyc.API.Services.Workflow;

public abstract record StepOutcome
{
    public sealed record Passed(string Message) : StepOutcome;
    public sealed record Failed(string Reason) : StepOutcome;
    public sealed record NeedsReview(string Reason) : StepOutcome;
}

/// <summary>Everything a station processor needs; results are collected and persisted by the caller.</summary>
public sealed class StationExecutionContext(
    KycSession session,
    WorkflowRuntime runtime,
    Func<EvidenceType, CancellationToken, Task<byte[]?>> loadEvidence,
    string scenario,
    TimeProvider clock,
    Func<EvidenceType, CancellationToken, Task<CapturedEvidence?>>? findEvidence = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public KycSession Session => session;
    public WorkflowRuntime Runtime => runtime;
    public StationSnapshot Config => runtime.CurrentConfig;
    public string Scenario => scenario;
    public int Attempt => runtime.CurrentProgress.RetriesUsed + 1;
    public List<VerificationResult> Results { get; } = [];

    // Phase 5 stage 5 (requirement sessions only): what to verify, how to read it, and what each requirement's outcome was.
    public Func<CancellationToken, Task<IReadOnlyList<RequirementWork>>>? RequirementWorkLoader { get; init; }
    public Func<Guid, CancellationToken, Task<byte[]>>? EvidenceReader { get; init; }
    public List<RequirementOutcome> RequirementOutcomes { get; } = [];
    public Task<byte[]> ReadEvidenceAsync(Guid evidenceId, CancellationToken ct) =>
        EvidenceReader is null ? throw new InvalidOperationException("No evidence reader.") : EvidenceReader(evidenceId, ct);

    public Task<byte[]?> LoadAsync(EvidenceType type, CancellationToken ct) => loadEvidence(type, ct);

    /// <summary>Metadata (id, attempt) of the current evidence of a type, without its content.</summary>
    public Task<CapturedEvidence?> FindEvidenceAsync(EvidenceType type, CancellationToken ct) =>
        findEvidence?.Invoke(type, ct) ?? Task.FromResult<CapturedEvidence?>(null);

    public static ImagePayload Payload(byte[] bytes) =>
        new(Convert.ToBase64String(bytes), bytes[0] == 0x89 ? "image/png" : "image/jpeg");

    public string RequestId => $"{session.Reference}-{runtime.CurrentStation}-{Attempt}";

    /// <summary>Machine code for a check that got no answer (D7): PROCESSING_UNAVAILABLE, _UNSUPPORTED or _FAILED.</summary>
    public static string NoAnswerCode(ProcessingResponse raw) =>
        raw.Status is "UNSUPPORTED" or "FAILED" ? $"PROCESSING_{raw.Status}" : "PROCESSING_UNAVAILABLE";

    /// <summary>Records a check that could not be made: never a pass, never the applicant's fault. Returns the review reason.</summary>
    public string CouldNotCheck(CheckType type, ProcessingResponse raw, string what, string tag = "")
    {
        var message = $"{what} could not be performed ({NoAnswerCode(raw)})";
        AddResult(type, CheckStatus.INCONCLUSIVE, null, null, raw, tag + message);
        return message;
    }

    /// <summary>WARNING or INCONCLUSIVE when a real detector is not satisfied; null when it has no doubt.</summary>
    public static CheckStatus? DoubtStatus(DocumentDetectionResponse detection) => detection switch
    {
        { IsMock: true } => null,
        { Status: "FAILED" } => CheckStatus.INCONCLUSIVE,
        { Status: "LOW_CONFIDENCE", DocumentDetected: true } => CheckStatus.WARNING,
        _ => null,
    };

    /// <summary>
    /// Records a real detector's doubt and returns why a person is needed; null when it has none. Quality issues are a warning
    /// and a missing outline is inconclusive: neither is a pass (D8), and neither means the service did not run.
    /// </summary>
    public string? DetectionDoubt(DocumentDetectionResponse detection, string tag = "")
    {
        if (DoubtStatus(detection) is not { } status) return null;
        var issues = detection.Quality?.Issues is { Count: > 0 } found ? $" ({string.Join(", ", found)})" : "";
        var message = (status == CheckStatus.WARNING ? "Document detected with quality issues" : "No document outline was found") + issues;
        AddResult(CheckType.DOCUMENT_DETECTION, status, null, null, detection, tag + message);
        return message;
    }

    /// <summary>Every check result is created here, so a mock can never be recorded as passed (or as anything but simulated).</summary>
    public void AddResult(CheckType type, CheckStatus status, double? score, decimal? threshold, ProcessingResponse raw, string summary)
    {
        var simulated = raw.IsMock || raw.Status == "SIMULATED";
        Results.Add(new VerificationResult
        {
            Id = Guid.NewGuid(),
            KycSessionId = session.Id,
            Station = runtime.CurrentStation,
            CheckType = type,
            Status = simulated ? CheckStatus.SIMULATED : status,
            Score = score is null ? null : Math.Round((decimal)score.Value, 4),
            Threshold = threshold,
            IsMock = simulated,
            Attempt = Attempt,
            Summary = summary,
            ResultJson = JsonSerializer.Serialize(raw, raw.GetType(), Json),
            CreatedAt = clock.GetUtcNow(),
        });
    }
}

public interface IStationProcessor
{
    StationKey Station { get; }
    Task<StepOutcome> ExecuteAsync(StationExecutionContext ctx, CancellationToken ct);
}

/// <remarks>
/// Contained (D6): apart from <see cref="RequirementDocumentVerifier"/>, this is the legacy single-document path. Safety fixes only;
/// new behaviour belongs to the requirements-driven workflow. See docs/programme/WORKFLOW_MIGRATION_PLAN.md.
/// </remarks>
public sealed class DocumentVerificationProcessor(IProcessingClient processing, IDocumentOcrService ocr, ShadowQualityCapture shadow, TimeProvider clock,
    RequirementDocumentVerifier requirementVerifier, FaceMatchService faceMatch) : IStationProcessor
{
    public StationKey Station => StationKey.DOCUMENT_VERIFICATION;

    public async Task<StepOutcome> ExecuteAsync(StationExecutionContext ctx, CancellationToken ct)
    {
        var outcome = await VerifyAsync(ctx, ct);
        // The photograph on the document is located right after the document is read, before any selfie exists. It never changes
        // the outcome of this station; a missing portrait is judged at the face comparison. A document to be retaken is skipped.
        if (faceMatch.Enabled && outcome is not StepOutcome.Failed)
            await faceMatch.PreparePortraitsAsync(ctx.Session,
                data => ctx.Runtime.RecordActivity(KycEventType.FACE_MATCH_EVIDENCE_READ, "Evidence read for portrait extraction", data),
                ct, save: false, correlationId: ctx.RequestId);
        return outcome;
    }

    private async Task<StepOutcome> VerifyAsync(StationExecutionContext ctx, CancellationToken ct)
    {
        // An identified route is read only through the requirement verifier, from the pages of its current selection.
        if (ctx.Runtime.Snapshot.IsRouted && !ctx.Config.OcrEnabled)
            return new StepOutcome.NeedsReview("Document reading is switched off; the identified document was not read");
        // Stage 5: a requirements session verifies every completed requirement independently. Legacy sessions run the code below unchanged.
        if (ctx.Runtime.UsesRequirements && (ctx.Config.OcrEnabled || ctx.Runtime.ManualReviewRequired && (ctx.RequirementWorkLoader is null || (await ctx.RequirementWorkLoader(ct)).Count == 0)))
            return await requirementVerifier.ExecuteAsync(ctx, ct);
        // "Ask a person" on a legacy session: nothing is read, so no value can be inferred from an image nobody checked.
        if (!ctx.Runtime.UsesRequirements && ctx.Runtime.DocumentHeldForReview)
            return new StepOutcome.NeedsReview("A person was asked to check the document; it was not read automatically");

        var cfg = ctx.Config;
        var front = await ctx.LoadAsync(EvidenceType.DOCUMENT_FRONT, ct)
            ?? throw new WorkflowViolationException("EVIDENCE_MISSING", "Document front image is missing.");
        var back = await ctx.LoadAsync(EvidenceType.DOCUMENT_BACK, ct);
        var frontPayload = StationExecutionContext.Payload(front);
        string? reviewReason = null;

        var detectStarted = clock.GetUtcNow();
        var detectTimer = System.Diagnostics.Stopwatch.StartNew();
        var detection = await processing.DetectDocumentAsync(new(ctx.RequestId, frontPayload, ctx.Scenario), ct);
        if (ctx.DetectionDoubt(detection) is { } doubt)
            reviewReason = doubt;
        else if (detection.NotAnswered)
            reviewReason = ctx.CouldNotCheck(CheckType.DOCUMENT_DETECTION, detection, "Document detection");
        else
        {
            await RecordShadowBaselineAsync(ctx, front, detection, detectStarted, detectTimer.ElapsedMilliseconds, ct);
            ctx.AddResult(CheckType.DOCUMENT_DETECTION, detection.DocumentDetected ? CheckStatus.PASSED : CheckStatus.FAILED,
                null, null, detection, detection.DocumentDetected ? "Document detected" : "No document detected");
            if (!detection.DocumentDetected)
            {
                var issues = detection.Quality?.Issues is { Count: > 0 } q ? $" ({string.Join(", ", q)})" : "";
                return Fail(ctx, $"No document detected in the image{issues}");
            }
        }

        string? docType = null;
        if (cfg.OcrEnabled)
        {
            // Phase 2: OCR reads the document and classifies it from its text (one OCR pass per image).
            var (failure, analysedType, review) = await AnalyseAsync(ctx, front, back, ct);
            if (failure is not null) return failure;
            docType = analysedType;
            reviewReason ??= review;
            // The back was waived because the front looked like a PAN; a full reading that says otherwise needs a person.
            if (back is null && ctx.Runtime.Snapshot[StationKey.DOCUMENT_CAPTURE].RequireBackSide && docType != "PAN") reviewReason ??= "The back of this document was not captured";

            if (back is not null)
            {
                // Simulated (mock) QR / barcode check on the back side, unchanged from Phase 1.
                var qr = await processing.ReadQrBarcodeAsync(
                    new(ctx.RequestId, StationExecutionContext.Payload(back), ctx.Scenario, docType, "BACK"), ct);
                if (qr.NotAnswered)
                {
                    var noQr = ctx.CouldNotCheck(CheckType.QR_BARCODE, qr, "The QR / barcode check");
                    reviewReason ??= noQr;
                }
                else
                    ctx.AddResult(CheckType.QR_BARCODE, qr.CodeDetected ? CheckStatus.PASSED : CheckStatus.SKIPPED, null, null, qr,
                        qr.CodeDetected ? $"{qr.Symbology} decoded" : "No QR / barcode present");
            }
        }
        else
        {
            var classification = await processing.ClassifyDocumentAsync(new(ctx.RequestId, frontPayload, ctx.Scenario), ct);
            if (classification.NotAnswered)
            {
                var noType = ctx.CouldNotCheck(CheckType.DOCUMENT_CLASSIFICATION, classification, "Document classification");
                reviewReason ??= noType;
            }
            else
            {
                var classified = classification.DocumentType != "UNKNOWN" && (decimal)classification.Confidence >= cfg.MinConfidence;
                ctx.AddResult(CheckType.DOCUMENT_CLASSIFICATION, classified ? CheckStatus.PASSED : CheckStatus.FAILED,
                    classification.Confidence, cfg.MinConfidence, classification, $"Classified as {classification.DocumentType}");
                if (!classified) return Fail(ctx, "The document type could not be determined confidently");
                docType = classification.DocumentType;
                ctx.Session.DocumentType = docType;
            }
        }

        if (cfg.FraudCheckEnabled)
        {
            var fraud = await processing.DetectFraudAsync(new(ctx.RequestId, frontPayload, ctx.Scenario, docType, "FRONT"), ct);
            if (fraud.NotAnswered)
            {
                var noFraud = ctx.CouldNotCheck(CheckType.FRAUD_DETECTION, fraud, "The fraud check");
                reviewReason ??= noFraud;
            }
            else
            {
                var status = fraud.RiskLevel switch { "HIGH" => CheckStatus.FAILED, "MEDIUM" => CheckStatus.WARNING, "LOW" => CheckStatus.PASSED, _ => CheckStatus.INCONCLUSIVE };
                ctx.AddResult(CheckType.FRAUD_DETECTION, status, fraud.RiskScore, null, fraud,
                    $"Risk {fraud.RiskLevel}" + (fraud.Signals.Count > 0 ? $": {string.Join(", ", fraud.Signals.Select(s => s.Code))}" : ""));
                if (fraud.RiskLevel == "HIGH") reviewReason ??= "Document fraud signals detected (simulated)";
                else if (status == CheckStatus.INCONCLUSIVE) reviewReason ??= "The fraud check was inconclusive";
            }
        }

        ctx.Runtime.RecordActivity(KycEventType.DOCUMENT_VALIDATED, "Document validation completed",
            new { documentType = docType, passed = true, manualReview = reviewReason is not null });
        return reviewReason is null
            ? new StepOutcome.Passed($"{docType} document text read by OCR (not verified with the issuer)")
            : new StepOutcome.NeedsReview(reviewReason);
    }

    /// <summary>
    /// Runs (or, when this capture attempt was already analysed, reuses) the document analysis, records value-free
    /// check results and maps the recommendation onto the workflow. Returns a failure, or
    /// (documentType, reviewReason) otherwise.
    /// </summary>
    private async Task<(StepOutcome? Failure, string? DocumentType, string? ReviewReason)> AnalyseAsync(StationExecutionContext ctx, byte[] front, byte[]? back, CancellationToken ct)
    {
        var cfg = ctx.Config;
        var frontEvidence = await ctx.FindEvidenceAsync(EvidenceType.DOCUMENT_FRONT, ct)
            ?? throw new WorkflowViolationException("EVIDENCE_MISSING", "Document front image is missing.");
        var backEvidence = back is null ? null : await ctx.FindEvidenceAsync(EvidenceType.DOCUMENT_BACK, ct);
        ctx.Runtime.RecordActivity(KycEventType.OCR_STARTED, "OCR started", new { sides = back is null ? 1 : 2 });

        var result = await ocr.FindForAttemptAsync(ctx.Session.Id, ctx.Attempt, frontEvidence.Id, ct);
        DocumentAnalyzeResponse? response = null;
        if (result is null)
        {
            var images = new List<AnalyzeImage> { new("FRONT", StationExecutionContext.Payload(front)) };
            if (back is not null) images.Add(new("BACK", StationExecutionContext.Payload(back)));
            try
            {
                response = await processing.AnalyzeDocumentAsync(new(ctx.RequestId, null, images, ctx.Scenario, IncludeText: true), ct);
            }
            catch (ProcessingRejectedException rejected)
            {
                ctx.AddResult(CheckType.OCR, CheckStatus.FAILED, 0, null,
                    new OcrSummaryResponse { Status = "FAILED", RecommendedAction = "RETRY", RetryReasons = [rejected.Reason] },
                    $"Image rejected: {rejected.Reason}");
                ctx.Runtime.RecordActivity(KycEventType.OCR_COMPLETED, "OCR could not process the image", new { reason = rejected.Reason });
                return (Fail(ctx, rejected.Reason switch
                {
                    "IMAGE_TOO_DARK" => "The photo is too dark to read. Please retake it in better light.",
                    "IMAGE_TOO_SMALL" or "IMAGE_DIMENSIONS_TOO_LARGE" => "The photo size is not supported. Please retake it.",
                    _ => "The photo could not be read. Please retake it.",
                }), null, null);
            }
            // Nothing was read: nothing is stored as a reading, and the applicant is not asked to retake a photo for it.
            if (response.Unavailable)
            {
                var reason = ctx.CouldNotCheck(CheckType.OCR, new OcrSummaryResponse { Status = response.Status, IsMock = response.IsMock, Provider = response.Provider }, "Document reading");
                ctx.Runtime.RecordActivity(KycEventType.OCR_COMPLETED, "OCR was not available", new { reason = StationExecutionContext.NoAnswerCode(response) });
                return (null, null, reason);
            }
            result = await ocr.RecordAsync(ctx.Session.Id, ctx.Attempt, frontEvidence.Id, backEvidence?.Id, response, ct);
        }

        var summary = new OcrSummaryResponse
        {
            Status = result.IsMock ? "SIMULATED" : result.RecommendedAction switch { "PROCEED" => "SUCCESS", "MANUAL_REVIEW" => "LOW_CONFIDENCE", _ => "FAILED" },
            IsMock = result.IsMock,
            Provider = result.Engine,
            ProcessingTimeMs = result.TotalMs,
            OcrResultId = result.Id,
            SchemaVersion = result.SchemaVersion,
            CatalogueVersion = result.CatalogueVersion,
            MaskingPolicyVersion = result.MaskingPolicyVersion,
            DocumentType = result.DocumentType,
            ClassificationConfidence = (double)result.ClassificationConfidence,
            RecommendedAction = result.RecommendedAction,
            FieldCount = result.Fields.Count(f => f.DisplayValue is not null),
            ReviewReasons = Codes(result.ReviewReasonsJson),
            RetryReasons = Codes(result.RetryReasonsJson),
            RejectReasons = Codes(result.RejectReasonsJson),
            ExpiryStatus = result.ExpiryStatus,
            ExpiryCode = result.ExpiryCode,
            Warnings = Codes(result.WarningsJson),
            Timings = new() { ["totalMs"] = result.TotalMs, ["ocrMs"] = result.OcrMs },
            Engine = $"{result.Engine} {result.EngineVersion}",
        };

        var docType = result.DocumentType;
        var classified = docType is not null && result.ClassificationConfidence >= cfg.MinConfidence;
        ctx.AddResult(CheckType.DOCUMENT_CLASSIFICATION, classified ? CheckStatus.PASSED : CheckStatus.FAILED,
            (double)result.ClassificationConfidence, cfg.MinConfidence, summary,
            docType is null ? "Not a supported document" : $"Classified as {docType} from the document text");
        if (docType is not null) ctx.Session.DocumentType = docType;

        var required = result.Fields.Where(f => f.Required && f.ValidationStatus != "NOT_APPLICABLE").ToList();
        var minConfidence = required.Count == 0 ? 0 : required.Min(f => Math.Min(f.OcrConfidence, f.ExtractionConfidence));
        var status = result.RecommendedAction switch
        {
            "PROCEED" => CheckStatus.PASSED, "MANUAL_REVIEW" => CheckStatus.WARNING, _ => CheckStatus.FAILED,
        };
        ctx.AddResult(CheckType.OCR, status, (double)minConfidence, null, summary,
            $"{summary.FieldCount} field(s) read; {result.RecommendedAction.Replace('_', ' ').ToLowerInvariant()}");

        if (docType == "PASSPORT" && result.Fields.FirstOrDefault(f => f.FieldName == "mrzStatus") is { } mrz)
        {
            var mrzOk = mrz.DisplayValue == "CHECK_DIGITS_VALID";
            ctx.AddResult(CheckType.MRZ, mrzOk ? CheckStatus.PASSED : mrz.DisplayValue == "CHECK_DIGITS_FAILED" ? CheckStatus.FAILED : CheckStatus.INCONCLUSIVE,
                null, null, summary,
                mrzOk ? "MRZ read by OCR, check digits valid" : $"MRZ {mrz.DisplayValue?.Replace('_', ' ').ToLowerInvariant()}");
        }

        // Event data holds counts, codes and ids only - never extracted values.
        ctx.Runtime.RecordActivity(KycEventType.OCR_COMPLETED, "OCR completed", new
        {
            documentType = docType, fieldCount = summary.FieldCount, recommendedAction = result.RecommendedAction,
            isMock = result.IsMock, ocrResultId = result.Id, reused = response is null,
        });

        if (result.ExpiryStatus is not null)
            ctx.Runtime.RecordActivity(KycEventType.DOCUMENT_EXPIRY_CHECKED, result.ExpiryStatus switch
            {
                ExpiryStatuses.Expired => "Driving licence expired",
                ExpiryStatuses.Valid => "Driving licence validity confirmed",
                _ => "Driving licence expiry could not be established",
            }, new { documentType = docType, expiryStatus = result.ExpiryStatus, expiryCode = result.ExpiryCode, ocrResultId = result.Id });

        // Rule R1: an established expired licence fails the station with an expiry message (never an OCR-failure
        // message) whatever else the result says. Approval stays blocked in review (DocumentOcrService.EnsureApprovableAsync).
        if (result.RecommendedAction == "REJECT" || result.ExpiryStatus == ExpiryStatuses.Expired)
            return (Fail(ctx, DocumentOcrService.ExpiredLicenceMessage), null, null);

        if (result.RecommendedAction == "RETRY" || !classified)
        {
            var message = response is not null ? DocumentOcrService.RetryMessage(response)
                : docType is null ? "The document could not be recognised as a supported identity document."
                : "Some document details could not be read reliably. Please retake the photo.";
            if (docType is not null && !classified && result.RecommendedAction != "RETRY")
                message = "The document type could not be determined confidently";
            return (Fail(ctx, message), null, null);
        }

        string? reviewReason = result.RecommendedAction == "MANUAL_REVIEW"
            ? "OCR needs review: " + string.Join(", ", summary.ReviewReasons.DefaultIfEmpty("uncertain fields"))
            : null;
        var held = DocumentAssurance.ReviewReasons(result).ToList();
        if (held.Count > 0) reviewReason ??= "Document held for a person: " + string.Join(", ", held);
        // An unresolved licence expiry never passes automatically, whatever the recommendation.
        if (result.ExpiryStatus == ExpiryStatuses.Unresolved
            || (result.ExpiryStatus is null && docType == DocumentOcrService.DrivingLicence))
            reviewReason ??= $"Driving licence expiry could not be established ({result.ExpiryCode})";
        return (null, docType, reviewReason);
    }

    private static List<string> Codes(string? json) =>
        json is null ? [] : JsonSerializer.Deserialize<List<string>>(json) ?? [];

    /// <summary>
    /// Phase 2.6: remembers what this synchronous assessment saw so the shadow run can be compared with it. Observation only:
    /// it reads values already computed, changes nothing, and any failure here is swallowed so it can never affect the applicant.
    /// </summary>
    private async Task RecordShadowBaselineAsync(StationExecutionContext ctx, byte[] front, DocumentDetectionResponse detection,
        DateTimeOffset startedAt, long durationMs, CancellationToken ct)
    {
        if (!shadow.Enabled) return;
        try
        {
            var evidence = await ctx.FindEvidenceAsync(EvidenceType.DOCUMENT_FRONT, ct);
            if (evidence is null) return;
            shadow.Record(new BaselineQuality(ctx.Session.Id, evidence.Id, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(front)),
                detection, startedAt, clock.GetUtcNow(), (int)durationMs, ctx.Session.Reference.Length <= 64 ? ctx.Session.Reference : ctx.Session.Reference[..64]));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* measurement only; never affects the applicant */ }
    }

    private static StepOutcome Fail(StationExecutionContext ctx, string reason)
    {
        ctx.Runtime.RecordActivity(KycEventType.DOCUMENT_VALIDATED, "Document validation failed", new { passed = false, reason });
        return new StepOutcome.Failed(reason);
    }
}

public sealed class BiometricVerificationProcessor(IProcessingClient processing, LivenessRunContext liveRun,
    IOptions<LivenessOptions> livenessOptions, IOptions<BiometricsOptions> biometrics, FaceMatchService faceMatch,
    IOptions<FaceMatchOptions> faceMatchOptions) : IStationProcessor
{
    public StationKey Station => StationKey.BIOMETRIC_VERIFICATION;

    public async Task<StepOutcome> ExecuteAsync(StationExecutionContext ctx, CancellationToken ct)
    {
        // Phase 3: when hybrid liveness is enabled the biometric station reports the backend's liveness decision.
        // It never matches the selfie to the document portrait: passport/document face matching is not performed.
        if (livenessOptions.Value.Enabled)
        {
            var liveOutcome = ExecuteLiveness(ctx);
            // Liveness and face matching are independent checks. Selfie recapture (RETRY_REQUIRED) comes first: nothing to compare yet.
            if (!faceMatchOptions.Value.Enabled || liveOutcome is StepOutcome.Failed) return liveOutcome; // a selfie to be retaken is not compared
            return Combine(liveOutcome, await RunFaceMatchAsync(ctx, ct));
        }

        // Asked for a person: no simulated or automatic check may pass this, but the face comparison still runs.
        if (liveRun.Assisted)
        {
            StepOutcome review = new StepOutcome.NeedsReview("Assisted review requested by the applicant");
            return faceMatchOptions.Value.Enabled ? Combine(review, await RunFaceMatchAsync(ctx, ct)) : review;
        }

        var cfg = ctx.Config;
        var selfie = await ctx.LoadAsync(EvidenceType.SELFIE, ct)
            ?? throw new WorkflowViolationException("EVIDENCE_MISSING", "Selfie image is missing.");
        var selfiePayload = StationExecutionContext.Payload(selfie);
        string? notChecked = null; // a check with no answer: a person decides, never a pass and never a retake

        // The simulated face detector is skipped when Phase 4 is on: the real YuNet measurement (inside the face-match step) replaces it.
        if (!faceMatchOptions.Value.Enabled)
        {
            var face = await processing.DetectFaceAsync(new(ctx.RequestId, selfiePayload, ctx.Scenario), ct);
            // FAILED is this detector's answer for "not exactly one face", so only unavailable means no answer.
            if (face.Unavailable)
                notChecked = ctx.CouldNotCheck(CheckType.FACE_DETECTION, face, "Face detection");
            else
            {
                ctx.AddResult(CheckType.FACE_DETECTION, face.FaceCount == 1 ? CheckStatus.PASSED : CheckStatus.FAILED,
                    face.Confidence, null, face, $"{face.FaceCount} face(s) detected");
                if (face.FaceCount == 0) return new StepOutcome.Failed("No face was detected in the selfie");
                if (face.FaceCount > 1) return new StepOutcome.Failed("More than one face was detected in the selfie");
            }
        }

        // Phase 4: the real (gated) face-match path replaces the mock whenever FaceMatch:Enabled is true.
        var faceMatchOutcome = faceMatchOptions.Value.Enabled ? await RunFaceMatchAsync(ctx, ct) : null;

        // The seeded face match is a MOCK. It runs only when a workflow enables it AND Biometrics:AllowMockFaceMatch is true (tests),
        // and never alongside the real path.
        if (!faceMatchOptions.Value.Enabled && cfg.FaceMatchEnabled && biometrics.Value.AllowMockFaceMatch)
        {
            var document = await ctx.LoadAsync(EvidenceType.DOCUMENT_FRONT, ct)
                ?? throw new WorkflowViolationException("EVIDENCE_MISSING", "Document image is required for face matching.");
            ctx.Runtime.RecordActivity(KycEventType.FACE_MATCH_STARTED, "Face matching started");
            var match = await processing.MatchFacesAsync(
                new(ctx.RequestId, StationExecutionContext.Payload(document), selfiePayload, ctx.Scenario), ct);
            if (match.NotAnswered)
            {
                var noMatch = ctx.CouldNotCheck(CheckType.FACE_MATCH, match, "Face matching");
                notChecked ??= noMatch;
            }
            else
            {
                var passed = (decimal)match.Similarity >= cfg.MinConfidence;
                ctx.AddResult(CheckType.FACE_MATCH, passed ? CheckStatus.PASSED : CheckStatus.FAILED,
                    match.Similarity, cfg.MinConfidence, match, $"Similarity {match.Similarity:0.000}");
                ctx.Runtime.RecordActivity(KycEventType.FACE_MATCH_COMPLETED, "Face matching completed",
                    new { similarity = match.Similarity, threshold = cfg.MinConfidence, passed, isMock = match.IsMock });
                if (!passed) return new StepOutcome.Failed("The selfie did not match the document photo closely enough");
            }
        }

        if (cfg.LivenessEnabled)
        {
            ctx.Runtime.RecordActivity(KycEventType.LIVENESS_STARTED, "Liveness check started");
            var live = await processing.CheckLivenessAsync(new(ctx.RequestId, selfiePayload, ctx.Scenario), ct);
            if (live.NotAnswered)
            {
                var noLive = ctx.CouldNotCheck(CheckType.LIVENESS, live, "The liveness check");
                notChecked ??= noLive;
            }
            else
            {
                var passed = (decimal)live.LivenessScore >= cfg.LivenessThreshold;
                ctx.AddResult(CheckType.LIVENESS, passed ? CheckStatus.PASSED : CheckStatus.FAILED,
                    live.LivenessScore, cfg.LivenessThreshold, live, $"Liveness score {live.LivenessScore:0.000} ({live.Method})");
                ctx.Runtime.RecordActivity(KycEventType.LIVENESS_COMPLETED, "Liveness check completed",
                    new { score = live.LivenessScore, threshold = cfg.LivenessThreshold, passed, isMock = live.IsMock });
                if (!passed) return new StepOutcome.Failed("The liveness check did not pass");
            }
        }

        if (faceMatchOutcome is StepOutcome.NeedsReview nr) return nr;
        return notChecked is not null ? new StepOutcome.NeedsReview(notChecked) : new StepOutcome.Passed("Biometric checks passed (simulated)");
    }

    private static StepOutcome Combine(StepOutcome liveness, StepOutcome match) => (liveness, match) switch
    {
        (_, StepOutcome.Failed) => match,
        (StepOutcome.NeedsReview a, StepOutcome.NeedsReview b) => new StepOutcome.NeedsReview(a.Reason + "; " + b.Reason),
        (StepOutcome.NeedsReview, _) => liveness,
        (_, StepOutcome.NeedsReview) => match,
        _ => liveness,
    };

    /// <summary>
    /// Compares every submitted document's portrait with the selfie and records the case-level result as its own check. It never
    /// touches the liveness result, never rejects and never asks for a recapture: anything but a full pass goes to a person.
    /// </summary>
    private async Task<StepOutcome> RunFaceMatchAsync(StationExecutionContext ctx, CancellationToken ct)
    {
        ctx.Runtime.RecordActivity(KycEventType.FACE_MATCH_STARTED, "Face matching started");
        var run = await faceMatch.RunAsync(ctx, ctx.RequestId, ct);
        var options = faceMatchOptions.Value;
        var matched = run.Outcome == FaceMatchOutcome.MATCH;
        var record = new FaceMatchOutcomeRecord
        {
            Status = "SUCCESS", IsMock = false, Provider = run.DetectorId ?? "yunet", Outcome = run.Outcome.ToString(),
            ReasonCodes = run.Comparisons.Select(c => c.ReasonCode).Distinct().ToList(), PolicyVersion = options.PolicyVersion,
            ContractVersion = FaceMatchService.ContractVersion, IdentityMatched = matched, ModelAvailable = run.ModelAvailable,
            ThresholdCalibrated = FaceMatchPolicy.ThresholdCalibrated(options),
        };
        // The applicant sees this summary too, so it points at nothing only staff can open; staff have the per-document list.
        ctx.AddResult(CheckType.FACE_MATCH, matched ? CheckStatus.PASSED : CheckStatus.WARNING, null, null, record, FaceMatchMessages.For(run.Outcome));
        ctx.Runtime.RecordActivity(KycEventType.FACE_MATCH_OUTCOME, "Face match outcome recorded",
            new { outcome = run.Outcome.ToString(), policy = options.PolicyVersion,
                  documents = run.Comparisons.Select(c => new { document = c.DocumentKey, outcome = c.Outcome, reason = c.ReasonCode }) });

        return matched
            ? new StepOutcome.Passed("Every document portrait matched the selfie under the configured policy")
            : new StepOutcome.NeedsReview("Face comparison needs manual review");
    }

    private StepOutcome ExecuteLiveness(StationExecutionContext ctx)
    {
        var decision = liveRun.Decision;
        var attempt = liveRun.Attempt;
        if (decision is null || attempt is null)
            return new StepOutcome.NeedsReview("Liveness outcome was not available");

        // Value-free record: outcome and reason codes only (no scores, frames or landmarks).
        var summary = new LivenessOutcomeRecord
        {
            Status = "SUCCESS", IsMock = false, Provider = attempt.DetectorId ?? "yunet",
            Outcome = decision.Outcome.ToString(), ReasonCodes = decision.Reasons.ToList(), ChallengeCompleted = decision.ChallengeCompleted,
            PolicyVersion = attempt.PolicyVersion, ContractVersion = "liveness-outcome/1.0", IdentityMatched = false,
        };
        var status = decision.Outcome == LivenessOutcome.LIVE_CONFIRMED ? CheckStatus.PASSED
            : decision.Outcome == LivenessOutcome.RETRY_REQUIRED ? CheckStatus.FAILED : CheckStatus.WARNING;
        ctx.AddResult(CheckType.LIVENESS, status, null, null, summary,
            decision.Outcome == LivenessOutcome.SPOOF_SUSPECTED ? "Needs manual review. Identity was not matched."
                : $"{decision.Outcome}: {string.Join(", ", decision.Reasons)}. Identity was not matched.");
        ctx.Runtime.RecordActivity(KycEventType.LIVENESS_OUTCOME, "Liveness outcome recorded",
            new { outcome = decision.Outcome.ToString(), reasons = decision.Reasons, challengeCompleted = decision.ChallengeCompleted, attempt = attempt.AttemptNumber, policy = attempt.PolicyVersion });

        return decision.Outcome switch
        {
            LivenessOutcome.LIVE_CONFIRMED => new StepOutcome.Passed("Liveness confirmed under the tested policy; identity was not matched"),
            LivenessOutcome.RETRY_REQUIRED => new StepOutcome.Failed(LivenessMessages.For(decision.Outcome, decision.PrimaryReason)),
            LivenessOutcome.SPOOF_SUSPECTED => new StepOutcome.NeedsReview("Liveness check needs manual review"),
            _ => new StepOutcome.NeedsReview($"Liveness {decision.Outcome} ({decision.PrimaryReason}); manual review required"),
        };
    }
}

/// <summary>Stored in VerificationResults.ResultJson for the liveness check: decision metadata only.</summary>
public sealed record LivenessOutcomeRecord : ProcessingResponse
{
    public string Outcome { get; init; } = "";
    public List<string> ReasonCodes { get; init; } = [];
    public bool ChallengeCompleted { get; init; }
    public string PolicyVersion { get; init; } = "";
    public string ContractVersion { get; init; } = "";
    /// <summary>Always false in this phase: no face is matched to any document portrait.</summary>
    public bool IdentityMatched { get; init; }
}
