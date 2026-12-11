using Kyc.API.DTOs.Processing;
using Kyc.API.Entities;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Validators;
using Kyc.API.Services.Workflow;

namespace Kyc.API.Services;

/// <summary>
/// The manual shutter offered after automatic capture has not succeeded. The server runs the same capture check itself; it does
/// not trust the client to have done so. A frame the check cannot read is accepted only so that a person can look at it.
/// </summary>
public sealed partial class KycSessionService
{
    public const string ManualFallbackMethod = "MANUAL_FALLBACK";

    /// <summary>"I cannot read this picture", as opposed to a wrong document, wrong page or a poor-quality frame.</summary>
    private static readonly HashSet<string> UnreadableIssues = ["NO_DOCUMENT_TEXT", "DOCUMENT_NOT_RECOGNISED"];

    public const string AssistedMethod = "ASSISTED_REVIEW";
    public const string AssistedCaptureCode = "ASSISTED_CAPTURE";
    public const string UnreadableCaptureCode = "UNREADABLE_CAPTURE";

    private enum CaptureMethodKind { AUTOMATIC, MANUAL, ASSISTED }

    private sealed record FrameCheck(IReadOnlyList<string> Issues, string? DetectedType);

    private static CaptureMethodKind ParseCaptureMethod(string? method) => method switch
    {
        null or "" => CaptureMethodKind.AUTOMATIC,
        ManualFallbackMethod => CaptureMethodKind.MANUAL,
        AssistedMethod => CaptureMethodKind.ASSISTED,
        _ => throw new RequestValidationException("captureMethod", "Unknown capture method."),
    };

    /// <summary>Applies the station timeout. Once document capture has run out of time only a request for a person gets through.</summary>
    private async Task ApplyTimeoutAsync(KycSession session, WorkflowRuntime runtime, CaptureMethodKind method, CancellationToken ct)
    {
        var assisted = method == CaptureMethodKind.ASSISTED;
        if (runtime.CheckTimeout())
        {
            await SaveAsync(session, runtime, ct);
            if (!(assisted && !runtime.IsTerminal && runtime.CaptureTimedOut))
                throw new WorkflowViolationException("STATION_TIMED_OUT", runtime.StatusMessage ?? "The station timed out.");
        }
        if (!assisted && !runtime.IsTerminal) runtime.EnsureNotTimedOut();
    }

    /// <summary>
    /// A manual frame must pass the check, or fail only on reading a document. An assisted one is accepted whatever the check
    /// says (the file itself is still validated): it is only ever looked at by a person, and what the check found is recorded.
    /// </summary>
    private async Task<FrameCheck> CheckFrameAsync(CaptureMethodKind method, bool selfie, string? documentType, bool primary,
        ValidatedImage image, CancellationToken ct)
    {
        var assisted = method == CaptureMethodKind.ASSISTED;
        FrameCheck check;
        try
        {
            var result = await processing.CheckCaptureAsync(new CaptureCheckRequest(null,
                new ImagePayload(Convert.ToBase64String(image.Content), image.ContentType),
                selfie ? "SELFIE" : "DOCUMENT", documentType, primary), ct);
            check = new(result.Ready && result.Issues.Count == 0 ? [] : result.Issues.DefaultIfEmpty("NOT_READY").ToList(), result.DetectedType);
        }
        catch (ProcessingRejectedException e)
        {
            check = new([e.Reason], null);
        }
        catch (ProcessingUnavailableException) when (assisted)
        {
            check = new(["CHECK_UNAVAILABLE"], null);
        }
        if (!assisted && check.Issues.Count > 0 && (selfie || !check.Issues.All(UnreadableIssues.Contains)))
            throw new WorkflowViolationException("CAPTURE_NOT_USABLE",
                $"This picture cannot be used ({string.Join(", ", check.Issues)}). Adjust the position and light, then try again.");
        return check;
    }

    private static void RecordFallbackCapture(WorkflowRuntime runtime, CaptureMethodKind method, EvidenceType type, string? requirementKey,
        string? sideKey, IReadOnlyList<string> issues)
    {
        var data = new { target = "DOCUMENT", evidenceType = type.ToString(), requirementKey, sideKey, issues, timedOut = runtime.CaptureTimedOut };
        if (method == CaptureMethodKind.ASSISTED)
        {
            runtime.RecordActivity(KycEventType.ASSISTED_REVIEW_REQUESTED, "The applicant asked for a person to check the document", data);
            runtime.HoldDocumentForPerson();
            return;
        }
        runtime.RecordActivity(KycEventType.CAPTURE_MANUAL_FALLBACK,
            issues.Count == 0 ? "Captured with the manual shutter (automatic capture did not succeed)"
                : "Captured with the manual shutter; the picture could not be read automatically", data);
        if (issues.Count > 0) runtime.HoldDocumentForPerson();
    }
}
