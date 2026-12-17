using System.Security.Cryptography;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Workflow;
using Kyc.API.Validators;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Services;

/// <summary>
/// Phase 5 stage 4: requirement-driven document capture. The session's stored snapshot is the only source of requirements;
/// nothing the client sends (type, order, side, mandatory flag) is trusted. Rules come from <see cref="RequirementEngine"/>.
/// Stage 5: every completed requirement is verified independently by <see cref="RequirementDocumentVerifier"/> (see <see cref="LoadRequirementWorkAsync"/>);
/// <see cref="GetProcessingEvidenceAsync"/> remains only for legacy sessions.
/// </summary>
public sealed partial class KycSessionService
{
    public async Task<RequirementsOverviewDto> GetRequirementsAsync(Guid id, CancellationToken ct)
    {
        var (session, runtime) = await LoadAsync(id, ct);
        if (runtime.CheckTimeout()) await SaveAsync(session, runtime, ct);
        if (!runtime.UsesRequirements) return RequirementsOverviewDto.Legacy;
        var rows = await EnsureProgressAsync(session, runtime, ct);
        return await OverviewAsync(session, runtime, rows, ct);
    }

    /// <summary>
    /// The applicant's overview. For an identified route only the current selection is shown: rows of another selection, or rows
    /// pointing at a page that no longer counts (superseded, deleted), and readings of another selection, are left out.
    /// </summary>
    private async Task<RequirementsOverviewDto> OverviewAsync(KycSession session, WorkflowRuntime runtime, List<SessionRequirementProgress> rows, CancellationToken ct)
    {
        var analyses = await ocr.GetCurrentForRequirementsAsync(session.Id, ct);
        if (!runtime.Snapshot.IsRouted || runtime.Snapshot.Requirements is not [var route]) return BuildOverview(runtime, rows, analyses);
        var state = await Identification.EffectiveRoute.LoadAsync(db, session.Id, route.Key, ct);
        var selection = state.Selection?.Id;
        var held = state.HeldPages.Values.Select(e => e.Id).ToHashSet();
        var shown = rows.Where(r => r.RequirementKey != route.Key
            || (r.RouteSelectionId == selection || selection is null && r.RouteSelectionId is null) && (r.CurrentEvidenceId is not { } id || held.Contains(id))).ToList();
        return BuildOverview(runtime, shown, analyses.Where(a => a.RequirementKey != route.Key || a.RouteSelectionId == selection).ToList());
    }

    public async Task<RequirementCaptureResultDto> CaptureRequirementAsync(
        Guid id, string requirementKey, string sideKey, int? expectedAttempt, IFormFile? file, CancellationToken ct, string? captureMethod = null)
    {
        var (session, runtime) = await LoadAsync(id, ct);
        var method = ParseCaptureMethod(captureMethod);
        // A routed session's pages are accepted only through the identity endpoints: this generic path would store an unidentified page.
        if (runtime.Snapshot.IsRouted)
            throw new WorkflowViolationException("USE_IDENTITY_DOCUMENT_ENDPOINT", "This session identifies its document; submit pages through the identity-document endpoints.");
        await ApplyTimeoutAsync(session, runtime, method, ct);
        if (!runtime.UsesRequirements)
            throw new WorkflowViolationException("REQUIREMENTS_NOT_ENABLED", "This session does not use document requirements.");
        if (runtime.IsTerminal)
            throw new WorkflowViolationException("SESSION_CLOSED", $"The session is {runtime.Status} and can no longer change.");

        var rows = await EnsureProgressAsync(session, runtime, ct);
        var snapshot = runtime.Snapshot;
        var requirement = snapshot.Requirements!.FirstOrDefault(r => r.Key == requirementKey);
        var side = requirement?.Sides.FirstOrDefault(s => s.SideKey == sideKey);
        // Only keys that exist in the snapshot are ever echoed into audit data.
        var safeKey = requirement?.Key;
        var safeSide = side?.SideKey;

        if (!runtime.DocumentCaptureOpen)
            await RejectAsync(session, runtime, "CAPTURE_NOT_EXPECTED",
                $"Document capture is not open while station {runtime.CurrentStation} is {runtime.CurrentProgress.Status}.", safeKey, safeSide, ct);

        var before = ToSideProgress(rows);
        var decision = RequirementEngine.CanCapture(snapshot, before, requirementKey, sideKey);
        if (!decision.Allowed)
            await RejectAsync(session, runtime, decision.Code!, decision.Message!, safeKey, safeSide, ct);

        var row = rows.Single(r => r.RequirementKey == requirement!.Key && r.SideKey == side!.SideKey);
        if (expectedAttempt is null)
            throw new RequestValidationException("expectedAttempt", "expectedAttempt is required.");
        if (row.AttemptsUsed != expectedAttempt)
            await RejectAsync(session, runtime, "STALE_CAPTURE", "This document changed since the page was loaded. Refresh and try again.", safeKey, safeSide, ct);

        ValidatedImage image;
        try { image = await CaptureFileValidator.ValidateAsync(file, storageOptions.Value.MaxUploadBytes, ct); }
        catch (RequestValidationException)
        {
            await RecordRejectionAsync(session, runtime, "INVALID_IMAGE", safeKey, safeSide, ct);
            throw;
        }

        var wasDone = RequirementEngine.IsDone(row.Status);
        var evaluationBefore = RequirementEngine.Evaluate(snapshot, before);
        var type = side!.Sequence <= 1 ? EvidenceType.DOCUMENT_FRONT : EvidenceType.DOCUMENT_BACK;
        // A manual frame is checked here, before an attempt is counted or anything is stored.
        FrameCheck? checkedFrame = null;
        if (method != CaptureMethodKind.AUTOMATIC)
        {
            var documentType = requirement!.DocumentType == RequiredDocumentType.ANY_SUPPORTED ? null : requirement.DocumentType.ToString();
            try { checkedFrame = await CheckFrameAsync(method, false, documentType, side.Sequence <= 1, image, ct); }
            catch (WorkflowViolationException e)
            {
                await RecordRejectionAsync(session, runtime, e.Code, safeKey, safeSide, ct);
                throw;
            }
        }
        string? storedKey = null;
        try
        {
            // Everything below is staged in one unit of work (evidence, supersede, progress, session, events): one SaveChanges.
            await sessions.SupersedeEvidenceAsync(session.Id, requirement!.Key, side.SideKey, ct);
            storedKey = await storage.SaveAsync(session.Id, type, image.Content, image.Extension, ct);
            var evidenceId = Guid.NewGuid();
            row.AttemptsUsed++;
            sessions.AddEvidence(new CapturedEvidence
            {
                Id = evidenceId,
                KycSessionId = session.Id,
                EvidenceType = type,
                RequirementKey = requirement.Key,
                SideKey = side.SideKey,
                StorageKey = storedKey,
                ContentType = image.ContentType,
                SizeBytes = image.Content.LongLength,
                Sha256 = Convert.ToHexString(SHA256.HashData(image.Content)),
                Attempt = row.AttemptsUsed,
                CapturedAt = clock.GetUtcNow(),
            });
            // Asked for a person, or unreadable: stored as it is, never read automatically, and the case goes to review.
            var held = method == CaptureMethodKind.ASSISTED || checkedFrame?.Issues.Count > 0;
            row.Status = held ? RequirementSideStatus.MANUAL_REVIEW : RequirementSideStatus.CAPTURED;
            row.CurrentEvidenceId = evidenceId;
            row.LastReasonCode = !held ? null : method == CaptureMethodKind.ASSISTED ? AssistedCaptureCode : UnreadableCaptureCode;

            if (wasDone)
                runtime.RecordActivity(KycEventType.REQUIREMENT_RECAPTURE_REQUESTED, $"{requirement.Key} / {side.SideKey} recaptured",
                    new { requirementKey = requirement.Key, sideKey = side.SideKey, attempt = row.AttemptsUsed });
            runtime.RecordRequirementCapture(requirement.Key, side.SideKey, row.AttemptsUsed);
            if (checkedFrame is not null) RecordFallbackCapture(runtime, method, type, requirement.Key, side.SideKey, checkedFrame.Issues);

            var evaluation = RequirementEngine.Evaluate(snapshot, ToSideProgress(rows));
            AuditTransitions(runtime, requirement, side.SideKey, row, evaluationBefore, evaluation);

            await FinishIfSettledAsync(session, runtime, rows, evaluation, ct);

            sessions.TouchSession(session);
            await SaveAsync(session, runtime, ct);
        }
        catch
        {
            // The database commit failed (or a later step threw): do not leave an encrypted file nobody references.
            if (storedKey is not null) { try { await storage.DeleteAsync(storedKey, CancellationToken.None); } catch { /* best effort */ } }
            throw;
        }

        logger.LogInformation("KYC session {Reference} requirement side captured (attempt {Attempt})", session.Reference, row.AttemptsUsed);
        return new RequirementCaptureResultDto(State(session, runtime), await OverviewAsync(session, runtime, rows, ct));
    }

    /// <summary>
    /// Skips an optional requirement (or, for an optional alternative group, the whole group). Server-authoritative: the token, the
    /// snapshot and the engine decide; the decision is persisted on the progress rows, so refresh and restart keep it. A skip is final
    /// for the session and never deletes evidence. Skipping the last open optional requirement completes the Document Capture station.
    /// </summary>
    public async Task<RequirementCaptureResultDto> SkipRequirementAsync(Guid id, string requirementKey, CancellationToken ct)
    {
        var (session, runtime) = await LoadAsync(id, ct);
        if (runtime.CheckTimeout())
        {
            await SaveAsync(session, runtime, ct);
            throw new WorkflowViolationException("STATION_TIMED_OUT", runtime.StatusMessage ?? "The station timed out.");
        }
        if (!runtime.UsesRequirements)
            throw new WorkflowViolationException("REQUIREMENTS_NOT_ENABLED", "This session does not use document requirements.");
        if (runtime.IsTerminal)
            throw new WorkflowViolationException("SESSION_CLOSED", $"The session is {runtime.Status} and can no longer change.");

        var rows = await EnsureProgressAsync(session, runtime, ct);
        var snapshot = runtime.Snapshot;
        var requirement = snapshot.Requirements!.FirstOrDefault(r => r.Key == requirementKey);
        var safeKey = requirement?.Key;

        if (!runtime.DocumentCaptureOpen)
            await RejectAsync(session, runtime, "CAPTURE_NOT_EXPECTED", "Document capture is not open.", safeKey, null, ct, KycEventType.REQUIREMENT_SKIP_REJECTED);
        runtime.EnsureNotTimedOut();
        var before = ToSideProgress(rows);
        var decision = RequirementEngine.CanSkip(snapshot, before, requirementKey);
        if (!decision.Allowed)
            await RejectAsync(session, runtime, decision.Code!, decision.Message!, safeKey, null, ct, KycEventType.REQUIREMENT_SKIP_REJECTED);

        var keys = (requirement!.AlternativeGroup is null ? [requirement] : snapshot.Requirements!.Where(r => r.AlternativeGroup == requirement.AlternativeGroup).ToList())
            .Select(r => r.Key).ToHashSet();
        foreach (var r in rows.Where(r => keys.Contains(r.RequirementKey)))
        {
            r.Status = RequirementSideStatus.SKIPPED;
            r.LastReasonCode = "SKIPPED_BY_APPLICANT";
        }
        runtime.RecordActivity(KycEventType.REQUIREMENT_SKIPPED, $"{string.Join(", ", keys.Order())} skipped",
            new { requirementKeys = keys.Order().ToArray(), group = requirement.AlternativeGroup });

        await FinishIfSettledAsync(session, runtime, rows, RequirementEngine.Evaluate(snapshot, ToSideProgress(rows)), ct);
        // A skipped optional document has no verification consequence: its earlier analysis (if any) stops being current.
        await ocr.SupersedeForRequirementsAsync(session.Id, keys, ct);
        sessions.TouchSession(session);
        await SaveAsync(session, runtime, ct);
        logger.LogInformation("KYC session {Reference} optional requirement skipped", session.Reference);
        return new RequirementCaptureResultDto(State(session, runtime), await OverviewAsync(session, runtime, rows, ct));
    }

    /// <summary>When every mandatory requirement is satisfied and no optional one is still open, completes the station and runs the existing verification.</summary>
    private async Task FinishIfSettledAsync(KycSession session, WorkflowRuntime runtime, List<SessionRequirementProgress> rows, RequirementEvaluation evaluation, CancellationToken ct)
    {
        if (!evaluation.Settled) return;
        await VerifyAndReconcileAsync(session, runtime, rows, completeCapture: true, ct);
    }

    /// <summary>
    /// Runs the existing verification (now per requirement) and puts only the requirements that need it back to recapture.
    /// An optional requirement that failed with nothing left to retry no longer blocks the session, so the remaining
    /// requirements are verified again (already analysed evidence is reused, never re-run); bounded by three passes.
    /// </summary>
    private async Task VerifyAndReconcileAsync(KycSession session, WorkflowRuntime runtime, List<SessionRequirementProgress> rows, bool completeCapture, CancellationToken ct)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            if (completeCapture || pass > 0) runtime.CompleteDocumentCapture();
            var outcomes = await RunAutomaticStationsAsync(session, runtime, ct);
            var settledAgain = ReconcileAfterProcessing(runtime, rows, outcomes);
            if (!settledAgain) return;
        }
        // Still failing after every pass: what is left is held for a person rather than failed.
        if (runtime.DocumentCaptureOpen)
        {
            HoldUnverified(runtime, rows, NotComplete(runtime, rows), "VERIFICATION_PASSES_EXHAUSTED");
            runtime.CompleteDocumentCapture();
            await RunAutomaticStationsAsync(session, runtime, ct);
        }
    }

    /// <summary>
    /// The completed requirements to verify, each with its current evidence in side order. Skipped requirements, alternatives that were not
    /// needed and anything not complete are never processed; the requirement set comes from the immutable snapshot only.
    /// </summary>
    private async Task<IReadOnlyList<RequirementWork>> LoadRequirementWorkAsync(KycSession session, WorkflowRuntime runtime, CancellationToken ct)
    {
        var rows = await sessions.GetProgressAsync(session.Id, ct);
        var work = new List<RequirementWork>();
        // Routed: exactly the pages that count for the current selection, and only when all of them are held.
        if (runtime.Snapshot.IsRouted)
        {
            foreach (var requirement in runtime.Snapshot.Requirements!)
            {
                var route = await Identification.EffectiveRoute.LoadAsync(db, session.Id, requirement.Key, ct);
                if (!route.Complete) continue;
                var pages = requirement.Sides.OrderBy(s => s.Sequence).Where(s => route.HeldPages.ContainsKey(s.SideKey))
                    .Select(s => new RequirementWorkSide(s, route.HeldPages[s.SideKey].Id)).ToList();
                work.Add(new(requirement, pages, route.Selection!.Id, route.HeldPages[pages[0].Side.SideKey].IdentificationAttemptId));
            }
            return work;
        }
        foreach (var item in RequirementEngine.Evaluate(runtime.Snapshot, ToSideProgress(rows)).Items.Where(i => i.State == RequirementState.COMPLETE))
        {
            var sides = new List<RequirementWorkSide>();
            foreach (var s in item.Requirement.Sides.OrderBy(s => s.Sequence))
                if (await sessions.GetCurrentRequirementEvidenceAsync(session.Id, item.Requirement.Key, s.SideKey, ct) is { } evidence)
                    sides.Add(new(s, evidence.Id));
            if (sides.Count > 0) work.Add(new(item.Requirement, sides));
        }
        return work;
    }

    // progress initialisation

    public static List<SessionRequirementProgress> NewProgressRows(Guid sessionId, WorkflowSnapshot snapshot) =>
        snapshot.Requirements!.OrderBy(r => r.DisplayOrder)
            .SelectMany(r => r.Sides.OrderBy(s => s.Sequence).Select(s => new SessionRequirementProgress
            {
                Id = Guid.NewGuid(),
                KycSessionId = sessionId,
                RequirementKey = r.Key,
                SideKey = s.SideKey,
                ExpectedDocumentType = r.DocumentType.ToString(),
            })).ToList();

    /// <summary>
    /// Creates any missing progress row (deterministic: every requirement x side of the snapshot). Idempotent and safe under
    /// concurrency: a lost race hits the unique (session, requirement, side) index, the duplicate rows are discarded and the
    /// winner's rows are re-read. Existing rows (attempt counts included) are never modified.
    /// </summary>
    private async Task<List<SessionRequirementProgress>> EnsureProgressAsync(KycSession session, WorkflowRuntime runtime, CancellationToken ct)
    {
        var existing = await sessions.GetProgressAsync(session.Id, ct);
        var have = existing.Select(r => (r.RequirementKey, r.SideKey)).ToHashSet();
        var missing = NewProgressRows(session.Id, runtime.Snapshot).Where(r => !have.Contains((r.RequirementKey, r.SideKey))).ToList();
        if (missing.Count == 0) return existing;

        sessions.AddProgress(missing);
        if (existing.Count == 0)
        {
            runtime.RecordActivity(KycEventType.REQUIREMENT_PROGRESS_INITIALIZED, $"Requirement progress initialised ({missing.Count} sides)",
                new { sides = missing.Count });
            PersistEvents(session, runtime);
        }
        try
        {
            await sessions.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException)
        {
            // Another request initialised the same session first: drop our duplicates and use the winner's rows.
            sessions.DiscardProgress(missing);
            var reread = await sessions.GetProgressAsync(session.Id, ct);
            if (reread.Count <= existing.Count) throw;
            logger.LogInformation("Requirement progress for {Reference} was initialised concurrently", session.Reference);
            return reread;
        }
        return await sessions.GetProgressAsync(session.Id, ct);
    }

    // rules, audit and OCR coupling

    private static List<SideProgress> ToSideProgress(IEnumerable<SessionRequirementProgress> rows) =>
        rows.Select(r => new SideProgress(r.RequirementKey, r.SideKey, r.Status, r.AttemptsUsed)).ToList();

    private async Task RejectAsync(KycSession session, WorkflowRuntime runtime, string code, string message, string? key, string? side, CancellationToken ct,
        KycEventType eventType = KycEventType.REQUIREMENT_CAPTURE_REJECTED)
    {
        await RecordRejectionAsync(session, runtime, code, key, side, ct, eventType);
        throw new WorkflowViolationException(code, message);
    }

    private async Task RecordRejectionAsync(KycSession session, WorkflowRuntime runtime, string code, string? key, string? side, CancellationToken ct,
        KycEventType eventType = KycEventType.REQUIREMENT_CAPTURE_REJECTED)
    {
        runtime.RecordActivity(eventType, $"{(eventType == KycEventType.REQUIREMENT_SKIP_REJECTED ? "Skip" : "Capture")} rejected ({code})", new { code, requirementKey = key, sideKey = side });
        try
        {
            PersistEvents(session, runtime);
            await sessions.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("A capture rejection could not be audited ({ExceptionType})", ex.GetType().Name);
        }
    }

    private static void AuditTransitions(WorkflowRuntime runtime, RequirementSnapshot requirement, string sideKey,
        SessionRequirementProgress row, RequirementEvaluation before, RequirementEvaluation after)
    {
        var was = before.Items.Single(i => i.Requirement.Key == requirement.Key).State;
        var now = after.Items.Single(i => i.Requirement.Key == requirement.Key).State;
        if (row.AttemptsUsed >= requirement.MaxAttempts)
            runtime.RecordActivity(KycEventType.REQUIREMENT_ATTEMPTS_EXHAUSTED, $"{requirement.Key} / {sideKey}: no attempts left",
                new { requirementKey = requirement.Key, sideKey, maxAttempts = requirement.MaxAttempts });
        if (was != RequirementState.COMPLETE && now == RequirementState.COMPLETE)
        {
            runtime.RecordActivity(KycEventType.REQUIREMENT_COMPLETED, $"{requirement.Key} completed", new { requirementKey = requirement.Key });
            if (requirement.AlternativeGroup is not null)
                runtime.RecordActivity(KycEventType.REQUIREMENT_ALTERNATIVE_SATISFIED,
                    $"Alternative group {requirement.AlternativeGroup} satisfied by {requirement.Key}",
                    new { group = requirement.AlternativeGroup, requirementKey = requirement.Key });
        }
    }

    /// <summary>
    /// The existing verification stations read "the current DOCUMENT_FRONT / DOCUMENT_BACK" (OCR is unchanged until stage 5).
    /// For a requirements session that is resolved deterministically to the first completed requirement in display order:
    /// its first side is the front, its second side the back. Other requirements' evidence is stored and associated but not processed.
    /// </summary>
    private async Task<CapturedEvidence?> GetProcessingEvidenceAsync(KycSession session, WorkflowRuntime runtime, EvidenceType type, CancellationToken ct)
    {
        if (!runtime.UsesRequirements || type == EvidenceType.SELFIE)
            return await sessions.GetCurrentEvidenceAsync(session.Id, type, ct);
        var rows = await sessions.GetProgressAsync(session.Id, ct);
        var primary = PrimaryRequirement(runtime.Snapshot, rows);
        var side = primary?.Sides.OrderBy(s => s.Sequence).ElementAtOrDefault(type == EvidenceType.DOCUMENT_FRONT ? 0 : 1);
        if (primary is null || side is null) return null;
        if (runtime.Snapshot.IsRouted)
            return (await Identification.EffectiveRoute.LoadAsync(db, session.Id, primary.Key, ct)).HeldPages.GetValueOrDefault(side.SideKey);
        return await sessions.GetCurrentRequirementEvidenceAsync(session.Id, primary.Key, side.SideKey, ct);
    }

    private static RequirementSnapshot? PrimaryRequirement(WorkflowSnapshot snapshot, IEnumerable<SessionRequirementProgress> rows) =>
        RequirementEngine.Evaluate(snapshot, ToSideProgress(rows)).Items
            .Where(i => i.State == RequirementState.COMPLETE).Select(i => i.Requirement).FirstOrDefault();

    /// <summary>
    /// After the automatic stations ran: if verification failed and scheduled a retry, the requirement the existing OCR path read
    /// goes back to NEEDS_RECAPTURE. If nothing can be recaptured any more, the session fails visibly rather than hanging.
    /// </summary>
    private static bool ReconcileAfterProcessing(WorkflowRuntime runtime, List<SessionRequirementProgress> rows, IReadOnlyList<RequirementOutcome> outcomes)
    {
        var failing = outcomes.Where(o => o.Kind is RequirementOutcomeKind.RECAPTURE or RequirementOutcomeKind.FAILED).ToDictionary(o => o.Key);
        HoldUnread(runtime, rows, outcomes);
        if (!runtime.DocumentCaptureOpen)
        {
            // The verification station ran out of retries and sent the case to review: say which documents are unverified.
            if (failing.Count > 0 && runtime[StationKey.DOCUMENT_VERIFICATION].Status == StationStatus.MANUAL_REVIEW)
                HoldUnverified(runtime, rows, failing.Keys.ToList(), "VERIFICATION_RETRIES_EXHAUSTED");
            return false;
        }
        if (failing.Count > 0)
        {
            // Only the requirements whose own verification failed go back; the others keep their completed, analysed state.
            foreach (var r in rows.Where(r => failing.ContainsKey(r.RequirementKey) && RequirementEngine.IsDone(r.Status)))
            {
                r.Status = RequirementSideStatus.NEEDS_RECAPTURE;
                r.LastReasonCode = failing[r.RequirementKey].Codes.FirstOrDefault() ?? "VERIFICATION_FAILED";
            }
        }
        else
        {
            // No per-requirement outcome (older path): the requirement the verification read goes back.
            var primary = PrimaryRequirement(runtime.Snapshot, rows);
            if (primary is not null)
                foreach (var r in rows.Where(r => r.RequirementKey == primary.Key && RequirementEngine.IsDone(r.Status)))
                {
                    r.Status = RequirementSideStatus.NEEDS_RECAPTURE;
                    r.LastReasonCode = "VERIFICATION_FAILED";
                }
        }
        var evaluation = RequirementEngine.Evaluate(runtime.Snapshot, ToSideProgress(rows));
        var exhausted = evaluation.Items.Where(i => i.State == RequirementState.FAILED).ToList();
        if (exhausted.Count > 0)
        {
            // While another accepted document can still be captured the applicant is asked for it; otherwise a person decides.
            var noAlternative = exhausted.Where(i => i.Requirement.AlternativeGroup is null || !evaluation.Items.Any(o => o != i
                && o.Requirement.AlternativeGroup == i.Requirement.AlternativeGroup
                && o.State is RequirementState.NOT_STARTED or RequirementState.IN_PROGRESS or RequirementState.NEEDS_RECAPTURE or RequirementState.COMPLETE))
                .Select(i => i.Requirement.Key).ToList();
            if (noAlternative.Count > 0)
            {
                HoldUnverified(runtime, rows, noAlternative, "ATTEMPTS_EXHAUSTED");
                evaluation = RequirementEngine.Evaluate(runtime.Snapshot, ToSideProgress(rows));
            }
            if (failing.Keys.Any(k => exhausted.Any(i => i.Requirement.Key == k)))
                runtime.RequireManualReview("A document used up its attempts and is unverified");
        }
        // Everything left is resolved: verify what remains.
        if (evaluation.Settled) return failing.Count > 0;
        if ((evaluation.Next ?? evaluation.NextOptional) is null)
        {
            HoldUnverified(runtime, rows, NotComplete(runtime, rows), "NO_CAPTURE_LEFT");
            return true;
        }
        return false;
    }

    private static List<string> NotComplete(WorkflowRuntime runtime, List<SessionRequirementProgress> rows) =>
        RequirementEngine.Evaluate(runtime.Snapshot, ToSideProgress(rows)).Items
            .Where(i => i.State is not (RequirementState.COMPLETE or RequirementState.NOT_NEEDED or RequirementState.SKIPPED or RequirementState.UNVERIFIED))
            .Select(i => i.Requirement.Key).ToList();

    /// <summary>
    /// A document the service could not read is marked as held for a person, like any other unverified one. That keeps the rules
    /// which depend on it: an unread driving licence has no established expiry date and cannot be approved.
    /// </summary>
    private static void HoldUnread(WorkflowRuntime runtime, List<SessionRequirementProgress> rows, IReadOnlyList<RequirementOutcome> outcomes)
    {
        var unread = outcomes.Where(o => o.Codes.Contains(RequirementDocumentVerifier.DocumentNotRead)).Select(o => o.Key).ToHashSet();
        if (unread.Count == 0) return;
        foreach (var r in rows.Where(r => unread.Contains(r.RequirementKey) && RequirementEngine.IsDone(r.Status)))
        {
            r.Status = RequirementSideStatus.MANUAL_REVIEW;
            r.LastReasonCode = RequirementDocumentVerifier.DocumentNotRead;
        }
        foreach (var key in unread)
            runtime.RecordActivity(KycEventType.DOCUMENT_UNVERIFIED, $"{key}: unverified, reading was not available",
                new { requirementKey = key, cause = RequirementDocumentVerifier.DocumentNotRead });
        if (!runtime.ManualReviewRequired) runtime.RequireManualReview("A document could not be read and is unverified");
    }

    /// <summary>Marks documents unverified, records why, and sends the whole case to a person. Evidence and attempt counts stay.</summary>
    private static void HoldUnverified(WorkflowRuntime runtime, List<SessionRequirementProgress> rows, IReadOnlyCollection<string> keys, string cause)
    {
        foreach (var key in keys)
        {
            var requirement = runtime.Snapshot.Requirements!.Single(r => r.Key == key);
            var sides = rows.Where(r => r.RequirementKey == key && requirement.Sides.Any(s => s.SideKey == r.SideKey
                && (s.IsRequired || r.CurrentEvidenceId != null))).ToList();
            if (sides.Count == 0) continue;
            var lastReason = sides.Select(r => r.LastReasonCode).FirstOrDefault(c => c is not null);
            foreach (var r in sides)
            {
                r.Status = RequirementSideStatus.MANUAL_REVIEW;
                r.LastReasonCode = "ATTEMPTS_EXHAUSTED";
            }
            runtime.RecordActivity(KycEventType.DOCUMENT_UNVERIFIED, $"{key}: unverified, no attempts left",
                new { requirementKey = key, cause, attemptsUsed = sides.Max(r => r.AttemptsUsed), maxAttempts = requirement.MaxAttempts, lastReason });
        }
        if (keys.Count > 0) runtime.RequireManualReview("A document used up its attempts and is unverified");
    }

    /// <summary>
    /// What the server knows about the processing of a requirement, derived only from stored data: the requirement's progress and its
    /// current analysis. An analysis counts only if it was made from exactly the evidence that is current now, so a result of an
    /// older capture can never be shown for a newer one.
    /// </summary>
    internal static (string Status, IReadOnlyList<string> Reasons) ProcessingStatusOf(WorkflowRuntime runtime, RequirementState state, RequirementSnapshot r,
        IReadOnlyDictionary<(string, string), SessionRequirementProgress> byKey, IReadOnlyCollection<DocumentOcrResult> analyses)
    {
        IReadOnlyList<string> none = [];
        switch (state)
        {
            case RequirementState.SKIPPED: return ("SKIPPED", none);
            case RequirementState.NOT_NEEDED: return ("NOT_NEEDED", none);
            case RequirementState.NOT_STARTED: return ("NOT_CAPTURED", none);
            case RequirementState.IN_PROGRESS: return ("CAPTURING", none);
            case RequirementState.UNVERIFIED:
                return ("MANUAL_REVIEW", r.Sides.Select(s => byKey.TryGetValue((r.Key, s.SideKey), out var row) ? row.LastReasonCode : null)
                    .OfType<string>().Distinct().ToList());
            case RequirementState.NEEDS_RECAPTURE:
            case RequirementState.FAILED:
            {
                var code = r.Sides.Select(s => byKey.TryGetValue((r.Key, s.SideKey), out var row) ? row.LastReasonCode : null).FirstOrDefault(c => c is not null);
                return (state == RequirementState.FAILED ? "FAILED" : "RECAPTURE_REQUIRED", code is null ? none : [code]);
            }
        }
        var sides = r.Sides.OrderBy(s => s.Sequence).ToList();
        Guid? front = byKey.TryGetValue((r.Key, sides[0].SideKey), out var f) ? f.CurrentEvidenceId : null;
        Guid? back = sides.Count > 1 && byKey.TryGetValue((r.Key, sides[1].SideKey), out var b) ? b.CurrentEvidenceId : null;
        var match = analyses.FirstOrDefault(a => a.RequirementKey == r.Key && a.FrontEvidenceId == front && a.BackEvidenceId == back);
        if (match?.RequirementOutcome is null)
            return (runtime.CurrentStation == StationKey.DOCUMENT_CAPTURE ? "CAPTURED" : "PROCESSING", none);
        var codes = match.OutcomeReasonsJson is null ? none : System.Text.Json.JsonSerializer.Deserialize<List<string>>(match.OutcomeReasonsJson) ?? [];
        return (match.RequirementOutcome switch
        {
            "PASSED" => "VALIDATED", "REVIEW" => "MANUAL_REVIEW", "RECAPTURE" => "RECAPTURE_REQUIRED", "FAILED" => "FAILED", _ => "PROCESSING",
        }, codes);
    }

    /// <summary>Reviewer asked for a new document capture: every side returns to NEEDS_RECAPTURE with a fresh attempt allowance.</summary>
    internal static void ResetProgressForReviewerRecapture(IEnumerable<SessionRequirementProgress> rows)
    {
        foreach (var r in rows)
        {
            r.Status = RequirementSideStatus.PENDING;
            r.AttemptsUsed = 0;
            r.CurrentEvidenceId = null;
            r.LastReasonCode = "REVIEWER_REQUESTED";
        }
    }

    internal static RequirementsOverviewDto BuildOverview(WorkflowRuntime runtime, IReadOnlyCollection<SessionRequirementProgress> rows,
        IReadOnlyCollection<DocumentOcrResult>? analyses = null)
    {
        var snapshot = runtime.Snapshot;
        var progress = ToSideProgress(rows);
        var evaluation = RequirementEngine.Evaluate(snapshot, progress);
        var open = runtime.DocumentCaptureOpen;
        var byKey = rows.ToDictionary(r => (r.RequirementKey, r.SideKey));
        var next = open ? evaluation.Next ?? evaluation.NextOptional : null;
        var nextIsOptional = open && evaluation.Next is null && evaluation.NextOptional is not null;

        var items = evaluation.Items.Select(i =>
        {
            var r = i.Requirement;
            var sides = r.Sides.OrderBy(s => s.Sequence).Select(s =>
            {
                byKey.TryGetValue((r.Key, s.SideKey), out var row);
                var status = row?.Status ?? RequirementSideStatus.PENDING;
                var used = row?.AttemptsUsed ?? 0;
                var decision = open ? RequirementEngine.CanCapture(snapshot, progress, r.Key, s.SideKey)
                    : CaptureDecision.Refuse("CAPTURE_NOT_OPEN", "Document capture is not open.");
                return new RequirementSideDto(s.SideKey, s.Label, s.Instruction, s.Sequence, s.IsRequired, status, used,
                    Math.Max(0, r.MaxAttempts - used), decision.Allowed,
                    RequirementEngine.IsCaptured(status) || status == RequirementSideStatus.NEEDS_RECAPTURE,
                    decision.Code, decision.Message, row?.CurrentEvidenceId, row?.LastReasonCode);
            }).ToList();
            return new RequirementItemDto(r.Key, r.Name, r.DocumentType, r.DisplayOrder, r.IsRequired, r.AlternativeGroup, r.Instructions,
                i.State.ToString(), r.RecaptureAllowed, r.MaxAttempts, next?.RequirementKey == r.Key, sides,
                open && !r.IsRequired && RequirementEngine.CanSkip(snapshot, progress, r.Key).Allowed,
                ProcessingStatusOf(runtime, i.State, r, byKey, analyses ?? []).Status,
                ProcessingStatusOf(runtime, i.State, r, byKey, analyses ?? []).Reasons);
        }).ToList();

        RequirementNextActionDto? nextDto = null;
        if (next is not null)
        {
            var item = evaluation.Items.Single(i => i.Requirement.Key == next.RequirementKey);
            var sideState = item.Sides.Single(s => s.SideKey == next.SideKey);
            nextDto = new(item.Requirement.Key, item.Requirement.Name, sideState.SideKey, sideState.Label,
                sideState.Status == RequirementSideStatus.NEEDS_RECAPTURE, nextIsOptional);
        }
        return new(true, open, evaluation.Satisfied, evaluation.Blocked, evaluation.PercentComplete, nextDto, items);
    }
}
