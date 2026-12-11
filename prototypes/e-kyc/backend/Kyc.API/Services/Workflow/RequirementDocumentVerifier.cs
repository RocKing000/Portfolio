using System.Text.Json;
using Kyc.API.DTOs;
using Kyc.API.DTOs.Processing;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Ocr;

namespace Kyc.API.Services.Workflow;

public enum RequirementOutcomeKind { PASSED, RECAPTURE, REVIEW, FAILED }

/// <summary>Requirement-level result of the Document Verification station. Codes are machine codes only (never values).</summary>
public sealed record RequirementOutcome(string Key, string Name, RequirementOutcomeKind Kind, IReadOnlyList<string> Codes, string Message);

/// <summary>One side/page of a completed requirement together with its current evidence.</summary>
public sealed record RequirementWorkSide(RequirementSideSnapshot Side, Guid EvidenceId);

/// <summary>A completed requirement to verify: the immutable snapshot entry and its current evidence, in side order.</summary>
public sealed record RequirementWork(RequirementSnapshot Requirement, IReadOnlyList<RequirementWorkSide> Sides);

/// <summary>
/// Phase 5 stage 5: verifies every completed requirement independently with its own expected document type and policy, all taken
/// from the session's immutable snapshot. The existing OCR service, masking, protected storage and expiry rules are reused unchanged;
/// this class only routes, judges each requirement and aggregates. It is used for requirement sessions only.
/// </summary>
public sealed class RequirementDocumentVerifier(IProcessingClient processing, IDocumentOcrService ocr)
{

    public async Task<StepOutcome> ExecuteAsync(StationExecutionContext ctx, CancellationToken ct)
    {
        var work = ctx.RequirementWorkLoader is null ? [] : await ctx.RequirementWorkLoader(ct);
        // Every document is held for a person: there is nothing to read automatically.
        if (work.Count == 0 && ctx.Runtime.ManualReviewRequired)
            return new StepOutcome.NeedsReview("No document was verified automatically; a person must check what was submitted");
        if (work.Count == 0)
            throw new WorkflowViolationException("EVIDENCE_MISSING", "No completed document requirement has evidence to verify.");

        var index = 0;
        foreach (var w in work)
            ctx.RequirementOutcomes.Add(await VerifyAsync(ctx, w, ++index, ct));

        var outcomes = ctx.RequirementOutcomes;
        string Names(RequirementOutcomeKind k) => string.Join(", ", outcomes.Where(o => o.Kind == k).Select(o => o.Key));

        if (outcomes.Any(o => o.Kind == RequirementOutcomeKind.FAILED))
            return Fail(ctx, outcomes.First(o => o.Kind == RequirementOutcomeKind.FAILED).Message);
        if (outcomes.Any(o => o.Kind == RequirementOutcomeKind.RECAPTURE))
            return Fail(ctx, string.Join(" ", outcomes.Where(o => o.Kind == RequirementOutcomeKind.RECAPTURE).Select(o => o.Message)));

        ctx.Runtime.RecordActivity(KycEventType.DOCUMENT_VALIDATED, "Document validation completed",
            new { passed = true, requirements = outcomes.Count, manualReview = outcomes.Any(o => o.Kind == RequirementOutcomeKind.REVIEW) });
        var review = outcomes.Where(o => o.Kind == RequirementOutcomeKind.REVIEW).ToList();
        return review.Count == 0
            ? new StepOutcome.Passed($"{outcomes.Count} document(s) read by OCR (not verified with the issuer)")
            : new StepOutcome.NeedsReview("Document needs review: " + string.Join("; ", review.Select(o => $"{o.Key} [{string.Join(", ", o.Codes)}]")));
    }

    private async Task<RequirementOutcome> VerifyAsync(StationExecutionContext ctx, RequirementWork w, int index, CancellationToken ct)
    {
        var req = w.Requirement;
        var frontSide = w.Sides[0];
        var backSide = w.Sides.Count > 1 ? w.Sides[1] : null;
        var tag = $"[{req.Key}] ";

        // Idempotent: the same evidence is never analysed twice (a retry after another requirement failed, or after an outage).
        var result = await ocr.FindForRequirementEvidenceAsync(ctx.Session.Id, req.Key, frontSide.EvidenceId, backSide?.EvidenceId, ct);
        var reused = result is not null;
        DocumentAnalyzeResponse? response = null;

        if (result is null)
        {
            var front = await ctx.ReadEvidenceAsync(frontSide.EvidenceId, ct);
            var back = backSide is null ? null : await ctx.ReadEvidenceAsync(backSide.EvidenceId, ct);
            var requestId = $"{ctx.Session.Reference}-R{index}-{ctx.Attempt}";

            var detection = await processing.DetectDocumentAsync(new(requestId, StationExecutionContext.Payload(front), ctx.Scenario), ct);
            ctx.AddResult(CheckType.DOCUMENT_DETECTION, detection.DocumentDetected ? CheckStatus.PASSED : CheckStatus.FAILED, null, null, detection,
                tag + (detection.DocumentDetected ? "Document detected" : "No document detected"));
            if (!detection.DocumentDetected)
            {
                var issues = detection.Quality?.Issues is { Count: > 0 } q ? $" ({string.Join(", ", q)})" : "";
                return Done(ctx, req, RequirementOutcomeKind.RECAPTURE, ["NO_DOCUMENT_DETECTED"],
                    $"No {req.Name} was detected in the image{issues}. Please retake it.", null, false);
            }

            ctx.Runtime.RecordActivity(KycEventType.OCR_STARTED, "OCR started", new { requirementKey = req.Key, sides = backSide is null ? 1 : 2 });
            var images = new List<AnalyzeImage> { new("FRONT", StationExecutionContext.Payload(front)) };
            if (back is not null) images.Add(new("BACK", StationExecutionContext.Payload(back)));
            // The expected type comes from the snapshot only; ANY_SUPPORTED sends no hint.
            var hint = req.DocumentType == RequiredDocumentType.ANY_SUPPORTED ? null : req.DocumentType.ToString();
            try
            {
                response = await processing.AnalyzeDocumentAsync(new(requestId, hint, images, ctx.Scenario, IncludeText: true), ct);
            }
            catch (ProcessingRejectedException rejected)
            {
                ctx.AddResult(CheckType.OCR, CheckStatus.FAILED, 0, null,
                    new OcrSummaryResponse { Status = "FAILED", RecommendedAction = "RETRY", RetryReasons = [rejected.Reason] }, tag + $"Image rejected: {rejected.Reason}");
                return Done(ctx, req, RequirementOutcomeKind.RECAPTURE, [rejected.Reason], rejected.Reason switch
                {
                    "IMAGE_TOO_DARK" => $"The photo of the {req.Name} is too dark to read. Please retake it in better light.",
                    "IMAGE_TOO_SMALL" or "IMAGE_DIMENSIONS_TOO_LARGE" => $"The photo size of the {req.Name} is not supported. Please retake it.",
                    _ => $"The photo of the {req.Name} could not be read. Please retake it.",
                }, null, false);
            }
            result = await ocr.RecordAsync(ctx.Session.Id, ctx.Attempt, frontSide.EvidenceId, backSide?.EvidenceId, response, ct, req.Key);
        }

        AddOcrResults(ctx, tag, result);

        List<string> recapture = [], review = [];
        var outcome = Judge(ctx, req, result, recapture, review);

        // Simulated (mock) checks, unchanged from Phase 1, run only for a fresh analysis that otherwise passed.
        if (!reused && outcome == RequirementOutcomeKind.PASSED && response is not null)
        {
            var docType = result.DocumentType!;
            if (backSide is not null)
            {
                var back = await ctx.ReadEvidenceAsync(backSide.EvidenceId, ct);
                var qr = await processing.ReadQrBarcodeAsync(
                    new($"{ctx.Session.Reference}-R{index}-{ctx.Attempt}", StationExecutionContext.Payload(back), ctx.Scenario, docType, "BACK"), ct);
                ctx.AddResult(CheckType.QR_BARCODE, qr.CodeDetected ? CheckStatus.PASSED : CheckStatus.SKIPPED, null, null, qr,
                    tag + (qr.CodeDetected ? $"{qr.Symbology} decoded" : "No QR / barcode present"));
            }
            if (ctx.Config.FraudCheckEnabled)
            {
                var front = await ctx.ReadEvidenceAsync(frontSide.EvidenceId, ct);
                var fraud = await processing.DetectFraudAsync(
                    new($"{ctx.Session.Reference}-R{index}-{ctx.Attempt}", StationExecutionContext.Payload(front), ctx.Scenario, docType, "FRONT"), ct);
                var status = fraud.RiskLevel switch { "HIGH" => CheckStatus.FAILED, "MEDIUM" => CheckStatus.WARNING, _ => CheckStatus.PASSED };
                ctx.AddResult(CheckType.FRAUD_DETECTION, status, fraud.RiskScore, null, fraud, tag + $"Risk {fraud.RiskLevel}");
                if (fraud.RiskLevel == "HIGH") { review.Add("FRAUD_SIGNALS_HIGH_SIMULATED"); outcome = RequirementOutcomeKind.REVIEW; }
            }
        }

        if (outcome == RequirementOutcomeKind.PASSED && req.ValidationPolicy == "ALWAYS_MANUAL_REVIEW")
        {
            review.Add("POLICY_ALWAYS_MANUAL_REVIEW");
            outcome = RequirementOutcomeKind.REVIEW;
        }

        var codes = outcome switch { RequirementOutcomeKind.RECAPTURE => recapture, RequirementOutcomeKind.REVIEW => review, RequirementOutcomeKind.FAILED => recapture, _ => [] };
        var message = outcome switch
        {
            RequirementOutcomeKind.FAILED => DocumentOcrService.ExpiredLicenceMessage,
            RequirementOutcomeKind.RECAPTURE => RecaptureMessage(req, codes, response),
            _ => "",
        };
        if (reused && result.RequirementOutcome is { } stored && Enum.TryParse<RequirementOutcomeKind>(stored, out var storedKind) && storedKind != RequirementOutcomeKind.PASSED)
        {
            // A reused analysis keeps the outcome it was given; it is not re-judged against possibly changed state.
            outcome = storedKind;
            codes = result.OutcomeReasonsJson is null ? [] : JsonSerializer.Deserialize<List<string>>(result.OutcomeReasonsJson) ?? [];
            message = outcome == RequirementOutcomeKind.FAILED ? DocumentOcrService.ExpiredLicenceMessage : outcome == RequirementOutcomeKind.RECAPTURE ? RecaptureMessage(req, codes, null) : "";
        }
        return Done(ctx, req, outcome, codes, message, result, reused);
    }

    /// <summary>The requirement-level decision. Stages: confirmed failure, recapture, then manual review; otherwise it may proceed.</summary>
    private static RequirementOutcomeKind Judge(StationExecutionContext ctx, RequirementSnapshot req, DocumentOcrResult r, List<string> recapture, List<string> review)
    {
        // Rule R1: a confirmed expired licence is a failure whatever else the result says; an OCR failure is never reported as expiry.
        if (r.RecommendedAction == "REJECT" || r.ExpiryStatus == ExpiryStatuses.Expired)
        {
            recapture.Add("DOCUMENT_EXPIRED");
            return RequirementOutcomeKind.FAILED;
        }

        var expected = req.DocumentType == RequiredDocumentType.ANY_SUPPORTED ? null : req.DocumentType.ToString();
        if (r.DocumentType is null) recapture.Add("UNSUPPORTED_DOCUMENT");
        else if (expected is not null && r.DocumentType != expected) recapture.Add("DOCUMENT_TYPE_MISMATCH"); // never reclassified as the detected type
        else if (r.ClassificationConfidence < ctx.Config.MinConfidence) recapture.Add("CLASSIFICATION_UNCERTAIN");

        if (r.RecommendedAction == "RETRY") recapture.AddRange(Parse(r.RetryReasonsJson).DefaultIfEmpty("FIELDS_NOT_READ"));

        // Fields the workflow itself marks as required must be present and readable; an absent one never passes silently.
        // For documents the registry routes to a human, an unread one goes to review instead of a recapture.
        foreach (var name in req.RequiredFields)
        {
            var field = r.Fields.FirstOrDefault(f => f.FieldName == name);
            if (field is null) review.Add($"CONFIGURED_FIELD_UNKNOWN:{name}"); // configuration error: a reviewer decides instead of a recapture loop
            else if (field.DisplayValue is null || field.ValidationStatus is "MISSING" or "INVALID_FORMAT" or "CHECKSUM_FAILED")
                (OcrRegistry.GoesToHumanReview(r.DocumentType) ? review : recapture).Add($"FIELD_NOT_READ:{name}");
        }

        // Confidence as supplied by the engine; no new threshold is invented (the workflow's own minimum is used when set).
        if (req.MinOcrConfidence is { } min)
        {
            var scored = r.Fields.Where(f => f.Required && f.ValidationStatus != "NOT_APPLICABLE").ToList();
            if (scored.Count > 0 && scored.Min(f => Math.Min(f.OcrConfidence, f.ExtractionConfidence)) < min)
                review.Add("FIELD_CONFIDENCE_BELOW_REQUIREMENT_MINIMUM");
        }

        if (recapture.Count > 0) return RequirementOutcomeKind.RECAPTURE;

        if (r.RecommendedAction == "MANUAL_REVIEW") review.AddRange(Parse(r.ReviewReasonsJson).DefaultIfEmpty("UNCERTAIN_FIELDS"));
        // An unresolved licence expiry never passes automatically, whatever the recommendation.
        if (r.ExpiryStatus == ExpiryStatuses.Unresolved || (r.ExpiryStatus is null && r.DocumentType == DocumentOcrService.DrivingLicence))
            review.Add($"EXPIRY_UNRESOLVED:{r.ExpiryCode ?? "EXPIRY_NOT_EVALUATED"}");
        return review.Count > 0 ? RequirementOutcomeKind.REVIEW : RequirementOutcomeKind.PASSED;
    }

    private static string RecaptureMessage(RequirementSnapshot req, IReadOnlyList<string> codes, DocumentAnalyzeResponse? response)
    {
        if (codes.Contains("DOCUMENT_TYPE_MISMATCH"))
            return $"The document shown does not match the requested {req.Name}. Please show the {req.Name}.";
        if (codes.Contains("UNSUPPORTED_DOCUMENT"))
            return $"The {req.Name} could not be recognised as a supported identity document. Please retake it.";
        if (codes.Contains("CLASSIFICATION_UNCERTAIN"))
            return $"The type of the {req.Name} could not be determined confidently. Please retake it.";
        return response is not null
            ? $"{req.Name}: {DocumentOcrService.RetryMessage(response)}"
            : $"Some details of the {req.Name} could not be read reliably. Please retake the photo.";
    }

    private static RequirementOutcome Done(StationExecutionContext ctx, RequirementSnapshot req, RequirementOutcomeKind kind, IReadOnlyList<string> codes,
        string message, DocumentOcrResult? result, bool reused)
    {
        if (result is not null)
        {
            // Persist the outcome on the analysis itself so refresh/resume and reuse never have to re-derive it.
            result.RequirementOutcome = kind.ToString();
            result.OutcomeReasonsJson = codes.Count == 0 ? null : Cut(JsonSerializer.Serialize(codes), 1024);
        }
        ctx.Runtime.RecordActivity(KycEventType.REQUIREMENT_PROCESSED, $"{req.Key} processed: {kind}", new
        {
            requirementKey = req.Key, documentType = result?.DocumentType, expectedType = req.DocumentType.ToString(), outcome = kind.ToString(), codes,
            ocrResultId = result?.Id, reused,
        });
        return new RequirementOutcome(req.Key, req.Name, kind, codes, message);
    }

    private static void AddOcrResults(StationExecutionContext ctx, string tag, DocumentOcrResult result)
    {
        var summary = new OcrSummaryResponse
        {
            Status = result.RecommendedAction switch { "PROCEED" => "SUCCESS", "MANUAL_REVIEW" => "LOW_CONFIDENCE", _ => "FAILED" },
            IsMock = result.IsMock, Provider = result.Engine, ProcessingTimeMs = result.TotalMs, OcrResultId = result.Id,
            SchemaVersion = result.SchemaVersion, CatalogueVersion = result.CatalogueVersion, MaskingPolicyVersion = result.MaskingPolicyVersion,
            DocumentType = result.DocumentType, ClassificationConfidence = (double)result.ClassificationConfidence,
            RecommendedAction = result.RecommendedAction, FieldCount = result.Fields.Count(f => f.DisplayValue is not null),
            ReviewReasons = Parse(result.ReviewReasonsJson), RetryReasons = Parse(result.RetryReasonsJson), RejectReasons = Parse(result.RejectReasonsJson),
            ExpiryStatus = result.ExpiryStatus, ExpiryCode = result.ExpiryCode, Warnings = Parse(result.WarningsJson),
            Timings = new() { ["totalMs"] = result.TotalMs, ["ocrMs"] = result.OcrMs }, Engine = $"{result.Engine} {result.EngineVersion}",
        };
        var classified = result.DocumentType is not null && result.ClassificationConfidence >= ctx.Config.MinConfidence;
        ctx.AddResult(CheckType.DOCUMENT_CLASSIFICATION, classified ? CheckStatus.PASSED : CheckStatus.FAILED, (double)result.ClassificationConfidence,
            ctx.Config.MinConfidence, summary, tag + (result.DocumentType is null ? "Not a supported document" : $"Classified as {result.DocumentType} from the document text"));
        var required = result.Fields.Where(f => f.Required && f.ValidationStatus != "NOT_APPLICABLE").ToList();
        var minConfidence = required.Count == 0 ? 0 : required.Min(f => Math.Min(f.OcrConfidence, f.ExtractionConfidence));
        ctx.AddResult(CheckType.OCR, result.RecommendedAction switch { "PROCEED" => CheckStatus.PASSED, "MANUAL_REVIEW" => CheckStatus.WARNING, _ => CheckStatus.FAILED },
            (double)minConfidence, null, summary, tag + $"{summary.FieldCount} field(s) read; {result.RecommendedAction.Replace('_', ' ').ToLowerInvariant()}");
        if (result.DocumentType == "PASSPORT" && result.Fields.FirstOrDefault(f => f.FieldName == "mrzStatus") is { } mrz)
        {
            var ok = mrz.DisplayValue == "CHECK_DIGITS_VALID";
            ctx.AddResult(CheckType.MRZ, ok ? CheckStatus.PASSED : CheckStatus.WARNING, null, null, summary,
                tag + (ok ? "MRZ read by OCR, check digits valid" : $"MRZ {mrz.DisplayValue?.Replace('_', ' ').ToLowerInvariant()}"));
        }
        // Event data holds counts, codes and ids only - never extracted values.
        ctx.Runtime.RecordActivity(KycEventType.OCR_COMPLETED, "OCR completed", new
        {
            requirementKey = result.RequirementKey, documentType = result.DocumentType, fieldCount = summary.FieldCount,
            recommendedAction = result.RecommendedAction, isMock = result.IsMock, ocrResultId = result.Id,
        });
        if (result.ExpiryStatus is not null)
            ctx.Runtime.RecordActivity(KycEventType.DOCUMENT_EXPIRY_CHECKED, result.ExpiryStatus switch
            {
                ExpiryStatuses.Expired => "Driving licence expired",
                ExpiryStatuses.Valid => "Driving licence validity confirmed",
                _ => "Driving licence expiry could not be established",
            }, new { requirementKey = result.RequirementKey, documentType = result.DocumentType, expiryStatus = result.ExpiryStatus, expiryCode = result.ExpiryCode, ocrResultId = result.Id });
    }

    private static StepOutcome Fail(StationExecutionContext ctx, string reason)
    {
        ctx.Runtime.RecordActivity(KycEventType.DOCUMENT_VALIDATED, "Document validation failed", new { passed = false, reason });
        return new StepOutcome.Failed(reason);
    }

    private static List<string> Parse(string? json) => json is null ? [] : JsonSerializer.Deserialize<List<string>>(json) ?? [];
    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];
}
