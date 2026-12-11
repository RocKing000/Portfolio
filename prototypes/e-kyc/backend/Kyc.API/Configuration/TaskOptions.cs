using Microsoft.Extensions.Options;

namespace Kyc.API.Configuration;

/// <summary>Durable background task orchestration. Conservative defaults for a single local Windows machine.</summary>
public sealed class TaskOptions
{
    public const string Section = "Tasks";

    /// <summary>Starts the in-process coordinator and workers. Off: tasks may still be submitted and are kept in SQL.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Lightweight task slots of this process. OCR concurrency is configured separately (EKYC_OCR_MAX_CONCURRENCY).</summary>
    public int WorkerConcurrency { get; set; } = 2;
    public int MaxClaimPerCycle { get; set; } = 4;
    public int PollingIntervalMilliseconds { get; set; } = 1000;
    public int HeartbeatIntervalSeconds { get; set; } = 10;
    public int LeaseSeconds { get; set; } = 60;
    public int TaskTimeoutSeconds { get; set; } = 120;
    public int MaxAttempts { get; set; } = 3;
    public int RetryBaseDelaySeconds { get; set; } = 5;
    public int RetryMaxDelaySeconds { get; set; } = 300;
    public int RecoveryIntervalSeconds { get; set; } = 10;
    public int OutboxBatchSize { get; set; } = 50;
    public int ShutdownGraceSeconds { get; set; } = 10;
    /// <summary>A worker whose last heartbeat is older than this is reported as unavailable.</summary>
    public int WorkerStaleAfterSeconds { get; set; } = 30;
    /// <summary>Registers the technical diagnostic task type (tests / development only).</summary>
    public bool EnableDiagnosticTasks { get; set; }

    public TimeSpan RetryDelay(int attemptsMade)
    {
        var seconds = RetryBaseDelaySeconds * Math.Pow(2, Math.Max(0, attemptsMade - 1));
        return TimeSpan.FromSeconds(Math.Min(seconds, RetryMaxDelaySeconds));
    }
}

public sealed class TaskOptionsValidator : IValidateOptions<TaskOptions>
{
    public ValidateOptionsResult Validate(string? name, TaskOptions o)
    {
        var errors = new List<string>();
        void Need(bool ok, string message) { if (!ok) errors.Add("Tasks: " + message); }
        Need(o.WorkerConcurrency is >= 1 and <= 32, "WorkerConcurrency must be 1-32.");
        Need(o.MaxClaimPerCycle is >= 1 and <= 100, "MaxClaimPerCycle must be 1-100.");
        Need(o.PollingIntervalMilliseconds is >= 100 and <= 60_000, "PollingIntervalMilliseconds must be 100-60000.");
        Need(o.HeartbeatIntervalSeconds >= 1, "HeartbeatIntervalSeconds must be at least 1.");
        Need(o.LeaseSeconds >= o.HeartbeatIntervalSeconds * 2, "LeaseSeconds must be at least twice HeartbeatIntervalSeconds, otherwise a healthy worker loses its lease.");
        Need(o.TaskTimeoutSeconds >= 1, "TaskTimeoutSeconds must be at least 1.");
        Need(o.MaxAttempts is >= 1 and <= 20, "MaxAttempts must be 1-20.");
        Need(o.RetryBaseDelaySeconds >= 0, "RetryBaseDelaySeconds cannot be negative.");
        Need(o.RetryMaxDelaySeconds >= o.RetryBaseDelaySeconds, "RetryMaxDelaySeconds must not be below RetryBaseDelaySeconds.");
        Need(o.RecoveryIntervalSeconds >= 1, "RecoveryIntervalSeconds must be at least 1.");
        Need(o.OutboxBatchSize is >= 1 and <= 500, "OutboxBatchSize must be 1-500.");
        Need(o.ShutdownGraceSeconds >= 0, "ShutdownGraceSeconds cannot be negative.");
        Need(o.WorkerStaleAfterSeconds >= o.HeartbeatIntervalSeconds, "WorkerStaleAfterSeconds must not be below HeartbeatIntervalSeconds.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
