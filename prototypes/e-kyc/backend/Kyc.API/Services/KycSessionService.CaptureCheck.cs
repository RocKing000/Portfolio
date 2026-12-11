using Kyc.API.DTOs;
using Kyc.API.DTOs.Processing;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Workflow;
using Kyc.API.Validators;

namespace Kyc.API.Services;

/// <summary>
/// The server's half of automatic capture: whether one camera frame is worth uploading. A check only: the frame is not stored,
/// nothing is recorded about it, no station moves and no attempt is used. The upload that follows is validated and verified
/// exactly as before; a "ready" answer is never a verification result.
/// </summary>
public sealed partial class KycSessionService
{
    public async Task<CaptureCheckDto> CheckCaptureAsync(Guid id, bool selfie, string? requirementKey, string? sideKey, IFormFile? file, CancellationToken ct)
    {
        var (_, runtime) = await LoadAsync(id, ct);
        if (runtime.IsTerminal)
            throw new WorkflowViolationException("SESSION_CLOSED", $"The session is {runtime.Status} and can no longer change.");

        // What is expected comes from the session snapshot, never from the client.
        string? documentType = null;
        var primary = true;
        if (selfie)
        {
            runtime.EnsureCaptureAllowed(EvidenceType.SELFIE);
            if (livenessOptions.Value.Enabled)
                throw new WorkflowViolationException("LIVENESS_REQUIRED", "The selfie must be captured through the liveness check.");
        }
        else if (runtime.UsesRequirements)
        {
            if (!runtime.DocumentCaptureOpen)
                throw new WorkflowViolationException("CAPTURE_NOT_EXPECTED", "Document capture is not open.");
            var requirement = runtime.Snapshot.Requirements!.FirstOrDefault(r => r.Key == requirementKey);
            var side = requirement?.Sides.FirstOrDefault(s => s.SideKey == sideKey)
                ?? throw new RequestValidationException("sideKey", "Unknown document or side.");
            primary = side.Sequence <= 1;
            if (requirement!.DocumentType != RequiredDocumentType.ANY_SUPPORTED) documentType = requirement.DocumentType.ToString();
        }
        else
        {
            primary = sideKey != "BACK";
            runtime.EnsureCaptureAllowed(primary ? EvidenceType.DOCUMENT_FRONT : EvidenceType.DOCUMENT_BACK);
        }

        var image = await CaptureFileValidator.ValidateAsync(file, storageOptions.Value.MaxUploadBytes, ct);
        try
        {
            var result = await processing.CheckCaptureAsync(new CaptureCheckRequest(null,
                new ImagePayload(Convert.ToBase64String(image.Content), image.ContentType),
                selfie ? "SELFIE" : "DOCUMENT", documentType, primary), ct);
            return new CaptureCheckDto(result.Ready && result.Issues.Count == 0, result.Issues, result.DetectedType);
        }
        catch (ProcessingRejectedException e)
        {
            return new CaptureCheckDto(false, [e.Reason], null);
        }
    }
}
