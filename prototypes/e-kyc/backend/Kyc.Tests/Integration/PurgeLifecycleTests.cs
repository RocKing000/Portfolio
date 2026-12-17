using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services;
using Kyc.API.Services.Storage;
using Kyc.API.Services.Workflow;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kyc.Tests.Integration;

/// <summary>Real encrypted file storage whose deletes can be made to fail. Synthetic files in a temporary folder only.</summary>
public sealed class FaultyStorage(IEvidenceStorage inner, StorageFaults faults) : IEvidenceStorage
{
    public Task<string> SaveAsync(Guid sessionId, EvidenceType type, byte[] content, string extension, CancellationToken ct = default) =>
        inner.SaveAsync(sessionId, type, content, extension, ct);
    public Task<byte[]> ReadAsync(string storageKey, CancellationToken ct = default) => inner.ReadAsync(storageKey, ct);
    public Task<bool> DeleteAsync(string storageKey, CancellationToken ct = default) =>
        faults.Fail(storageKey) ? throw new IOException("Injected delete failure") : inner.DeleteAsync(storageKey, ct);
    public Task<IReadOnlyList<string>> ListSessionKeysAsync(Guid sessionId, CancellationToken ct = default) => inner.ListSessionKeysAsync(sessionId, ct);
    public Task<bool> EnsureEncryptedAsync(string storageKey, CancellationToken ct = default) => inner.EnsureEncryptedAsync(storageKey, ct);
}

public sealed class StorageFaults
{
    /// <summary>Deletes of keys containing this text fail; null: nothing fails.</summary>
    public volatile string? FailDeletesContaining;
    public bool Fail(string key) => FailDeletesContaining is { } f && key.Contains(f, StringComparison.Ordinal);
}

public sealed class PurgeApiFactory : KycApiFactory
{
    protected override bool ExceptionsUnrestricted => true;

    public StorageFaults Faults { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IEvidenceStorage>();
            services.AddSingleton<IEvidenceStorage>(sp => new FaultyStorage(ActivatorUtilities.CreateInstance<FileEvidenceStorage>(sp), Faults));
        });
    }
}

/// <summary>
/// The final-decision purge through the real API, database and encrypted file storage: durable, idempotent, honest about
/// failure, and recoverable. The processing service is faked and every image, text and identifier is synthetic.
/// </summary>
public class PurgeLifecycleTests : IClassFixture<PurgeApiFactory>
{
    private readonly PurgeApiFactory factory;

    public PurgeLifecycleTests(PurgeApiFactory factory)
    {
        this.factory = factory;
        factory.Faults.FailDeletesContaining = null;
        var p = factory.Processing;
        p.Outcome = "SUCCESS";
        p.AnalyzeDocumentType = "PAN";
        p.AnalyzeAction = "PROCEED";
    }

    private async Task<T> WithDb<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    private async Task<T> WithService<TService, T>(Func<TService, Task<T>> f) where TService : notnull
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private Task<HttpClient> Admin() => factory.LoginAsync("admin", KycApiFactory.AdminPassword);

    private async Task<(Guid Id, HttpClient Applicant)> DocumentsCapturedAsync(string action)
    {
        factory.Processing.AnalyzeAction = action;
        ApiHelpers.Use("PASSPORT_ID"); // two pages and an encrypted identifier; an Aadhaar number is never kept (decision D3)
        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).EnsureSuccessStatusCode();
        return (state.Id, client);
    }

    private async Task<(Guid Id, HttpClient Applicant)> PendingReviewAsync()
    {
        var s = await DocumentsCapturedAsync("MANUAL_REVIEW");
        (await s.Applicant.CaptureAsync(s.Id, EvidenceType.SELFIE)).EnsureSuccessStatusCode();
        return s;
    }

    private Task<HttpResponseMessage> DecideAsync(HttpClient staff, Guid id, ReviewAction action = ReviewAction.APPROVE) =>
        action == ReviewAction.APPROVE ? factory.ApproveByExceptionAsync(staff, id) : staff.RejectAsync(id);

    private Task<(int Records, int Files, int UnmaskedText, int MaskedText, int Identifiers)> LeftAsync(Guid id) => WithDb(async db => (
        await db.CapturedEvidence.CountAsync(e => e.KycSessionId == id && e.DeletedAt == null),
        FileCount(id),
        await db.DocumentOcrTexts.CountAsync(t => t.KycSessionId == id && t.UnmaskedCiphertext != null),
        await db.DocumentOcrTexts.CountAsync(t => t.KycSessionId == id),
        await db.RestrictedIdentifiers.CountAsync(x => x.KycSessionId == id)));

    private int FileCount(Guid id) => new[] { "documents", "selfies" }
        .Select(f => Path.Combine(factory.StoragePath, f, id.ToString("N")))
        .Where(Directory.Exists).Sum(d => Directory.GetFiles(d, "*", SearchOption.AllDirectories).Length);

    private Task<CasePurge?> PurgeAsync(Guid id) => WithDb(db => db.CasePurges.AsNoTracking().SingleOrDefaultAsync(p => p.KycSessionId == id));

    private Task<int> AuditCountAsync(string action, Guid id) =>
        WithDb(db => db.AdminAuditLogs.CountAsync(a => a.Action == action && a.EntityId == id.ToString()));

    /// <summary>Lets the retry back-off or the verification delay "elapse".</summary>
    private Task<int> MakeDueAsync(Guid id) => WithDb(db => db.CasePurges.Where(p => p.KycSessionId == id)
        .ExecuteUpdateAsync(u => u.SetProperty(p => p.NextAttemptAt, DateTimeOffset.UtcNow.AddSeconds(-1))));

    private Task<bool> RunWorkerAsync() => WithService<CasePurgeService, bool>(async s => { await s.RunDueAsync(default); return true; });

    // what is and is not a final decision

    [Theory]
    [InlineData(VerificationOutcome.REVIEW_APPROVED, true)]
    [InlineData(VerificationOutcome.REVIEW_REJECTED, true)]
    [InlineData(VerificationOutcome.DEMO_PASSED, true)]
    [InlineData(VerificationOutcome.DEMO_FAILED, false)]
    [InlineData(VerificationOutcome.PENDING, false)]
    [InlineData(VerificationOutcome.MANUAL_REVIEW, false)]
    [InlineData(VerificationOutcome.CANCELLED, false)]
    [InlineData(VerificationOutcome.EXPIRED, false)]
    public void Only_terminal_decisions_require_a_purge(VerificationOutcome outcome, bool final) =>
        Assert.Equal(final, FinalDecision.IsFinal(outcome));

    [Theory]
    [InlineData(ReviewAction.APPROVE, VerificationOutcome.REVIEW_APPROVED)]
    [InlineData(ReviewAction.REJECT, VerificationOutcome.REVIEW_REJECTED)]
    public async Task A_reviewer_decision_purges_and_records_completion(ReviewAction action, VerificationOutcome outcome)
    {
        var (id, _) = await PendingReviewAsync();
        Assert.Null(await PurgeAsync(id)); // manual review: nothing required, nothing deleted
        Assert.Equal((3, 3, 1, 1, 1), await LeftAsync(id));

        var admin = await Admin();
        (await DecideAsync(admin, id, action)).EnsureSuccessStatusCode();

        Assert.Equal((0, 0, 0, 0, 0), await LeftAsync(id));
        var purge = (await PurgeAsync(id))!;
        Assert.Equal((outcome, CasePurgeStatus.COMPLETED, 1, 3), (purge.Trigger, purge.Status, purge.Attempts, purge.ImagesDeleted));
        Assert.True(purge.ValuesDeleted > 2); // the identifier, the unmasked text and, by decision D1, the other personal values
        Assert.Equal(1, await AuditCountAsync("PURGE_REQUIRED", id));
        Assert.Equal(1, await AuditCountAsync("PURGE_COMPLETED", id));
        var detail = await (await admin.GetAsync($"/api/admin/sessions/{id}")).ReadAsync<AdminSessionDetailDto>();
        Assert.Equal("COMPLETED", detail.Purge!.Status);
    }

    [Fact]
    public async Task The_admin_view_warns_only_when_a_decided_case_could_not_be_purged()
    {
        var (id, _) = await PendingReviewAsync();
        var admin = await Admin();
        async Task<AdminSessionDetailDto> Detail() => await (await admin.GetAsync($"/api/admin/sessions/{id}")).ReadAsync<AdminSessionDetailDto>();

        Assert.Equal(new RawImageStatusDto("IN_USE", false, 3), (await Detail()).RawImages);

        factory.Faults.FailDeletesContaining = id.ToString("N");
        (await DecideAsync(admin, id)).EnsureSuccessStatusCode();
        Assert.Equal(new RawImageStatusDto("PURGE_FAILED", true, 3), (await Detail()).RawImages);
        var dashboard = await (await admin.GetAsync("/api/admin/dashboard")).ReadAsync<DashboardDto>();
        Assert.True(dashboard.PurgeFailed >= 1);

        factory.Faults.FailDeletesContaining = null;
        await MakeDueAsync(id);
        await RunWorkerAsync();
        Assert.Equal(new RawImageStatusDto("PURGED", false, 0), (await Detail()).RawImages);
    }

    [Fact]
    public async Task An_intermediate_pass_deletes_nothing()
    {
        var (id, _) = await DocumentsCapturedAsync("PROCEED"); // document stations passed; the selfie is still outstanding
        Assert.Null(await PurgeAsync(id));
        await RunWorkerAsync();
        Assert.Equal((2, 2, 1, 1, 1), await LeftAsync(id));
    }

    [Fact]
    public async Task A_recapture_request_keeps_the_earlier_attempts()
    {
        var (id, applicant) = await PendingReviewAsync();
        var admin = await Admin();
        (await admin.PostAsJsonAsync($"/api/reviews/{id}/actions", new
        {
            action = "REQUEST_INFO", comment = "Selfie unclear", recaptureTarget = "SELFIE", applicantMessage = "Please take your selfie again",
        })).EnsureSuccessStatusCode();
        await RunWorkerAsync();
        Assert.Null(await PurgeAsync(id));
        Assert.True(await LeftAsync(id) is { Records: 3, Files: 3 });

        factory.Processing.AnalyzeAction = "MANUAL_REVIEW";
        var again = await applicant.CaptureAsync(id, EvidenceType.SELFIE);
        again.EnsureSuccessStatusCode();
        var state = await again.ReadAsync<SessionStateDto>();
        if (state.Status == SessionStatus.MANUAL_REVIEW)
        {
            Assert.Null(await PurgeAsync(id));
            Assert.True(await LeftAsync(id) is { Records: 4, Files: 4 });
        }
    }

    // failure, retry, recovery

    [Fact]
    public async Task A_failed_image_delete_is_reported_incomplete_and_succeeds_on_retry()
    {
        var (id, _) = await PendingReviewAsync();
        factory.Faults.FailDeletesContaining = "selfie_";
        (await DecideAsync(await Admin(), id)).EnsureSuccessStatusCode(); // the decision stands

        // Everything else is destroyed; the one file that could not be is reported, not claimed as deleted.
        Assert.Equal((1, 1, 0, 0, 0), await LeftAsync(id));
        var purge = (await PurgeAsync(id))!;
        Assert.Equal(CasePurgeStatus.INCOMPLETE, purge.Status);
        Assert.Contains("IMAGE_DELETE_FAILED", purge.LastFailure);
        Assert.Null(purge.CompletedAt);
        Assert.True(purge.NextAttemptAt > DateTimeOffset.UtcNow);
        Assert.Equal(0, await AuditCountAsync("PURGE_COMPLETED", id));
        Assert.Equal(1, await AuditCountAsync("PURGE_INCOMPLETE", id));

        factory.Faults.FailDeletesContaining = null;
        await RunWorkerAsync(); // not due yet: back-off is respected
        Assert.Equal(1, (await PurgeAsync(id))!.Attempts);
        await MakeDueAsync(id);
        await RunWorkerAsync();

        Assert.Equal((0, 0, 0, 0, 0), await LeftAsync(id));
        purge = (await PurgeAsync(id))!;
        Assert.Equal((CasePurgeStatus.COMPLETED, 2, 3, (string?)null), (purge.Status, purge.Attempts, purge.ImagesDeleted, purge.LastFailure));
        Assert.Equal(1, await AuditCountAsync("PURGE_COMPLETED", id));
    }

    [Fact]
    public async Task Repeated_failures_keep_retrying_with_backoff_without_changing_the_case()
    {
        var (id, _) = await PendingReviewAsync();
        factory.Faults.FailDeletesContaining = "_"; // every image
        (await DecideAsync(await Admin(), id, ReviewAction.REJECT)).EnsureSuccessStatusCode();
        var session = await WithDb(db => db.KycSessions.AsNoTracking().SingleAsync(s => s.Id == id));

        var delays = new List<TimeSpan>();
        for (var i = 0; i < 4; i++)
        {
            var row = (await PurgeAsync(id))!;
            Assert.Equal(CasePurgeStatus.INCOMPLETE, row.Status);
            delays.Add(row.NextAttemptAt!.Value - row.LastAttemptAt!.Value);
            await MakeDueAsync(id);
            await RunWorkerAsync();
        }
        Assert.Equal(delays.OrderBy(d => d), delays);
        Assert.True(delays[^1] > delays[0]);
        Assert.Equal(5, (await PurgeAsync(id))!.Attempts);
        Assert.Equal(TimeSpan.FromHours(1), CasePurgeService.RetryDelay(1000));
        Assert.Equal(1, await AuditCountAsync("PURGE_INCOMPLETE", id)); // identical retries are not re-audited
        Assert.Equal((3, 3, 0, 0, 0), await LeftAsync(id)); // text and identifiers did not wait for the files

        var after = await WithDb(db => db.KycSessions.AsNoTracking().SingleAsync(s => s.Id == id));
        Assert.Equal((session.Status, session.Outcome, session.ReviewStatus), (after.Status, after.Outcome, after.ReviewStatus));
        Assert.Equal(1, await WithDb(db => db.ReviewRecords.CountAsync(r => r.KycSessionId == id)));

        factory.Faults.FailDeletesContaining = null;
        await MakeDueAsync(id);
        await RunWorkerAsync();
        Assert.Equal(CasePurgeStatus.COMPLETED, (await PurgeAsync(id))!.Status);
        Assert.Equal((0, 0, 0, 0, 0), await LeftAsync(id));
    }

    [Fact]
    public async Task A_failed_text_and_identifier_delete_is_retried_independently_of_the_images()
    {
        var (id, _) = await PendingReviewAsync();
        // A real database failure on the identifier delete, for this session only.
        var trigger = $"TR_FailPurge_{id:N}";
#pragma warning disable EF1002 // identifiers built from a Guid inside a test database
        await WithDb(db => db.Database.ExecuteSqlRawAsync(
            $"CREATE TRIGGER {trigger} ON RestrictedIdentifiers AFTER DELETE AS IF EXISTS (SELECT 1 FROM deleted WHERE KycSessionId = '{id}') THROW 50000, 'injected', 1;"));
        try
        {
            (await DecideAsync(await Admin(), id)).EnsureSuccessStatusCode();
            var purge = (await PurgeAsync(id))!;
            Assert.Equal(CasePurgeStatus.INCOMPLETE, purge.Status);
            Assert.Contains("TEXT_PURGE_FAILED", purge.LastFailure);
            Assert.Contains("PROTECTED_VALUES_REMAIN", purge.LastFailure);
            Assert.Equal((0, 0, 0, 0, 1), await LeftAsync(id)); // minimisation still removed the text
        }
        finally
        {
            await WithDb(db => db.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
        }
#pragma warning restore EF1002
        await MakeDueAsync(id);
        await RunWorkerAsync();
        Assert.Equal((0, 0, 0, 0, 0), await LeftAsync(id));
        Assert.Equal(CasePurgeStatus.COMPLETED, (await PurgeAsync(id))!.Status);
    }

    [Fact]
    public async Task A_purge_interrupted_by_a_restart_is_finished_by_the_new_process()
    {
        var (id, _) = await PendingReviewAsync();
        factory.Faults.FailDeletesContaining = "_";
        (await DecideAsync(await Admin(), id)).EnsureSuccessStatusCode();
        factory.Faults.FailDeletesContaining = null;
        // As left by a process that claimed the record and died: attempted, not finished, lease run out.
        await MakeDueAsync(id);
        Assert.True(await LeftAsync(id) is { Records: 3, Files: 3 });

        // A second host over the same database and storage, with the worker on, as after a restart. Nothing is triggered by hand.
        await using var restarted = factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) =>
            c.AddInMemoryCollection(new Dictionary<string, string?> { ["Retention:PurgeWorkerEnabled"] = "true" })));
        _ = restarted.CreateClient();
        for (var i = 0; i < 100 && (await PurgeAsync(id))!.Status != CasePurgeStatus.COMPLETED; i++) await Task.Delay(100);

        Assert.Equal(CasePurgeStatus.COMPLETED, (await PurgeAsync(id))!.Status);
        Assert.Equal((0, 0, 0, 0, 0), await LeftAsync(id));
    }

    [Fact]
    public async Task Duplicate_and_concurrent_purge_requests_delete_once()
    {
        var (id, _) = await PendingReviewAsync();
        var admin = await Admin();
        var approver = await factory.ApproverAsync();
        (await factory.RequestExceptionAsync(admin, id)).EnsureSuccessStatusCode();
        var refs = await factory.CurrentEvidenceAsync(id);
        var decisions = await Task.WhenAll(approver.ReviewAsync(id, ReviewAction.APPROVE_EXCEPTION, evidence: refs),
            DecideAsync(admin, id, ReviewAction.REJECT));
        Assert.Single(decisions, r => r.IsSuccessStatusCode);
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => WithService<CasePurgeService, bool>(async s =>
        {
            await s.ExecuteAsync(id, SystemActors.Retention, default);
            return true;
        })));

        Assert.Equal(1, await WithDb(db => db.CasePurges.CountAsync(p => p.KycSessionId == id)));
        Assert.Equal(1, (await PurgeAsync(id))!.Attempts);
        Assert.Equal(1, await AuditCountAsync("PURGE_REQUIRED", id));
        Assert.Equal(1, await AuditCountAsync("PURGE_COMPLETED", id));
        Assert.Equal(1, await WithDb(db => db.KycSessionEvents.CountAsync(e => e.KycSessionId == id && e.EventType == KycEventType.EVIDENCE_DELETED)));
    }

    [Fact]
    public async Task Nothing_can_recreate_evidence_after_the_final_decision()
    {
        var (id, applicant) = await PendingReviewAsync();
        (await DecideAsync(await Admin(), id)).EnsureSuccessStatusCode();

        // A late upload or recapture through the API.
        Assert.Equal(HttpStatusCode.Conflict, (await applicant.CaptureAsync(id, EvidenceType.SELFIE)).StatusCode);
        Assert.Equal(0, FileCount(id));

        // A slow writer that got past the workflow checks is refused by the database layer.
        var refused = await Assert.ThrowsAsync<WorkflowViolationException>(() => WithDb(async db =>
        {
            db.CapturedEvidence.Add(new CapturedEvidence
            {
                Id = Guid.NewGuid(), KycSessionId = id, EvidenceType = EvidenceType.SELFIE, StorageKey = $"selfies/{id:N}/late.enc",
                ContentType = "image/jpeg", SizeBytes = 1, Sha256 = new string('0', 64), Attempt = 9, CapturedAt = DateTimeOffset.UtcNow,
            });
            return await db.SaveChangesAsync();
        }));
        Assert.Equal("CASE_FINALISED", refused.Code);

        // A file left behind without a record (written by a request in flight during the decision) is removed by the later check.
        await WithService<IEvidenceStorage, string>(s => s.SaveAsync(id, EvidenceType.SELFIE, ApiHelpers.Jpeg(), "jpg"));
        Assert.Equal(1, FileCount(id));
        await MakeDueAsync(id);
        await RunWorkerAsync();
        Assert.Equal(0, FileCount(id));
        var purge = (await PurgeAsync(id))!;
        Assert.NotNull(purge.VerifiedAt);
        Assert.Null(purge.NextAttemptAt);
        Assert.Equal(1, await AuditCountAsync("PURGE_LATE_MATERIAL_REMOVED", id));
    }

    [Fact]
    public async Task Evidence_that_is_already_missing_does_not_block_completion()
    {
        var (id, _) = await PendingReviewAsync();
        foreach (var f in new[] { "documents", "selfies" }) Directory.Delete(Path.Combine(factory.StoragePath, f, id.ToString("N")), true);
        (await DecideAsync(await Admin(), id)).EnsureSuccessStatusCode();
        Assert.Equal(CasePurgeStatus.COMPLETED, (await PurgeAsync(id))!.Status);
        Assert.Equal((0, 0, 0, 0, 0), await LeftAsync(id));
    }

    [Fact]
    public async Task The_audit_trail_survives_the_purge_and_holds_no_content()
    {
        var logStart = factory.Logs.Lines.Count;
        var (id, _) = await PendingReviewAsync();
        var before = await WithDb(db => db.AdminAuditLogs.CountAsync(a => a.NewValue!.Contains(id.ToString())));
        var admin = await Admin();
        (await DecideAsync(admin, id)).EnsureSuccessStatusCode();

        var audit = await WithDb(db => db.AdminAuditLogs.AsNoTracking()
            .Where(a => a.EntityId == id.ToString() || a.NewValue!.Contains(id.ToString())).ToListAsync());
        Assert.True(audit.Count > before);
        foreach (var action in new[] { "REVIEW_REQUEST_EXCEPTION", "REVIEW_APPROVE_EXCEPTION", "PURGE_REQUIRED", "EVIDENCE_PURGED", "OCR_TEXT_PURGED", "IDENTIFIER_PURGED", "PURGE_COMPLETED" })
            Assert.Contains(audit, a => a.Action == action);
        var everything = string.Join("\n", audit.Select(a => a.PreviousValue + a.NewValue)) + string.Join("\n", factory.Logs.Lines.Skip(logStart));
        Assert.DoesNotContain(FakeProcessingClient.FullIdentifiers["PAN"], everything);
    }

    // masked text: removed by a final decision (D1); the configurable period covers finished cases that had none

    [Fact]
    public async Task Masked_text_goes_with_a_final_decision_and_otherwise_stays_unless_a_period_is_configured()
    {
        Assert.Null(new RetentionOptions().MaskedTextRetentionDays);
        var (decided, _) = await PendingReviewAsync();
        (await DecideAsync(await Admin(), decided)).EnsureSuccessStatusCode();
        Assert.Equal(0, (await LeftAsync(decided)).MaskedText);

        // Cancelled is finished but is no decision, so D1 does not reach it.
        var (id, _) = await DocumentsCapturedAsync("PROCEED");
        await WithDb(db => db.KycSessions.Where(s => s.Id == id).ExecuteUpdateAsync(u => u
            .SetProperty(s => s.Status, SessionStatus.CANCELLED).SetProperty(s => s.CompletedAt, DateTimeOffset.UtcNow)));

        async Task SweepAsync(int? days)
        {
            using var scope = factory.Services.CreateScope();
            var sp = scope.ServiceProvider;
            await RetentionJobs.Create(sp, new RetentionOptions { MaskedTextRetentionDays = days }, new FakeClock(DateTimeOffset.UtcNow.AddDays(400))).RunOnceAsync(default);
        }

        await SweepAsync(null);
        Assert.Equal(1, (await LeftAsync(id)).MaskedText);
        await SweepAsync(500);
        Assert.Equal(1, (await LeftAsync(id)).MaskedText);
        await SweepAsync(90);
        Assert.Equal(0, (await LeftAsync(id)).MaskedText);
        Assert.Equal(1, await WithDb(db => db.AdminAuditLogs.CountAsync(a => a.Action == "OCR_MASKED_TEXT_PURGED" && a.NewValue!.Contains(id.ToString()))));
        Assert.True(await WithDb(db => db.DocumentOcrResults.AnyAsync(r => r.KycSessionId == id))); // structured results stay
    }
}
