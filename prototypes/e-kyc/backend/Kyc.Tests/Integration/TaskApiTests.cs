using System.Net;
using System.Net.Http.Json;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>The task monitoring API, its authorisation, and the real coordinator running inside the application host.</summary>
public class TaskApiTests(TaskCoordinatorFactory factory) : IClassFixture<TaskCoordinatorFactory>
{
    private static async Task<(Guid SessionId, Guid EvidenceId, string StorageKey)> SessionWithEvidenceAsync(KycApiFactory f)
    {
        var (state, _, _) = await f.CompletedSessionAsync();
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var e = await db.CapturedEvidence.AsNoTracking().FirstAsync(x => x.KycSessionId == state.Id && x.EvidenceType == EvidenceType.DOCUMENT_FRONT);
        return (state.Id, e.Id, e.StorageKey);
    }

    private static async Task<TaskDto> WaitForAsync(HttpClient admin, Guid taskId, Func<TaskDto, bool> done, int seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        TaskDto? t = null;
        while (DateTime.UtcNow < deadline)
        {
            t = await (await admin.GetAsync($"/api/admin/tasks/{taskId}")).ReadAsync<TaskDto>();
            if (done(t)) return t;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Task did not reach the expected state; last status {t?.Status}.");
    }

    [Fact]
    public async Task Monitoring_endpoints_require_authentication_and_the_submit_endpoint_requires_administrator()
    {
        var f = factory;
        var anonymous = f.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/tasks/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/api/admin/tasks/{Guid.NewGuid()}")).StatusCode);

        var op = await f.LoginAsync("operator", KycApiFactory.OperatorPassword);
        Assert.Equal(HttpStatusCode.OK, (await op.GetAsync("/api/admin/tasks/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await op.GetAsync("/api/admin/tasks")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync("/api/admin/tasks/evidence-integrity", new { evidenceId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync($"/api/admin/tasks/{Guid.NewGuid()}/cancel", new { reason = "x" })).StatusCode);
    }

    [Fact]
    public async Task Applicant_session_token_cannot_reach_task_monitoring()
    {
        var f = factory;
        var (_, applicant) = await f.NewSessionAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await applicant.GetAsync("/api/admin/tasks/summary")).StatusCode);
    }

    [Fact]
    public async Task Unknown_task_and_unknown_evidence_return_not_found()
    {
        var f = factory;
        var admin = await f.LoginAsync("admin", KycApiFactory.AdminPassword);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/admin/tasks/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/admin/tasks/{Guid.NewGuid()}/attempts")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("/api/admin/tasks/evidence-integrity", new { evidenceId = Guid.NewGuid() })).StatusCode);
    }

    [Fact]
    public async Task Submitting_twice_returns_the_same_task_and_audits_once()
    {
        var f = factory;
        var admin = await f.LoginAsync("admin", KycApiFactory.AdminPassword);
        var (sessionId, evidenceId, _) = await SessionWithEvidenceAsync(f);

        var first = await admin.PostAsJsonAsync("/api/admin/tasks/evidence-integrity", new { evidenceId });
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var a = await first.ReadAsync<SubmitTaskResponse>();
        var second = await admin.PostAsJsonAsync("/api/admin/tasks/evidence-integrity", new { evidenceId });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var b = await second.ReadAsync<SubmitTaskResponse>();
        Assert.Equal(a.TaskId, b.TaskId);
        Assert.False(b.Created);

        var t = await (await admin.GetAsync($"/api/admin/tasks/{a.TaskId}")).ReadAsync<TaskDto>();
        Assert.Contains(t.Status, new[] { WorkTaskStatus.QUEUED, WorkTaskStatus.RUNNING, WorkTaskStatus.COMPLETED });
        Assert.Equal(sessionId, t.SessionId);

        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        Assert.Equal(1, await db.AdminAuditLogs.CountAsync(l => l.Action == "TASK_SUBMITTED" && l.EntityId == a.TaskId.ToString()));

        var bySession = await (await admin.GetAsync($"/api/admin/tasks/session/{sessionId}")).ReadAsync<List<TaskDto>>();
        Assert.Equal(a.TaskId, Assert.Single(bySession).Id);
    }

    [Fact]
    public async Task Coordinator_runs_the_proof_of_concept_task_to_completion_inside_the_application()
    {
        var f = factory;
        var admin = await f.LoginAsync("admin", KycApiFactory.AdminPassword);
        var (_, evidenceId, _) = await SessionWithEvidenceAsync(f);

        var submitted = await (await admin.PostAsJsonAsync("/api/admin/tasks/evidence-integrity", new { evidenceId })).ReadAsync<SubmitTaskResponse>();
        var t = await WaitForAsync(admin, submitted.TaskId, x => x.Status == WorkTaskStatus.COMPLETED);
        Assert.Equal("integrity:OK", t.ResultReference);
        Assert.False(t.ReviewRequired);
        Assert.Equal(1, t.AttemptNumber);

        var attempts = await (await admin.GetAsync($"/api/admin/tasks/{t.Id}/attempts")).ReadAsync<List<TaskAttemptDto>>();
        Assert.Equal("COMPLETED", Assert.Single(attempts).Outcome);
        var events = await (await admin.GetAsync($"/api/admin/tasks/{t.Id}/events")).ReadAsync<List<TaskEventDto>>();
        Assert.Equal(["SUBMITTED", "CLAIMED", "COMPLETED"], events.Select(e => e.EventType));

        var summary = await (await admin.GetAsync("/api/admin/tasks/summary")).ReadAsync<TaskSummaryDto>();
        Assert.True(summary.Completed >= 1);
        Assert.Contains(summary.Workers, w => w.Available);
        Assert.Contains(summary.ByType, x => x.TaskType == TaskTypes.EvidenceIntegrityCheck);

        // Applicant progress messages are produced by the outbox dispatcher without any worker or error detail.
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await db.TaskOutbox.AsNoTracking().AnyAsync(m => m.TaskId == t.Id && m.DispatchedAt == null) && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.False(await db.TaskOutbox.AsNoTracking().AnyAsync(m => m.TaskId == t.Id && m.DispatchedAt == null));
    }

    [Fact]
    public async Task Tampered_image_is_reported_for_review_not_retried()
    {
        var f = factory;
        var admin = await f.LoginAsync("admin", KycApiFactory.AdminPassword);
        var (_, evidenceId, key) = await SessionWithEvidenceAsync(f);
        var path = Path.Combine(f.StoragePath, key);
        var bytes = await File.ReadAllBytesAsync(path);
        bytes[^1] ^= 0xFF; // corrupt the ciphertext: the AES-GCM tag no longer verifies
        await File.WriteAllBytesAsync(path, bytes);

        var submitted = await (await admin.PostAsJsonAsync("/api/admin/tasks/evidence-integrity", new { evidenceId })).ReadAsync<SubmitTaskResponse>();
        var t = await WaitForAsync(admin, submitted.TaskId, x => x.Status == WorkTaskStatus.COMPLETED);
        Assert.Equal("integrity:UNAVAILABLE", t.ResultReference);
        Assert.True(t.ReviewRequired);
        Assert.Equal(1, t.AttemptNumber);
    }

    [Fact]
    public async Task Evidence_deleted_by_retention_is_reported_as_deleted()
    {
        var f = factory;
        var admin = await f.LoginAsync("admin", KycApiFactory.AdminPassword);
        var (_, evidenceId, _) = await SessionWithEvidenceAsync(f);
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
            var e = await db.CapturedEvidence.FirstAsync(x => x.Id == evidenceId);
            e.DeletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        var submitted = await (await admin.PostAsJsonAsync("/api/admin/tasks/evidence-integrity", new { evidenceId })).ReadAsync<SubmitTaskResponse>();
        var t = await WaitForAsync(admin, submitted.TaskId, x => x.Status == WorkTaskStatus.COMPLETED);
        Assert.Equal("integrity:DELETED", t.ResultReference);
        Assert.False(t.ReviewRequired);
    }

    [Fact]
    public async Task Task_responses_and_logs_contain_no_storage_keys_or_image_content()
    {
        var f = factory;
        var admin = await f.LoginAsync("admin", KycApiFactory.AdminPassword);
        var (_, evidenceId, key) = await SessionWithEvidenceAsync(f);
        var submitted = await (await admin.PostAsJsonAsync("/api/admin/tasks/evidence-integrity", new { evidenceId })).ReadAsync<SubmitTaskResponse>();
        await WaitForAsync(admin, submitted.TaskId, x => x.Status == WorkTaskStatus.COMPLETED);

        var bodies = string.Concat(
            await (await admin.GetAsync("/api/admin/tasks")).Content.ReadAsStringAsync(),
            await (await admin.GetAsync($"/api/admin/tasks/{submitted.TaskId}")).Content.ReadAsStringAsync(),
            await (await admin.GetAsync($"/api/admin/tasks/{submitted.TaskId}/events")).Content.ReadAsStringAsync(),
            await (await admin.GetAsync("/api/admin/tasks/summary")).Content.ReadAsStringAsync());
        Assert.DoesNotContain(key, bodies);
        Assert.DoesNotContain("storageKey", bodies, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(key, f.Logs.All);
    }

    [Fact]
    public async Task Admin_can_cancel_a_queued_task_and_the_cancellation_is_audited()
    {
        var f = factory;
        var admin = await f.LoginAsync("admin", KycApiFactory.AdminPassword);
        var (sessionId, _, _) = await SessionWithEvidenceAsync(f);
        Guid taskId;
        using (var s = f.Services.CreateScope())
            taskId = (await s.ServiceProvider.GetRequiredService<ITaskStore>().SubmitAsync(new SubmitTaskRequest(TaskTypes.Diagnostic,
                $"cancel-{Guid.NewGuid():N}", sessionId, "diag:ok", ScheduledAt: DateTimeOffset.UtcNow.AddHours(1)), default)).TaskId; // never due during the test
        var submitted = new SubmitTaskResponse(taskId, true);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"/api/admin/tasks/{submitted.TaskId}/cancel", new { reason = "not needed" })).StatusCode);
        var t = await (await admin.GetAsync($"/api/admin/tasks/{submitted.TaskId}")).ReadAsync<TaskDto>();
        Assert.Equal(WorkTaskStatus.CANCELLED, t.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/admin/tasks/{submitted.TaskId}/cancel", new { reason = "again" })).StatusCode);

        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var log = await db.AdminAuditLogs.AsNoTracking().SingleAsync(l => l.Action == "TASK_CANCELLED" && l.EntityId == taskId.ToString());
        Assert.DoesNotContain("not needed", log.NewValue ?? "");
    }
}
