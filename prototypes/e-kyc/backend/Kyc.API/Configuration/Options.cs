namespace Kyc.API.Configuration;

public sealed class StorageOptions
{
    public const string Section = "Storage";
    /// <summary>Root folder for captured evidence. Relative paths resolve against the content root.</summary>
    public string RootPath { get; set; } = "../../storage";
    public long MaxUploadBytes { get; set; } = 5 * 1024 * 1024;
    /// <summary>Base64 AES-256 key (32 bytes) for evidence encryption at rest. If empty in Development a random key
    /// is generated once into <see cref="EncryptionKeyFile"/>; outside Development it must be configured.</summary>
    public string? EncryptionKey { get; set; }
    public string EncryptionKeyFile { get; set; } = "../../.local/evidence-encryption.key";
}

/// <summary>How long captured images are kept (metadata rows are kept for audit).</summary>
public sealed class RetentionOptions
{
    public const string Section = "Retention";
    /// <summary>Master switch for AUTOMATIC deletion. Off unless configured on, so a missing setting deletes nothing. Forced off
    /// while evidence preservation applies (see EvidencePreservation).</summary>
    public bool Enabled { get; set; }
    /// <summary>Images of finished sessions are purged this many days after the session finished. Sessions awaiting
    /// manual review (or with an open information request) are on hold and never purged automatically.</summary>
    public int EvidenceRetentionDays { get; set; } = 30;
    /// <summary>Replaced images (retakes) are kept by the finished-session sweep unless this is set. No period is approved, so it
    /// is not set. Replaced images are still removed with the case after a final decision and when an expired session is purged.</summary>
    public int? SupersededEvidenceRetentionDays { get; set; }
    /// <summary>All images of an expired session (replaced ones included) are deleted this many days after it expired,
    /// unless a retention hold applies. The two periods above do not apply to expired sessions.</summary>
    public int ExpiredSessionRetentionDays { get; set; } = 30;
    /// <summary>Decision D2: originals of a pending case are deleted this many days after the last applicant or reviewer
    /// activity, unless extended. A larger value is treated as 30.</summary>
    public int PendingOriginalRetentionDays { get; set; } = 30;
    /// <summary>A pending case this close to that date is flagged as approaching expiry.</summary>
    public int PendingOriginalWarningDays { get; set; } = 7;
    public int SweepIntervalMinutes { get; set; } = 60;
    /// <summary>Delete images, unmasked OCR text and stored identifiers once a case has a final decision.</summary>
    public bool PurgeRawOnFinalDecision { get; set; }
    /// <summary>Runs the worker that retries incomplete purges (also at startup).</summary>
    public bool PurgeWorkerEnabled { get; set; }
    public int PurgeSweepSeconds { get; set; } = 30;
    /// <summary>NOT DECIDED - awaiting owner approval. Null keeps the encrypted masked OCR text with the structured results
    /// indefinitely; a number deletes it that many days after the session finished.</summary>
    public int? MaskedTextRetentionDays { get; set; }
}

/// <summary>Reviewer actions. The approved MVP decisions are APPROVE and REJECT.</summary>
public sealed class ReviewOptions
{
    public const string Section = "Review";
    /// <summary>Re-enables the earlier "request information / recapture" reviewer action. Off by owner decision.</summary>
    public bool AllowRequestInfo { get; set; }
    /// <summary>Hours a case may wait before the queue shows an age warning. NOT DECIDED: null means no warning is shown.</summary>
    public double? AgeWarningHours { get; set; }
    /// <summary>Hours after which a waiting case is shown as escalated. NOT DECIDED: null means nothing is escalated.</summary>
    public double? EscalationHours { get; set; }
}

/// <summary>Automatic expiry of abandoned sessions.</summary>
public sealed class SessionExpiryOptions
{
    public const string Section = "SessionExpiry";
    public bool Enabled { get; set; } = true;
    /// <summary>A session with no state change for this long is expired.</summary>
    public int IdleTimeoutMinutes { get; set; } = 30;
    /// <summary>Idle limit for a session reopened by a reviewer's information request (the applicant may return later).</summary>
    public int InfoRequestIdleTimeoutHours { get; set; } = 72;
    /// <summary>Absolute limit from creation, regardless of activity (not applied to reopened sessions).</summary>
    public int MaxLifetimeHours { get; set; } = 24;
    public int SweepIntervalSeconds { get; set; } = 60;
}

public sealed class ProcessingOptions
{
    public const string Section = "Processing";
    public string BaseUrl { get; set; } = "http://127.0.0.1:8000/";
    /// <summary>Secret shared with the processing service (its EKYC_SERVICE_KEY). Supply it from the environment or a secret
    /// store, never from a committed file. Empty: EKYC_SERVICE_KEY is used; with neither, no key is sent.</summary>
    public string? ServiceKey { get; set; }
    /// <summary>Covers the OCR budget of the processing service (EKYC_OCR_TIMEOUT_SECONDS 30 + queueing).</summary>
    public int TimeoutSeconds { get; set; } = 60;
    /// <summary>Mock scenario forwarded to the Python service: AUTO, SUCCESS, LOW_CONFIDENCE, FAILURE, SPOOF.</summary>
    public string MockScenario { get; set; } = "AUTO";
    /// <summary>IANA time zone whose calendar date is "today" when a document expiry date is checked (rule R1).
    /// Must match EKYC_DOCUMENT_TIMEZONE of the processing service.</summary>
    public string DocumentTimeZone { get; set; } = "Asia/Kolkata";
}

public sealed class JwtOptions
{
    public const string Section = "Jwt";
    public string Issuer { get; set; } = "ekyc-local";
    public string Audience { get; set; } = "ekyc-local";
    /// <summary>Base64 signing key (>= 32 bytes). If empty in Development a random key is generated and kept in KeyFile.</summary>
    public string? SigningKey { get; set; }
    public string KeyFile { get; set; } = "../../.local/jwt-signing.key";
    public int ExpiryMinutes { get; set; } = 120;
}

public sealed class SeedOptions
{
    public const string Section = "Seed";
    public bool Enabled { get; set; } = true;
    public string AdminUserName { get; set; } = "admin";
    public string OperatorUserName { get; set; } = "operator";
    /// <summary>Leave empty to have a random password generated and written to CredentialsFile (Development only).</summary>
    public string? AdminPassword { get; set; }
    public string? OperatorPassword { get; set; }
    public string CredentialsFile { get; set; } = "../../.local/dev-credentials.txt";
    /// <summary>Which seeded workflow is the default when a database is first seeded: STANDARD_KYC or ONE_IDENTITY_DOCUMENT.
    /// It never changes a database that already has a default; for that, publish the default through the workflow administration (audited).</summary>
    public string DefaultWorkflow { get; set; } = "STANDARD_KYC";
}

public sealed class DatabaseOptions
{
    public const string Section = "Database";
    public bool ApplyMigrationsOnStartup { get; set; } = true;
}

public static class PathResolver
{
    public static string Resolve(string contentRoot, string path) =>
        Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(contentRoot, path));
}
