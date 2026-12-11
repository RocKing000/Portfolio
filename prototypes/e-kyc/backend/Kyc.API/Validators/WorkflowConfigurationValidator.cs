using Kyc.API.Models;

namespace Kyc.API.Validators;

public sealed record ValidationIssue(string Field, string Message);

/// <summary>
/// Validates a single station's parameters and the cross-station consistency of a full
/// workflow version (e.g. biometric verification needs a selfie and a document image).
/// </summary>
public static class WorkflowConfigurationValidator
{
    public const int MaxTitleLength = 80;
    public const int MaxInstructionsLength = 500;

    public static List<ValidationIssue> ValidateStation(StationSnapshot s)
    {
        var issues = new List<ValidationIssue>();
        var p = s.Key.ToString();

        if (string.IsNullOrWhiteSpace(s.Title) || s.Title.Trim().Length < 3 || s.Title.Length > MaxTitleLength)
            issues.Add(new($"{p}.title", $"Title must be 3-{MaxTitleLength} characters."));
        if (string.IsNullOrWhiteSpace(s.Instructions) || s.Instructions.Length > MaxInstructionsLength)
            issues.Add(new($"{p}.instructions", $"Instructions are required (max {MaxInstructionsLength} characters)."));
        if (s.MaxRetries is < 0 or > 5)
            issues.Add(new($"{p}.maxRetries", "Maximum retries must be between 0 and 5."));
        if (s.TimeoutSeconds is < 30 or > 3600)
            issues.Add(new($"{p}.timeoutSeconds", "Timeout must be between 30 and 3600 seconds."));
        if (s.MinConfidence is < 0.5m or > 0.99m)
            issues.Add(new($"{p}.minConfidence", "Minimum confidence must be between 0.50 and 0.99."));
        if (s.LivenessThreshold is < 0.5m or > 0.99m)
            issues.Add(new($"{p}.livenessThreshold", "Liveness threshold must be between 0.50 and 0.99."));

        var expectedCapture = s.Key switch
        {
            StationKey.DOCUMENT_CAPTURE => CaptureType.DOCUMENT,
            StationKey.SELFIE_CAPTURE => CaptureType.SELFIE,
            _ => CaptureType.NONE,
        };
        if (s.CaptureType != expectedCapture)
            issues.Add(new($"{p}.captureType", $"Capture type for {s.Key} must be {expectedCapture}."));

        if (!s.IsEnabled && s.Key is StationKey.SESSION_INITIALIZATION or StationKey.VERIFICATION_RESULT)
            issues.Add(new($"{p}.isEnabled", $"{s.Key} is mandatory and cannot be disabled."));

        if (s.Key == StationKey.BIOMETRIC_VERIFICATION && s.IsEnabled && !s.FaceMatchEnabled && !s.LivenessEnabled)
            issues.Add(new($"{p}.faceMatchEnabled", "Biometric verification needs face matching and/or liveness enabled (or disable the station)."));

        return issues;
    }

    public static List<ValidationIssue> ValidateWorkflow(IReadOnlyList<StationSnapshot> stations)
    {
        var issues = new List<ValidationIssue>();
        var keys = stations.Select(s => s.Key).ToList();
        if (stations.Count != 6 || keys.Distinct().Count() != 6)
        {
            issues.Add(new("stations", "A workflow must contain exactly the six fixed stations."));
            return issues;
        }
        foreach (var s in stations)
        {
            if (s.Sequence != (int)s.Key)
                issues.Add(new($"{s.Key}.sequence", "Station order is fixed and cannot be changed."));
            issues.AddRange(ValidateStation(s));
        }

        var byKey = stations.ToDictionary(s => s.Key);
        var docCapture = byKey[StationKey.DOCUMENT_CAPTURE];
        var docVerify = byKey[StationKey.DOCUMENT_VERIFICATION];
        var selfie = byKey[StationKey.SELFIE_CAPTURE];
        var bio = byKey[StationKey.BIOMETRIC_VERIFICATION];

        if (docVerify.IsEnabled && !docCapture.IsEnabled)
            issues.Add(new("DOCUMENT_VERIFICATION.isEnabled", "Document verification requires Document Capture to be enabled."));
        if (bio.IsEnabled && !selfie.IsEnabled)
            issues.Add(new("BIOMETRIC_VERIFICATION.isEnabled", "Biometric verification requires Selfie Capture to be enabled."));
        if (bio.IsEnabled && bio.FaceMatchEnabled && !docCapture.IsEnabled)
            issues.Add(new("BIOMETRIC_VERIFICATION.faceMatchEnabled", "Face matching requires Document Capture (the document portrait)."));
        if (!docCapture.IsEnabled && !selfie.IsEnabled)
            issues.Add(new("stations", "At least one capture station (document or selfie) must be enabled."));

        return issues;
    }
}
