using Kyc.API.Data;
using Kyc.API.Interfaces;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Kyc.API.HealthChecks;

public sealed class DatabaseHealthCheck(KycDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        await db.Database.CanConnectAsync(ct)
            ? HealthCheckResult.Healthy("SQL Server reachable")
            : HealthCheckResult.Unhealthy("SQL Server not reachable");
}

public sealed class ProcessingServiceHealthCheck(IProcessingClient client) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var health = await client.GetHealthAsync(ct);
        // Degraded (not unhealthy): the API itself works; processing calls return 503 and can be retried.
        return health is null
            ? HealthCheckResult.Degraded("Processing service not reachable")
            : HealthCheckResult.Healthy($"{health.Service} {health.Version} ({health.Mode})");
    }
}

/// <summary>States whether anything is deleted automatically, so that "disabled" is never a silent condition.</summary>
public sealed class EvidenceRetentionHealthCheck(
    Kyc.API.Services.EvidencePreservation preservation,
    Microsoft.Extensions.Options.IOptions<Kyc.API.Configuration.RetentionOptions> retention) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        Task.FromResult(HealthCheckResult.Healthy(
            preservation.Active ? "Evidence preservation is active: nothing is deleted"
            : retention.Value.Enabled ? "Automatic retention is enabled" : "Retention is disabled: nothing is deleted automatically"));
}
