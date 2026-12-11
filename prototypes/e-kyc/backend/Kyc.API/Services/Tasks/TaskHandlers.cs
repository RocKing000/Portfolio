using System.Security.Cryptography;
using Kyc.API.Data;
using Kyc.API.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Services.Tasks;

/// <summary>
/// First real task: re-reads a stored evidence image (decrypting it, which verifies the AES-GCM tag) and compares its
/// SHA-256 and size with the values recorded at capture. Read-only, safe to repeat, no identity decision, no OCR.
/// The image is processed in memory and never written anywhere; only a result code is stored.
/// Result codes: OK, DELETED, UNAVAILABLE, HASH_MISMATCH, SIZE_MISMATCH. Anything other than OK or DELETED asks for human attention.
/// </summary>
public sealed class EvidenceIntegrityHandler(KycDbContext db, IEvidenceStorage storage) : ITaskHandler
{
    public async Task<TaskHandlerResult> ExecuteAsync(TaskExecutionContext context, CancellationToken ct)
    {
        const string prefix = "evidence:";
        if (context.PayloadReference is not { } reference || !reference.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParse(reference.AsSpan(prefix.Length), out var evidenceId))
            return new TaskHandlerResult.Permanent("INVALID_PAYLOAD", "The task payload is not an evidence reference.");

        var evidence = await db.CapturedEvidence.AsNoTracking().FirstOrDefaultAsync(e => e.Id == evidenceId, ct);
        if (evidence is null) return new TaskHandlerResult.Permanent("EVIDENCE_NOT_FOUND", "The evidence record does not exist.");
        if (context.SessionId is { } sid && sid != evidence.KycSessionId)
            return new TaskHandlerResult.Permanent("SESSION_MISMATCH", "The evidence does not belong to the task's session.");
        if (evidence.DeletedAt is not null) return new TaskHandlerResult.Success("integrity:DELETED");

        byte[] content;
        try
        {
            content = await storage.ReadAsync(evidence.StorageKey, ct);
        }
        catch (EvidenceUnavailableException)
        {
            // A missing or tampered file is a finding to report, not a reason to retry.
            return new TaskHandlerResult.Success("integrity:UNAVAILABLE", ReviewRequired: true);
        }
        catch (IOException)
        {
            return new TaskHandlerResult.Retryable("STORAGE_IO_ERROR", "The storage could not be read.");
        }

        if (content.LongLength != evidence.SizeBytes) return new TaskHandlerResult.Success("integrity:SIZE_MISMATCH", ReviewRequired: true);
        var hash = Convert.ToHexString(SHA256.HashData(content));
        return hash.Equals(evidence.Sha256, StringComparison.OrdinalIgnoreCase)
            ? new TaskHandlerResult.Success("integrity:OK")
            : new TaskHandlerResult.Success("integrity:HASH_MISMATCH", ReviewRequired: true);
    }
}

/// <summary>
/// Technical proof-of-concept task for tests and development (Tasks:EnableDiagnosticTasks). Behaviour is chosen by the
/// payload: diag:ok, diag:review, diag:permanent, diag:transient-N (fails the first N attempts, then succeeds),
/// diag:hang (runs until cancelled, to exercise timeouts), diag:throw (unexpected exception).
/// </summary>
public sealed class DiagnosticTaskHandler : ITaskHandler
{
    public async Task<TaskHandlerResult> ExecuteAsync(TaskExecutionContext context, CancellationToken ct)
    {
        var p = context.PayloadReference ?? "diag:ok";
        switch (p)
        {
            case "diag:ok": return new TaskHandlerResult.Success("diag:done");
            case "diag:review": return new TaskHandlerResult.Success("diag:done", ReviewRequired: true);
            case "diag:permanent": return new TaskHandlerResult.Permanent("DIAGNOSTIC_PERMANENT", "Permanent diagnostic failure.");
            case "diag:throw": throw new InvalidOperationException("diagnostic exception with a message that must never be stored");
            case "diag:hang":
                await Task.Delay(Timeout.Infinite, ct); // waits for cancellation (timeout, lease loss or shutdown); not a simulated delay
                return new TaskHandlerResult.Success("diag:done");
        }
        if (p.StartsWith("diag:transient-", StringComparison.Ordinal) && int.TryParse(p.AsSpan("diag:transient-".Length), out var failures))
            return context.AttemptNumber <= failures
                ? new TaskHandlerResult.Retryable("DIAGNOSTIC_TRANSIENT", "Transient diagnostic failure.")
                : new TaskHandlerResult.Success("diag:done");
        return new TaskHandlerResult.Permanent("INVALID_PAYLOAD", "Unknown diagnostic payload.");
    }
}
