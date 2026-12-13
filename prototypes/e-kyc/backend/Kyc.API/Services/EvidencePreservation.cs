using Kyc.API.Configuration;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services;

/// <summary>Something tried to delete or rewrite evidence of a store that is under preservation.</summary>
public sealed class EvidencePreservedException()
    : IOException("Evidence preservation is active: stored evidence may not be deleted or rewritten.");

/// <summary>
/// Owner decision of 2026-12-11: the captures of the development store are preserved, and deleting any of them needs a
/// separate, explicit decision. While this is active nothing is deleted or rewritten: no retention sweep, no purge after a
/// decision, no administrator deletion, no removal of recognised text or identifiers, no automatic schema migration.
/// <para>
/// It is deliberately NOT a configuration setting, so no appsettings value, environment variable or launcher argument can
/// switch it off. It applies when either holds:
/// the database is one of <see cref="ProtectedDatabases"/> (or cannot be told from the connection string), or
/// the evidence folder contains a file named <see cref="HoldFileName"/>.
/// Lifting it is a code change and the removal of that file, both made on an explicit owner decision.
/// </para>
/// </summary>
public sealed class EvidencePreservation
{
    public const string HoldFileName = "PRESERVATION-HOLD";
    public static readonly IReadOnlyList<string> ProtectedDatabases = ["EKyc", "EKyc_OcrDemo"];

    /// <summary>
    /// Owner decision D13: cases created before this instant are historical evidence. Retention and deletion rules added after it
    /// (decisions D1 and D2) never touch them, whatever database they are in. A constant, so that no setting can lift it.
    /// </summary>
    public static readonly DateTimeOffset HistoricalCutoff = new(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);

    public static bool IsHistorical(DateTimeOffset caseCreatedAt) => caseCreatedAt < HistoricalCutoff;

    private readonly string? _databaseReason;
    private readonly string _holdFile;

    public EvidencePreservation(string? connectionString, string storageRoot)
    {
        _holdFile = Path.Combine(storageRoot, HoldFileName);
        _databaseReason = DatabaseReason(connectionString);
    }

    private static string? DatabaseReason(string? connectionString)
    {
        try
        {
            var name = new SqlConnectionStringBuilder(connectionString ?? "").InitialCatalog.Trim();
            if (name.Length == 0) return "the database name cannot be told from the connection string";
            return ProtectedDatabases.Contains(name, StringComparer.OrdinalIgnoreCase) ? $"database {name} is preserved" : null;
        }
        catch (ArgumentException)
        {
            return "the connection string cannot be read";
        }
    }

    /// <summary>Why preservation applies, or null when it does not.</summary>
    public string? Reason => _databaseReason ?? (File.Exists(_holdFile) ? $"the evidence folder holds a {HoldFileName} file" : null);

    public bool Active => Reason is not null;

    public void ThrowIfActive()
    {
        if (Active) throw new EvidencePreservedException();
    }

    /// <summary>
    /// Forces every automatic deletion off while preservation applies, and makes Retention:Enabled=false mean that nothing is
    /// deleted automatically (including the purge after a final decision).
    /// </summary>
    public sealed class RetentionOverride(EvidencePreservation preservation) : IPostConfigureOptions<RetentionOptions>
    {
        public void PostConfigure(string? name, RetentionOptions o)
        {
            if (preservation.Active) o.Enabled = false;
            if (o.Enabled) return;
            o.PurgeRawOnFinalDecision = false;
            o.PurgeWorkerEnabled = false;
            o.MaskedTextRetentionDays = null;
        }
    }
}
