using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Identification;
using Kyc.API.Services.Workflow;
using Kyc.API.Validators;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Services;

/// <summary>What the applicant is told about one identity-document page. It carries a document type only when the server
/// established it, never a score, never a signature, never an internal error.</summary>
public sealed record IdentityPageResultDto(string Status, string Code, string? DocumentType, IReadOnlyList<string> MissingPages,
    bool Retryable, bool Replayed, SessionStateDto Session);

/// <summary>
/// The applicant entry point of an identified (routed) journey. The applicant submits a page and a client-chosen idempotency key;
/// everything else (candidates, page roles, the operation, the expected page, the route) is derived on the server from the
/// session's immutable snapshot and the route catalogue. The work itself is <see cref="RouteLifecycleService"/>.
/// </summary>
public sealed partial class KycSessionService
{
    private static readonly Regex IdempotencyKeyPattern = new("^[A-Za-z0-9_\\-]{8,64}$", RegexOptions.Compiled);

    public const string IdentityRequirementKey = DefaultWorkflow.IdentityRequirementKey;

    public Task<IdentityPageResultDto> SubmitPrimaryPageAsync(Guid id, string? idempotencyKey, IFormFile? file, CancellationToken ct) =>
        SubmitIdentityPageAsync(id, idempotencyKey, file, additional: false, ct);

    public Task<IdentityPageResultDto> SubmitAdditionalPageAsync(Guid id, string? idempotencyKey, IFormFile? file, CancellationToken ct) =>
        SubmitIdentityPageAsync(id, idempotencyKey, file, additional: true, ct);

    private async Task<IdentityPageResultDto> SubmitIdentityPageAsync(Guid id, string? idempotencyKey, IFormFile? file, bool additional, CancellationToken ct)
    {
        if (idempotencyKey is null || !IdempotencyKeyPattern.IsMatch(idempotencyKey))
            throw new RequestValidationException("Idempotency-Key", "An Idempotency-Key of 8-64 letters, digits, '-' or '_' is required.");

        // Read-only look first: the lifecycle service works on its own units of work and must not find the session tracked here.
        var stored = await db.KycSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct) ?? throw new KeyNotFoundException("Session not found.");
        var snapshot = JsonSerializer.Deserialize<WorkflowSnapshot>(stored.ConfigurationSnapshotJson, Json)!;
        if (!snapshot.IsRouted || snapshot.Requirements is not { Count: 1 })
            throw new WorkflowViolationException("ROUTING_NOT_ENABLED", "This session does not identify its document.");
        EnsureRoutingOpen(snapshot);
        var runtimeBefore = LoadRuntime(stored, clock);
        if (runtimeBefore.IsTerminal) throw new WorkflowViolationException("SESSION_CLOSED", $"The session is {runtimeBefore.Status} and can no longer change.");
        if (!runtimeBefore.DocumentCaptureOpen)
            throw new WorkflowViolationException("CAPTURE_NOT_EXPECTED", $"Document capture is not open while station {runtimeBefore.CurrentStation} is {runtimeBefore.CurrentProgress.Status}.");

        ValidatedImage image;
        try { image = await CaptureFileValidator.ValidateAsync(file, storageOptions.Value.MaxUploadBytes, ct); }
        catch (RequestValidationException) { logger.LogInformation("Identity page rejected: invalid image (session {Reference})", stored.Reference); throw; }

        var request = new RouteRequest(id, snapshot.Requirements[0].Key, RouteCatalogue.Types, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(stored.ConfigurationSnapshotJson))),
            idempotencyKey, image.Content, image.ContentType, image.Extension);
        var result = additional ? await lifecycle.SubmitAdditionalPageAsync(request, ct) : await lifecycle.SubmitPrimaryPageAsync(request, ct);

        // A fresh load: the lifecycle committed behind this method's back. A replay changed nothing and needs nothing more.
        var (session, runtime) = await LoadAsync(id, ct);
        // A replay is evaluated too while capture is still open: if the first request stored the page but its verification was never
        // saved, the retry finishes it. Evaluating a settled or unsettled capture twice changes nothing else.
        if (result.Status is LifecycleStatus.ESTABLISHED or LifecycleStatus.REPLACED or LifecycleStatus.PAGE_ACCEPTED && runtime.DocumentCaptureOpen)
        {
            try
            {
                var rows = await EnsureProgressAsync(session, runtime, ct);
                if (!result.Replayed) runtime.RecordActivity(KycEventType.REQUIREMENT_PROGRESS_INITIALIZED, $"Identity page {result.Status}", new { status = result.Status.ToString(), type = result.DocumentType });
                var evaluation = RequirementEngine.Evaluate(runtime.Snapshot, ToSideProgress(rows));
                await FinishIfSettledAsync(session, runtime, rows, evaluation, ct);
                sessions.TouchSession(session);
                await SaveAsync(session, runtime, ct);
            }
            catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 })
            {
                // Another request saved first and nothing of this evaluation was committed. If the route is still the one this page
                // belongs to, that request evaluated the same pages and this one has nothing to add. Otherwise it is stale.
                db.ChangeTracker.Clear();
                if ((await EffectiveRoute.CurrentSelectionAsync(db, id, request.RequirementKey, ct))?.Id != result.SelectionId)
                    throw new WorkflowViolationException("CONCURRENT_UPDATE", "The document was replaced by another request. Refresh and retry.");
                (session, runtime) = await LoadAsync(id, ct);
            }
        }
        logger.LogInformation("Identity page for session {Reference}: {Status} {Code}", session.Reference, result.Status, result.Code);
        var retryable = result.Status is LifecycleStatus.TECHNICAL_FAILURE || (result.Status == LifecycleStatus.REFUSED && result.Code is not ("SESSION_CLOSED" or "IDEMPOTENCY_KEY_REUSED"));
        return new IdentityPageResultDto(result.Status.ToString(), result.Code, result.DocumentType, result.MissingPages, retryable, result.Replayed, State(session, runtime));
    }

    /// <summary>The route type to resolve a routed snapshot with: the current selection's, or null before one exists.</summary>
    internal static async Task<WorkflowRuntime> LoadRuntimeAsync(Data.KycDbContext db, KycSession session, TimeProvider clock, CancellationToken ct)
    {
        var raw = LoadRuntime(session, clock);
        if (!raw.Snapshot.IsRouted || raw.Snapshot.Requirements is not { Count: > 0 } requirements) return raw;
        var selection = await EffectiveRoute.CurrentSelectionAsync(db, session.Id, requirements[0].Key, ct);
        return LoadRuntime(session, clock, selection?.DocumentType);
    }
}
