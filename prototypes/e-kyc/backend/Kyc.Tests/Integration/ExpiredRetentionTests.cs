using System.Net;
using System.Net.Http.Json;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>
/// Retention of expired sessions through the real database and encrypted file storage: 30 days after expiry, holds, missing and
/// failing files, retries, and what stays on record. Time is a test clock; every image is synthetic.
/// </summary>
public class ExpiredRetentionTests : IClassFixture<PurgeApiFactory>
{
    private readonly PurgeApiFactory factory;

    public ExpiredRetentionTests(PurgeApiFactory factory)
    {
        this.factory = factory;
        factory.Faults.FailDeletesContaining = null;
        factory.Processing.Outcome = "SUCCESS";
        factory.Processing.AnalyzeDocumentType = "PAN";
        factory.Processing.AnalyzeAction = "PROCEED";
    }

    private async Task<T> WithDb<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    private async Task<(Guid Id, HttpClient Applicant)> WithImagesAsync()
    {
        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).EnsureSuccessStatusCode();
        return (state.Id, client);
    }

    /// <summary>A session with two images, expired the way the expiry job does it.</summary>
    private async Task<(Guid Id, DateTimeOffset ExpiredAt)> ExpiredAsync()
    {
        var (id, _) = await WithImagesAsync();
        using (var scope = factory.Services.CreateScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<IKycSessionService>().ExpireAsync(id, "test", default));
        return (id, await WithDb(async db => (await db.KycSessions.SingleAsync(s => s.Id == id)).CompletedAt!.Value));
    }

    private async Task SweepAsync(DateTimeOffset at)
    {
        using var scope = factory.Services.CreateScope();
        await RetentionJobs.Create(scope.ServiceProvider, new RetentionOptions(), new FakeClock(at)).RunOnceAsync(default);
    }

    private Task<ExpiredEvidencePurge> RecordAsync(Guid id) => WithDb(db => db.ExpiredEvidencePurges.AsNoTracking().SingleAsync(p => p.KycSessionId == id));
    private Task<int> LiveAsync(Guid id) => WithDb(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == id && e.DeletedAt == null));
    private Task<int> AuditAsync(string action, Guid id) => WithDb(db => db.AdminAuditLogs.CountAsync(a => a.Action == action && a.EntityId == id.ToString()));

    private string[] Files(Guid id) => new[] { "documents", "selfies" }
        .Select(f => Path.Combine(factory.StoragePath, f, id.ToString("N")))
        .Where(Directory.Exists).SelectMany(d => Directory.GetFiles(d, "*", SearchOption.AllDirectories)).ToArray();

    private Task<HttpClient> Admin() => factory.LoginAsync("admin", KycApiFactory.AdminPassword);

    [Fact]
    public async Task Images_are_deleted_30_days_after_expiry_not_a_moment_before_and_the_record_stays()
    {
        var (id, expiredAt) = await ExpiredAsync();
        // The schedule is on record from the moment of expiry.
        var scheduled = await RecordAsync(id);
        Assert.Equal((ExpiredPurgeStatus.SCHEDULED, expiredAt, expiredAt.AddDays(30)), (scheduled.Status, scheduled.ExpiredAt, scheduled.ScheduledFor));

        // A replaced image of an expired session is not on the 7-day rule either.
        await WithDb(db => db.CapturedEvidence.Where(e => e.KycSessionId == id && e.EvidenceType == EvidenceType.DOCUMENT_BACK)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.IsCurrent, false)));
        await SweepAsync(expiredAt.AddDays(8));
        await SweepAsync(expiredAt.AddDays(30).AddSeconds(-1));
        Assert.Equal((2, 2), (await LiveAsync(id), Files(id).Length));

        var at = expiredAt.AddDays(30).AddSeconds(1);
        await SweepAsync(at);

        Assert.Equal((0, 0), (await LiveAsync(id), Files(id).Length));
        var done = await RecordAsync(id);
        Assert.Equal((ExpiredPurgeStatus.COMPLETED, 2, 0, (string?)null), (done.Status, done.ImagesDeleted, done.FilesMissing, done.LastFailure));
        Assert.Equal(at, done.CompletedAt);
        var rows = await WithDb(db => db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == id).ToListAsync());
        Assert.All(rows, e =>
        {
            Assert.Equal((at, "system:retention"), (e.DeletedAt!.Value, e.DeletedBy));
            Assert.Contains("30 days", e.DeletionReason);
            Assert.NotEmpty(e.Sha256);
        });
        Assert.Equal(1, await AuditAsync("EXPIRED_PURGE_COMPLETED", id));
        Assert.Equal(2, await WithDb(db => db.AdminAuditLogs.CountAsync(a => a.Action == "EVIDENCE_PURGED" && a.NewValue!.Contains(id.ToString()))));

        var detail = await (await (await Admin()).GetAsync($"/api/admin/sessions/{id}")).ReadAsync<AdminSessionDetailDto>();
        Assert.Equal("PURGED", detail.RawImages!.State);
        Assert.Equal("COMPLETED", detail.ExpiredPurge!.Status);
    }

    [Fact]
    public async Task A_session_that_can_still_be_resumed_or_reviewed_is_never_purged_by_this_rule()
    {
        var (open, _) = await WithImagesAsync();
        factory.Processing.AnalyzeAction = "MANUAL_REVIEW";
        var (pending, applicant) = await WithImagesAsync();
        (await applicant.CaptureAsync(pending, EvidenceType.SELFIE)).EnsureSuccessStatusCode();

        await SweepAsync(DateTimeOffset.UtcNow.AddDays(400));

        Assert.Equal((2, 3), (await LiveAsync(open), await LiveAsync(pending)));
        Assert.False(await WithDb(db => db.ExpiredEvidencePurges.AnyAsync(p => p.KycSessionId == open || p.KycSessionId == pending)));
    }

    [Fact]
    public async Task A_session_that_expired_before_records_existed_is_recorded_and_keeps_the_full_period()
    {
        var (id, expiredAt) = await ExpiredAsync();
        await WithDb(db => db.ExpiredEvidencePurges.Where(p => p.KycSessionId == id).ExecuteDeleteAsync());

        await SweepAsync(expiredAt.AddDays(29));

        Assert.Equal(2, await LiveAsync(id));
        Assert.Equal(expiredAt.AddDays(30), (await RecordAsync(id)).ScheduledFor);
    }

    [Fact]
    public async Task A_retention_hold_suspends_deletion_until_an_administrator_lifts_it()
    {
        var (id, expiredAt) = await ExpiredAsync();
        var admin = await Admin();
        var staff = await factory.LoginAsync("operator", KycApiFactory.OperatorPassword);
        var url = $"/api/admin/sessions/{id}/retention-hold";
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.PostAsJsonAsync(url, new { reason = "Dispute open" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(url, new { reason = "no" })).StatusCode);
        (await admin.PostAsJsonAsync(url, new { reason = "Dispute open" })).EnsureSuccessStatusCode();

        await SweepAsync(expiredAt.AddDays(90));
        Assert.Equal(2, await LiveAsync(id));
        // Manual deletion is refused too.
        var manual = await admin.PostAsJsonAsync($"/api/admin/sessions/{id}/evidence/deletions", new { reason = "Tidying up" });
        Assert.Equal(HttpStatusCode.Conflict, manual.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.DeleteAsync(url)).StatusCode);

        (await admin.DeleteAsync(url)).EnsureSuccessStatusCode();
        await SweepAsync(expiredAt.AddDays(90));
        Assert.Equal(0, await LiveAsync(id));
        Assert.Equal(1, await AuditAsync("RETENTION_HOLD_PLACED", id));
        Assert.Equal(1, await AuditAsync("RETENTION_HOLD_LIFTED", id));
    }

    [Fact]
    public async Task A_hold_applies_to_expired_sessions_only()
    {
        var (id, _) = await WithImagesAsync();
        var r = await (await Admin()).PostAsJsonAsync($"/api/admin/sessions/{id}/retention-hold", new { reason = "Dispute open" });
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("HOLD_NOT_APPLICABLE", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_missing_file_is_an_exception_to_resolve_not_a_successful_deletion()
    {
        var (id, expiredAt) = await ExpiredAsync();
        File.Delete(Files(id)[0]);
        var due = expiredAt.AddDays(31);

        await SweepAsync(due);
        await SweepAsync(due.AddHours(5)); // retried; the identical failure is not audited again

        var record = await RecordAsync(id);
        Assert.Equal((ExpiredPurgeStatus.INCOMPLETE, 1, 1, "FILE_MISSING", 2),
            (record.Status, record.ImagesDeleted, record.FilesMissing, record.LastFailure, record.Attempts));
        Assert.Null(record.CompletedAt);
        Assert.Equal(1, await LiveAsync(id)); // the other one was deleted
        Assert.Equal(1, await AuditAsync("EXPIRED_PURGE_INCOMPLETE", id));
        var admin = await Admin();
        var exceptions = await (await admin.GetAsync("/api/admin/retention/exceptions")).ReadAsync<List<RetentionExceptionDto>>();
        Assert.Contains(exceptions, e => e.SessionId == id && e.Purge.FilesMissing == 1);
        var detail = await (await admin.GetAsync($"/api/admin/sessions/{id}")).ReadAsync<AdminSessionDetailDto>();
        Assert.Equal(new RawImageStatusDto("PURGE_FAILED", true, 1), detail.RawImages);

        // A person accounts for the file; the record closes and still says one was missing.
        (await admin.PostAsJsonAsync($"/api/admin/sessions/{id}/evidence/deletions", new { reason = "File confirmed absent" })).EnsureSuccessStatusCode();
        await SweepAsync(due.AddDays(1));
        var closed = await RecordAsync(id);
        Assert.Equal((ExpiredPurgeStatus.COMPLETED, 1, 1), (closed.Status, closed.ImagesDeleted, closed.FilesMissing));
    }

    [Fact]
    public async Task A_failed_deletion_stays_visible_and_is_retried_until_it_succeeds()
    {
        var (id, expiredAt) = await ExpiredAsync();
        var due = expiredAt.AddDays(31);
        factory.Faults.FailDeletesContaining = id.ToString("N");

        await SweepAsync(due);

        var failed = await RecordAsync(id);
        Assert.Equal((ExpiredPurgeStatus.INCOMPLETE, "IMAGE_DELETE_FAILED", 0), (failed.Status, failed.LastFailure, failed.ImagesDeleted));
        Assert.True(failed.NextAttemptAt > due);
        Assert.Equal((2, 2), (await LiveAsync(id), Files(id).Length));

        factory.Faults.FailDeletesContaining = null;
        await SweepAsync(due); // not due again yet
        Assert.Equal(2, await LiveAsync(id));
        await SweepAsync(due.AddHours(2));

        var done = await RecordAsync(id);
        Assert.Equal((ExpiredPurgeStatus.COMPLETED, 2, (string?)null), (done.Status, done.ImagesDeleted, done.LastFailure));
        Assert.Equal((0, 0), (await LiveAsync(id), Files(id).Length));
    }
}
