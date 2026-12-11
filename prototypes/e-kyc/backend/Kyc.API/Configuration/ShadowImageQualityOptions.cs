using Microsoft.Extensions.Options;

namespace Kyc.API.Configuration;

/// <summary>
/// Phase 2.6 shadow-mode image-quality assessment. Disabled by default; when disabled nothing is submitted, collected or
/// compared and the applicant journey is byte-for-byte what it was. The synchronous assessment stays authoritative.
/// </summary>
public sealed class ShadowImageQualityOptions
{
    public const string Section = "ShadowImageQuality";
    public bool Enabled { get; set; }
    /// <summary>Shadow tasks running at once. Enforced when tasks are claimed, so a backlog can never add Python load beyond this.</summary>
    public int MaxConcurrentTasks { get; set; } = 1;
    public int MaxAttempts { get; set; } = 3;
    public int TaskTimeoutSeconds { get; set; } = 30;
    /// <summary>At most this many shadow submissions per second; extra captures are skipped (and counted), never queued.</summary>
    public int SubmissionRateLimit { get; set; } = 1;
    /// <summary>Upper bound on queued + running shadow tasks; further submissions are skipped (and counted).</summary>
    public int MaxQueuedTasks { get; set; } = 50;
    /// <summary>Absolute tolerance for brightness and contrast. 0 because the assessment is deterministic for identical bytes.</summary>
    public double NumericTolerance { get; set; }
    /// <summary>A comparison whose task was never created is closed as TASK_FAILED after this long.</summary>
    public int UnsubmittedGraceSeconds { get; set; } = 300;
}

public sealed class ShadowImageQualityOptionsValidator : IValidateOptions<ShadowImageQualityOptions>
{
    public ValidateOptionsResult Validate(string? name, ShadowImageQualityOptions o)
    {
        var errors = new List<string>();
        void Need(bool ok, string m) { if (!ok) errors.Add("ShadowImageQuality: " + m); }
        Need(o.MaxConcurrentTasks is >= 1 and <= 4, "MaxConcurrentTasks must be 1-4.");
        Need(o.MaxAttempts is >= 1 and <= 10, "MaxAttempts must be 1-10.");
        Need(o.TaskTimeoutSeconds is >= 1 and <= 600, "TaskTimeoutSeconds must be 1-600.");
        Need(o.SubmissionRateLimit is >= 1 and <= 100, "SubmissionRateLimit must be 1-100 per second.");
        Need(o.MaxQueuedTasks is >= 1 and <= 10_000, "MaxQueuedTasks must be 1-10000.");
        Need(o.NumericTolerance is >= 0 and <= 5, "NumericTolerance must be 0-5.");
        Need(o.UnsubmittedGraceSeconds >= 30, "UnsubmittedGraceSeconds must be at least 30.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
