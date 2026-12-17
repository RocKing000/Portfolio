using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Services.Identification;

public enum LifecycleStatus { ESTABLISHED, REPLACED, PAGE_ACCEPTED, REFUSED, TECHNICAL_FAILURE }

/// <summary>What the applicant is told. Never contains a document type the server did not establish, and never a score.</summary>
public sealed record LifecycleResult(LifecycleStatus Status, string Code, string? DocumentType, IReadOnlyList<string> MissingPages,
    Guid? EvidenceId, Guid? SelectionId, bool Replayed = false);

public sealed record RouteRequest(Guid SessionId, string RequirementKey, IReadOnlyList<string> Candidates, string SnapshotHash,
    string IdempotencyKey, byte[] Image, string ContentType, string Extension);

/// <summary>
/// The three server-controlled capture operations of an identified journey (<c>PRIMARY_FIRST</c>):
/// <list type="bullet">
/// <item><b>Primary page</b> (intake, or replacement when a route is already selected): identified, and only a completed
/// IDENTIFIED primary page creates a selection; a replacement supersedes the old one and resets its pages.</item>
/// <item><b>Additional page</b>: bound to the current selection, never creates one.</item>
/// </list>
/// The identification call is made before any database transaction. Evidence, attempt, selection, progress and the idempotency
/// record are then committed together; a replacement that fails changes nothing about the selection in force.
/// </summary>
public sealed class RouteLifecycleService(KycDbContext db, IIdentificationClient identifier, IEvidenceStorage storage, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<LifecycleResult> SubmitPrimaryPageAsync(RouteRequest r, CancellationToken ct) => RunAsync(r, additional: false, ct);
    public Task<LifecycleResult> SubmitAdditionalPageAsync(RouteRequest r, CancellationToken ct) => RunAsync(r, additional: true, ct);

    private async Task<LifecycleResult> RunAsync(RouteRequest r, bool additional, CancellationToken ct)
    {
        var imageHash = Convert.ToHexStringLower(SHA256.HashData(r.Image));
        var operation = additional ? "ADDITIONAL_PAGE" : "PRIMARY_PAGE";
        // Idempotency first: the same key and body returns the original committed result; the same key with another body is refused.
        // Only after that is any state checked.
        var requestHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{operation}|{r.RequirementKey}|{imageHash}|{string.Join(',', r.Candidates.Order(StringComparer.Ordinal))}|{r.SnapshotHash}")));
        if (await db.CaptureRequests.AsNoTracking().SingleOrDefaultAsync(c => c.KycSessionId == r.SessionId && c.IdempotencyKey == r.IdempotencyKey, ct) is { } prior)
            return Replay(prior, requestHash);

        var session = await db.KycSessions.AsNoTracking().SingleAsync(s => s.Id == r.SessionId, ct);
        if (session.Status is SessionStatus.COMPLETED or SessionStatus.FAILED or SessionStatus.CANCELLED or SessionStatus.MANUAL_REVIEW or SessionStatus.EXPIRED)
            return await RecordRefusalAsync(r, operation, requestHash, "SESSION_CLOSED", ct);

        var current = await EffectiveRoute.LoadAsync(db, r.SessionId, r.RequirementKey, ct);
        var permitted = RouteCatalogue.Permitted(r.Candidates);
        if (permitted.Count == 0) return await RecordRefusalAsync(r, operation, requestHash, "NO_ACCEPTED_DOCUMENT_TYPE", ct);

        ExpectedPage? expected = null;
        if (additional)
        {
            if (!current.HasRoute) return await RecordRefusalAsync(r, operation, requestHash, "NO_ROUTE_SELECTED", ct);
            var next = current.MissingRoles.FirstOrDefault();
            if (next is null) return await RecordRefusalAsync(r, operation, requestHash, "ROUTE_ALREADY_COMPLETE", ct);
            // The primary page is only ever replaced (a new selection), never re-filled on the old one (e.g. after a reviewer's recapture).
            if (next == RouteCatalogue.PrimaryRole(current.Selection!.DocumentType))
                return await RecordRefusalAsync(r, operation, requestHash, "PRIMARY_PAGE_REQUIRED", ct);
            expected = new(current.Selection!.DocumentType, next);
            permitted = RouteCatalogue.Permitted([current.Selection.DocumentType]);
        }

        var evidenceId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        var identifyOperation = additional ? IdentifyOperation.ADDITIONAL_PAGE : current.HasRoute ? IdentifyOperation.REPLACEMENT : IdentifyOperation.INTAKE;
        var result = await identifier.IdentifyAsync(new IdentifyInput(attemptId, identifyOperation, evidenceId, imageHash, r.ContentType, r.Image,
            permitted, expected, r.SnapshotHash, RouteCatalogue.Version, RouteCatalogue.Hash, "identify-policy/1", null), ct);

        string? storedKey = null;
        try
        {
            storedKey = await storage.SaveAsync(r.SessionId, EvidenceType.DOCUMENT_INTAKE, r.Image, r.Extension, ct);
            var key = storedKey;
            // The configured retrying strategy needs a user transaction to run as one retriable unit.
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct);

                // An accepted page changes what the case is about, so it moves the session's row version: a verification still running
                // on the previous pages then fails to save instead of writing stale results. The update runs first, to take the row
                // lock; the page is then refused if document capture closed while the service was thinking (verified, cancelled...).
                var sessionMoved = false;
                if (result.Established)
                {
                    await db.KycSessions.Where(s => s.Id == r.SessionId)
                        .ExecuteUpdateAsync(set => set.SetProperty(s => s.ProgressPercent, s => s.ProgressPercent), ct);
                    var locked = await db.KycSessions.AsNoTracking().SingleAsync(s => s.Id == r.SessionId, ct);
                    sessionMoved = locked.Status != session.Status || locked.CurrentStation > StationKey.DOCUMENT_CAPTURE;
                }

                // The route may have changed while the service was thinking (a replacement committed meanwhile): the answer was
                // made against a route that is no longer current, so it must not extend or replace anything.
                var now = await EffectiveRoute.CurrentSelectionAsync(db, r.SessionId, r.RequirementKey, ct);
                var stale = now?.Id != current.Selection?.Id;

                var seq = (await db.IdentificationAttempts.Where(a => a.EvidenceId == evidenceId).MaxAsync(a => (int?)a.AttemptSeq, ct) ?? 0) + 1;
                var evidence = new CapturedEvidence
                {
                    Id = evidenceId, KycSessionId = r.SessionId, EvidenceType = EvidenceType.DOCUMENT_INTAKE, RequirementKey = r.RequirementKey,
                    StorageKey = storedKey, ContentType = r.ContentType, SizeBytes = r.Image.LongLength, Sha256 = imageHash.ToUpperInvariant(),
                    Attempt = (await db.CapturedEvidence.CountAsync(e => e.KycSessionId == r.SessionId && e.RequirementKey == r.RequirementKey, ct)) + 1,
                    IsCurrent = false, CapturedAt = clock.GetUtcNow(), IdentificationAttemptId = null,
                };
                db.CapturedEvidence.Add(evidence);
                db.IdentificationAttempts.Add(Attempt(r, attemptId, evidenceId, imageHash, seq, identifyOperation, current.Selection?.Id, result));
                await db.SaveChangesAsync(ct);

                LifecycleResult outcome;
                if (!result.Completed)
                    outcome = new(LifecycleStatus.TECHNICAL_FAILURE, result.Failure.ToString(), null, current.MissingRoles, evidenceId, current.Selection?.Id);
                else if (stale)
                    outcome = new(LifecycleStatus.REFUSED, "ROUTE_CHANGED_DURING_IDENTIFICATION", current.Selection?.DocumentType, current.MissingRoles, evidenceId, now?.Id);
                else if (!result.Established)
                    outcome = new(LifecycleStatus.REFUSED, result.Outcome!.Value.ToString(), current.Selection?.DocumentType, current.MissingRoles, evidenceId, current.Selection?.Id);
                else if (sessionMoved)
                    outcome = new(LifecycleStatus.REFUSED, "CONCURRENT_UPDATE", current.Selection?.DocumentType, current.MissingRoles, evidenceId, current.Selection?.Id);
                else if (additional)
                    outcome = await BindAdditionalAsync(r, current, evidence, result, attemptId, ct);
                else
                    outcome = await EstablishAsync(r, current, evidence, result, attemptId, identifyOperation, ct);

                db.CaptureRequests.Add(Record(r, operation, requestHash, outcome));
                await db.SaveChangesAsync(ct);

                await tx.CommitAsync(ct);
                return outcome;
            });
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 })
        {
            // Another request won: a concurrent replacement, or the same idempotency key. Nothing of this request is committed.
            db.ChangeTracker.Clear();
            if (storedKey is not null) { try { await storage.DeleteAsync(storedKey, CancellationToken.None); } catch { /* best effort */ } }
            if (await db.CaptureRequests.AsNoTracking().SingleOrDefaultAsync(c => c.KycSessionId == r.SessionId && c.IdempotencyKey == r.IdempotencyKey, CancellationToken.None) is { } won)
                return Replay(won, requestHash);
            return new(LifecycleStatus.REFUSED, "CONCURRENT_UPDATE", null, [], null, null);
        }
        catch
        {
            if (storedKey is not null) { try { await storage.DeleteAsync(storedKey, CancellationToken.None); } catch { /* best effort */ } }
            throw;
        }
    }

    /// <summary>A primary page that identified: create the first selection, or a new one superseding the current.</summary>
    private async Task<LifecycleResult> EstablishAsync(RouteRequest r, EffectiveRouteState current, CapturedEvidence evidence, IdentifyResult result,
        Guid attemptId, IdentifyOperation operation, CancellationToken ct)
    {
        var type = result.DocumentType!;
        if (result.PageRole != RouteCatalogue.PrimaryRole(type))
            return new(LifecycleStatus.REFUSED, "PRIMARY_PAGE_REQUIRED", current.Selection?.DocumentType, current.MissingRoles, evidence.Id, current.Selection?.Id);

        var previous = current.Selection;
        var selection = new DocumentRouteSelection
        {
            Id = Guid.NewGuid(), KycSessionId = r.SessionId, RequirementKey = r.RequirementKey, Seq = (previous?.Seq ?? 0) + 1,
            PrevSeq = previous?.Seq, SupersedesSelectionId = previous?.Id, DocumentType = type, IdentificationAttemptId = attemptId,
            PrimaryEvidenceId = evidence.Id, Operation = operation.ToString(), CreatedAt = clock.GetUtcNow(),
        };
        db.RouteSelections.Add(selection);
        await db.SaveChangesAsync(ct);

        // The previous selection's pages are retained but no longer current, and its progress is reset for the new route.
        if (previous is not null)
        {
            foreach (var old in await db.CapturedEvidence.Where(e => e.KycSessionId == r.SessionId && e.RequirementKey == r.RequirementKey && e.IsCurrent).ToListAsync(ct))
                old.IsCurrent = false;
            await RouteSupersession.SupersedeDerivedAsync(db, r.SessionId, r.RequirementKey, ct);
        }
        await db.KycSessions.Where(s => s.Id == r.SessionId).ExecuteUpdateAsync(set => set.SetProperty(s => s.DocumentType, type), ct);
        var roles = RouteCatalogue.RolesFor(type);
        evidence.EvidenceType = EvidenceType.DOCUMENT_FRONT;
        evidence.SideKey = roles[0];
        evidence.RouteSelectionId = selection.Id;
        evidence.IdentificationAttemptId = attemptId;
        evidence.IsCurrent = true;
        await ResetProgressAsync(r, selection, type, roles, evidence.Id, ct);
        await db.SaveChangesAsync(ct);
        return new(previous is null ? LifecycleStatus.ESTABLISHED : LifecycleStatus.REPLACED, "OK", type, roles.Skip(1).ToList(), evidence.Id, selection.Id);
    }

    private async Task ResetProgressAsync(RouteRequest r, DocumentRouteSelection selection, string type, IReadOnlyList<string> roles, Guid primaryEvidence, CancellationToken ct)
    {
        var rows = await db.SessionRequirementProgress.Where(p => p.KycSessionId == r.SessionId && p.RequirementKey == r.RequirementKey).ToListAsync(ct);
        foreach (var role in roles)
        {
            var row = rows.FirstOrDefault(p => p.SideKey == role);
            if (row is null)
            {
                row = new SessionRequirementProgress { Id = Guid.NewGuid(), KycSessionId = r.SessionId, RequirementKey = r.RequirementKey, SideKey = role, ExpectedDocumentType = type };
                db.SessionRequirementProgress.Add(row);
            }
            row.RouteSelectionId = selection.Id;
            row.ExpectedDocumentType = type;   // a row reused by a replacement of another type must not keep the old expectation
            row.Status = role == roles[0] ? RequirementSideStatus.CAPTURED : RequirementSideStatus.PENDING;
            row.CurrentEvidenceId = role == roles[0] ? primaryEvidence : null;
            row.LastReasonCode = null;
            row.AttemptsUsed = role == roles[0] ? 1 : 0;
        }
        // Rows of the previous route that this route does not use no longer describe anything held.
        foreach (var stale in rows.Where(p => !roles.Contains(p.SideKey)))
        {
            stale.RouteSelectionId = selection.Id;
            stale.Status = RequirementSideStatus.PENDING;
            stale.CurrentEvidenceId = null;
        }
    }

    private async Task<LifecycleResult> BindAdditionalAsync(RouteRequest r, EffectiveRouteState current, CapturedEvidence evidence, IdentifyResult result,
        Guid attemptId, CancellationToken ct)
    {
        var selection = current.Selection!;
        var role = current.MissingRoles.First();
        if (result.DocumentType != selection.DocumentType || result.PageRole != role)
            return new(LifecycleStatus.REFUSED, "PAGE_ROLE_MISMATCH", selection.DocumentType, current.MissingRoles, evidence.Id, selection.Id);
        evidence.EvidenceType = EvidenceType.DOCUMENT_BACK;
        evidence.SideKey = role;
        evidence.RouteSelectionId = selection.Id;
        evidence.IdentificationAttemptId = attemptId;
        evidence.IsCurrent = true;
        var row = await db.SessionRequirementProgress.SingleAsync(p => p.KycSessionId == r.SessionId && p.RequirementKey == r.RequirementKey && p.SideKey == role, ct);
        row.RouteSelectionId = selection.Id;
        row.Status = RequirementSideStatus.CAPTURED;
        row.CurrentEvidenceId = evidence.Id;
        row.AttemptsUsed++;
        await db.SaveChangesAsync(ct);
        return new(LifecycleStatus.PAGE_ACCEPTED, "OK", selection.DocumentType, current.MissingRoles.Skip(1).ToList(), evidence.Id, selection.Id);
    }

    private DocumentIdentificationAttempt Attempt(RouteRequest r, Guid id, Guid evidenceId, string hash, int seq, IdentifyOperation op, Guid? context, IdentifyResult x) => new()
    {
        Id = id, KycSessionId = r.SessionId, RequirementKey = r.RequirementKey, EvidenceId = evidenceId, EvidenceSha256 = hash.ToUpperInvariant(), AttemptSeq = seq,
        Operation = op.ToString(), ContextSelectionId = context, IsCompleted = x.Completed,
        Outcome = x.Completed ? x.Outcome!.Value.ToString() : null, TechnicalFailure = x.Completed ? null : x.Failure.ToString(),
        DocumentType = x.DocumentType, PageRole = x.PageRole, TypeBasis = x.TypeBasis, RoleBasis = x.RoleBasis,
        Confidence = x.Confidence is { } c ? (decimal)Math.Min(1.0, Math.Max(0.0, c)) : null,
        CatalogueVersion = x.CatalogueVersion, RuleSetVersion = x.RuleSetVersion, PolicyVersion = x.PolicyVersion, PolicyCalibrated = x.PolicyCalibrated,
        Provider = x.Provider, SnapshotHash = r.SnapshotHash, RouteCatalogueVersion = RouteCatalogue.Version, RouteCatalogueHash = RouteCatalogue.Hash,
        CreatedAt = clock.GetUtcNow(),
    };

    private CaptureRequest Record(RouteRequest r, string operation, string hash, LifecycleResult outcome) => new()
    {
        Id = Guid.NewGuid(), KycSessionId = r.SessionId, IdempotencyKey = r.IdempotencyKey, RequestHash = hash, Operation = operation,
        EvidenceId = outcome.EvidenceId, RouteSelectionId = outcome.SelectionId, ResponseStatus = outcome.Status == LifecycleStatus.TECHNICAL_FAILURE ? 503 : 200,
        ResponseJson = JsonSerializer.Serialize(outcome, Json), CreatedAt = clock.GetUtcNow(),
    };

    private async Task<LifecycleResult> RecordRefusalAsync(RouteRequest r, string operation, string hash, string code, CancellationToken ct)
    {
        var outcome = new LifecycleResult(LifecycleStatus.REFUSED, code, null, [], null, null);
        db.CaptureRequests.Add(Record(r, operation, hash, outcome));
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); }   // a concurrent request with this key won; its answer stands
        return outcome;
    }

    private static LifecycleResult Replay(CaptureRequest prior, string requestHash)
    {
        if (!string.Equals(prior.RequestHash, requestHash, StringComparison.Ordinal))
            return new(LifecycleStatus.REFUSED, "IDEMPOTENCY_KEY_REUSED", null, [], null, null);
        return JsonSerializer.Deserialize<LifecycleResult>(prior.ResponseJson!, Json)! with { Replayed = true };
    }
}
