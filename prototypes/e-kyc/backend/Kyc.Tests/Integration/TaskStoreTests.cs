using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Extensions;
using Kyc.API.Services.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Kyc.Tests.Integration;

/// <summary>A throw-away LocalDB database with the real schema, a controllable clock and the real store and worker core.</summary>
public sealed class TaskTestHost : IDisposable
{
    public FakeClock Clock { get; } = new(new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero));
    public ServiceProvider Services { get; }
    private readonly string _db = $"EKyc_Tasks_{Guid.NewGuid():N}";

    public TaskTestHost(Action<TaskOptions>? configure = null)
    {
        var options = new TaskOptions
        {
            LeaseSeconds = 30, HeartbeatIntervalSeconds = 5, TaskTimeoutSeconds = 60, MaxAttempts = 3,
            RetryBaseDelaySeconds = 10, RetryMaxDelaySeconds = 120, EnableDiagnosticTasks = true,
        };
        configure?.Invoke(options);
        var cs = $@"Server={Kyc.Tests.TestSql.Server};Database={_db};Trusted_Connection=True;TrustServerCertificate=True";
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSingleton<TimeProvider>(Clock);
        s.AddSingleton<IOptions<TaskOptions>>(Options.Create(options));
        s.AddDbContext<KycDbContext>(o => o.UseSqlServer(cs, sql => sql.EnableRetryOnFailure(3)));
        s.AddScoped<ITaskStore, SqlTaskStore>();
        s.AddScoped<ITaskMonitoringService, TaskMonitoringService>();
        s.AddScoped<TaskOutboxDispatcher>();
        s.AddSingleton<TestProgressPublisher>();
        s.AddSingleton<ITaskProgressPublisher>(sp => sp.GetRequiredService<TestProgressPublisher>());
        s.AddSingleton<TaskWorkerCore>();
        ServiceCollectionExtensions.AddTaskHandler<DiagnosticTaskHandler>(s, TaskTypes.Diagnostic);
        Services = s.BuildServiceProvider();
        using var scope = Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<KycDbContext>().Database.Migrate();
    }

    public IServiceScope Scope() => Services.CreateScope();
    public TaskWorkerCore Core => Services.GetRequiredService<TaskWorkerCore>();
    public TestProgressPublisher Published => Services.GetRequiredService<TestProgressPublisher>();

    public async Task<T> Store<T>(Func<ITaskStore, Task<T>> f)
    {
        using var scope = Scope();
        return await f(scope.ServiceProvider.GetRequiredService<ITaskStore>());
    }

    public async Task Store(Func<ITaskStore, Task> f)
    {
        using var scope = Scope();
        await f(scope.ServiceProvider.GetRequiredService<ITaskStore>());
    }

    public async Task<T> Db<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = Scope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    public async Task<TaskOperationDto> Operation(Guid id)
    {
        using var scope = Scope();
        return await scope.ServiceProvider.GetRequiredService<ITaskMonitoringService>().GetOperationAsync(id, default);
    }

    public Task<WorkTask> Load(Guid id) => Db(db => db.WorkTasks.AsNoTracking().FirstAsync(t => t.Id == id));

    public Task<SubmitTaskResult> Submit(string payload = "diag:ok", string? key = null, int? maxAttempts = null, int? timeout = null,
        IReadOnlyList<TaskDependencyRef>? deps = null, bool required = true, int priority = 0) =>
        Store(s => s.SubmitAsync(new SubmitTaskRequest(TaskTypes.Diagnostic, key ?? Guid.NewGuid().ToString("N"), null, payload, priority, required, deps,
            maxAttempts, timeout), default));

    public void Dispose()
    {
        try
        {
            using var scope = Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<KycDbContext>().Database.EnsureDeleted();
        }
        catch { /* best effort */ }
        Services.Dispose();
    }
}

public sealed class TestProgressPublisher : ITaskProgressPublisher
{
    public List<(long Id, TaskProgressEvent Event)> Messages { get; } = [];
    public bool Fail { get; set; }
    public Task PublishAsync(long messageId, TaskProgressEvent progress, CancellationToken ct)
    {
        if (Fail) throw new InvalidOperationException("publisher down");
        lock (Messages) Messages.Add((messageId, progress));
        return Task.CompletedTask;
    }
}

public class TaskStoreTests
{
    private static readonly string[] Types = [TaskTypes.Diagnostic];

    [Fact]
    public async Task Submitted_task_is_durable_and_queued()
    {
        using var h = new TaskTestHost();
        var r = await h.Submit("diag:ok");
        Assert.True(r.Created);
        var t = await h.Load(r.TaskId);
        Assert.Equal(WorkTaskStatus.QUEUED, t.Status);
        Assert.Equal(3, t.MaxAttempts);
        Assert.Equal(60, t.TimeoutSeconds);
        Assert.Equal(0, t.AttemptNumber);
    }

    [Fact]
    public async Task Duplicate_submission_returns_the_same_task()
    {
        using var h = new TaskTestHost();
        var a = await h.Submit("diag:ok", "key-1");
        var b = await h.Submit("diag:ok", "key-1");
        Assert.True(a.Created);
        Assert.False(b.Created);
        Assert.Equal(a.TaskId, b.TaskId);
        Assert.Equal(1, await h.Db(db => db.WorkTasks.CountAsync()));
    }

    [Fact]
    public async Task Reusing_a_key_for_a_different_payload_is_a_conflict()
    {
        using var h = new TaskTestHost();
        await h.Submit("diag:ok", "key-2");
        await Assert.ThrowsAsync<IdempotencyConflictException>(() => h.Submit("diag:review", "key-2"));
    }

    [Fact]
    public async Task Concurrent_duplicate_submissions_create_exactly_one_task()
    {
        using var h = new TaskTestHost();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => h.Submit("diag:ok", "same-key")));
        Assert.Single(results.Select(r => r.TaskId).Distinct());
        Assert.Equal(1, results.Count(r => r.Created));
        Assert.Equal(1, await h.Db(db => db.WorkTasks.CountAsync()));
    }

    [Fact]
    public async Task Free_text_or_identifier_like_payloads_are_rejected()
    {
        using var h = new TaskTestHost();
        await Assert.ThrowsAsync<TaskSubmissionException>(() => h.Submit("ABCDE1234F"));
        await Assert.ThrowsAsync<TaskSubmissionException>(() => h.Submit("name:Asha Rao"));
    }

    [Fact]
    public async Task Claim_marks_running_records_attempt_and_fence()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit()).TaskId;
        var claimed = await h.Store(s => s.ClaimAsync("w1", 5, Types, default));
        var c = Assert.Single(claimed);
        Assert.Equal(id, c.Id);
        Assert.Equal(1, c.AttemptNumber);
        Assert.Equal(1, c.FenceToken);
        var t = await h.Load(id);
        Assert.Equal(WorkTaskStatus.RUNNING, t.Status);
        Assert.Equal("w1", t.WorkerId);
        Assert.Equal(h.Clock.Now.AddSeconds(30), t.LeaseExpiresAt);
        Assert.Equal(h.Clock.Now.AddSeconds(60), t.TimeoutAt);
        var attempt = await h.Db(db => db.WorkTaskAttempts.SingleAsync(a => a.TaskId == id));
        Assert.Equal("w1", attempt.WorkerId);
        Assert.Null(attempt.EndedAt);
    }

    [Fact]
    public async Task Two_workers_competing_for_one_task_only_one_wins()
    {
        using var h = new TaskTestHost();
        await h.Submit();
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => h.Store(s => s.ClaimAsync($"w{i}", 5, Types, default))));
        Assert.Equal(1, results.Sum(r => r.Count));
        Assert.Equal(1, await h.Db(db => db.WorkTaskAttempts.CountAsync()));
    }

    [Fact]
    public async Task Many_workers_claim_many_tasks_without_overlap()
    {
        using var h = new TaskTestHost();
        for (var i = 0; i < 30; i++) await h.Submit();
        var all = new List<Guid>();
        for (var round = 0; round < 10 && all.Count < 30; round++)
        {
            // Concurrent claimers skip rows another claimer holds (READPAST), so one round may return fewer than requested.
            var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => h.Store(s => s.ClaimAsync($"w{i}", 10, Types, default))));
            all.AddRange(results.SelectMany(r => r.Select(c => c.Id)));
        }
        Assert.Equal(30, all.Count);
        Assert.Equal(30, all.Distinct().Count());
    }

    [Fact]
    public async Task Claim_respects_priority_then_age()
    {
        using var h = new TaskTestHost();
        var low = (await h.Submit(priority: 0)).TaskId;
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        var high = (await h.Submit(priority: 5)).TaskId;
        var first = Assert.Single(await h.Store(s => s.ClaimAsync("w", 1, Types, default)));
        Assert.Equal(high, first.Id);
        var second = Assert.Single(await h.Store(s => s.ClaimAsync("w", 1, Types, default)));
        Assert.Equal(low, second.Id);
    }

    [Fact]
    public async Task Scheduled_tasks_are_not_claimed_early()
    {
        using var h = new TaskTestHost();
        await h.Store(s => s.SubmitAsync(new SubmitTaskRequest(TaskTypes.Diagnostic, "later", null, "diag:ok", ScheduledAt: h.Clock.Now.AddMinutes(5)), default));
        Assert.Empty(await h.Store(s => s.ClaimAsync("w", 5, Types, default)));
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Single(await h.Store(s => s.ClaimAsync("w", 5, Types, default)));
    }

    [Fact]
    public async Task Unregistered_task_types_are_never_claimed()
    {
        using var h = new TaskTestHost();
        await h.Submit();
        Assert.Empty(await h.Store(s => s.ClaimAsync("w", 5, ["SOMETHING_ELSE"], default)));
    }

    [Fact]
    public async Task Run_to_completion_persists_result_history_and_progress()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit("diag:ok")).TaskId;
        Assert.Equal(1, await h.Core.RunOnceAsync("w1", 5, default));
        var t = await h.Load(id);
        Assert.Equal(WorkTaskStatus.COMPLETED, t.Status);
        Assert.Equal("diag:done", t.ResultReference);
        Assert.NotNull(t.CompletedAt);
        var attempt = await h.Db(db => db.WorkTaskAttempts.SingleAsync(a => a.TaskId == id));
        Assert.Equal("COMPLETED", attempt.Outcome);
        Assert.NotNull(attempt.EndedAt);
        var events = await h.Db(db => db.WorkTaskEvents.Where(e => e.TaskId == id).OrderBy(e => e.Id).Select(e => e.EventType).ToListAsync());
        Assert.Equal(["SUBMITTED", "CLAIMED", "COMPLETED"], events);
    }

    [Fact]
    public async Task Duplicate_completion_with_same_result_is_ignored()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit()).TaskId;
        var c = Assert.Single(await h.Store(s => s.ClaimAsync("w1", 1, Types, default)));
        Assert.Equal(CompletionResult.Completed, await h.Store(s => s.CompleteAsync(id, "w1", c.FenceToken, "diag:done", false, default)));
        Assert.Equal(CompletionResult.AlreadyCompleted, await h.Store(s => s.CompleteAsync(id, "w1", c.FenceToken, "diag:done", false, default)));
        Assert.Equal(1, await h.Db(db => db.WorkTaskEvents.CountAsync(e => e.TaskId == id && e.EventType == "COMPLETED")));
    }

    [Fact]
    public async Task A_second_completion_with_a_different_result_never_overwrites_the_first()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit()).TaskId;
        var c = Assert.Single(await h.Store(s => s.ClaimAsync("w1", 1, Types, default)));
        await h.Store(s => s.CompleteAsync(id, "w1", c.FenceToken, "integrity:OK", false, default));
        Assert.Equal(CompletionResult.RejectedConflict, await h.Store(s => s.CompleteAsync(id, "w1", c.FenceToken, "integrity:HASH_MISMATCH", true, default)));
        var t = await h.Load(id);
        Assert.Equal("integrity:OK", t.ResultReference);
        Assert.False(t.ReviewRequired);
    }

    [Fact]
    public async Task Concurrent_completions_persist_exactly_one_result()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit()).TaskId;
        var c = Assert.Single(await h.Store(s => s.ClaimAsync("w1", 1, Types, default)));
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i =>
            h.Store(s => s.CompleteAsync(id, "w1", c.FenceToken, i % 2 == 0 ? "integrity:OK" : "integrity:HASH_MISMATCH", false, default))));
        Assert.Equal(1, results.Count(r => r == CompletionResult.Completed));
        Assert.Equal(1, await h.Db(db => db.WorkTaskEvents.CountAsync(e => e.TaskId == id && e.EventType == "COMPLETED")));
    }

    [Fact]
    public async Task Completed_task_is_never_claimed_again()
    {
        using var h = new TaskTestHost();
        await h.Submit();
        await h.Core.RunOnceAsync("w1", 5, default);
        h.Clock.Advance(TimeSpan.FromHours(1));
        await h.Store(s => s.RecoverAsync(100, default));
        Assert.Empty(await h.Store(s => s.ClaimAsync("w2", 5, Types, default)));
    }

    // retry
    [Fact]
    public async Task Retryable_failure_is_retried_with_backoff_then_succeeds()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit("diag:transient-2")).TaskId;

        await h.Core.RunOnceAsync("w", 1, default);
        var t = await h.Load(id);
        Assert.Equal(WorkTaskStatus.RETRY_PENDING, t.Status);
        Assert.Equal("DIAGNOSTIC_TRANSIENT", t.ErrorCode);
        Assert.Equal(h.Clock.Now.AddSeconds(10), t.ScheduledAt); // base delay for attempt 1

        Assert.Empty(await h.Store(s => s.ClaimAsync("w", 1, Types, default))); // not before the backoff elapsed
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(1, (await h.Store(s => s.RecoverAsync(100, default))).RetriesRequeued);
        await h.Core.RunOnceAsync("w", 1, default);
        t = await h.Load(id);
        Assert.Equal(WorkTaskStatus.RETRY_PENDING, t.Status);
        Assert.Equal(h.Clock.Now.AddSeconds(20), t.ScheduledAt); // doubled

        h.Clock.Advance(TimeSpan.FromSeconds(20));
        await h.Store(s => s.RecoverAsync(100, default));
        await h.Core.RunOnceAsync("w", 1, default);
        t = await h.Load(id);
        Assert.Equal(WorkTaskStatus.COMPLETED, t.Status);
        Assert.Equal(3, t.AttemptNumber);
        Assert.Equal(3, await h.Db(db => db.WorkTaskAttempts.CountAsync(a => a.TaskId == id)));
    }

    [Fact]
    public async Task Retries_stop_at_the_maximum_number_of_attempts()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit("diag:transient-99", maxAttempts: 2)).TaskId;
        await h.Core.RunOnceAsync("w", 1, default);
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        await h.Store(s => s.RecoverAsync(100, default));
        await h.Core.RunOnceAsync("w", 1, default);
        var t = await h.Load(id);
        Assert.Equal(WorkTaskStatus.FAILED, t.Status);
        Assert.Equal(2, t.AttemptNumber);
        Assert.Contains("RETRIES_EXHAUSTED", await h.Db(db => db.WorkTaskEvents.Where(e => e.TaskId == id).Select(e => e.EventType).ToListAsync()));
        h.Clock.Advance(TimeSpan.FromHours(1));
        await h.Store(s => s.RecoverAsync(100, default));
        Assert.Empty(await h.Store(s => s.ClaimAsync("w", 5, Types, default)));
    }

    [Fact]
    public async Task Permanent_failure_is_not_retried()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit("diag:permanent")).TaskId;
        await h.Core.RunOnceAsync("w", 1, default);
        var t = await h.Load(id);
        Assert.Equal(WorkTaskStatus.FAILED, t.Status);
        Assert.Equal(1, t.AttemptNumber);
        Assert.Equal("DIAGNOSTIC_PERMANENT", t.ErrorCode);
    }

    [Fact]
    public async Task Unexpected_exception_is_retryable_and_its_message_is_never_stored()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit("diag:throw")).TaskId;
        await h.Core.RunOnceAsync("w", 1, default);
        var t = await h.Load(id);
        Assert.Equal(WorkTaskStatus.RETRY_PENDING, t.Status);
        Assert.Equal("HANDLER_EXCEPTION", t.ErrorCode);
        Assert.Equal("InvalidOperationException", t.SafeErrorDescription);
    }

    [Fact]
    public async Task Worker_reported_review_request_is_recorded_but_changes_no_workflow()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit("diag:review")).TaskId;
        await h.Core.RunOnceAsync("w", 1, default);
        var t = await h.Load(id);
        Assert.Equal(WorkTaskStatus.COMPLETED, t.Status);
        Assert.True(t.ReviewRequired);
    }

    // crash, lease, fencing
    [Fact]
    public async Task Crashed_worker_is_recovered_after_the_lease_expires_and_stale_result_is_rejected()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit()).TaskId;
        var a = Assert.Single(await h.Store(s => s.ClaimAsync("worker-A", 1, Types, default))); // worker A "crashes" here

        h.Clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(0, (await h.Store(s => s.RecoverAsync(100, default))).LeasesExpired); // lease still valid
        h.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, (await h.Store(s => s.RecoverAsync(100, default))).LeasesExpired);
        var t = await h.Load(id);
        Assert.Equal(WorkTaskStatus.RETRY_PENDING, t.Status);
        Assert.Equal("LEASE_EXPIRED", t.ErrorCode);

        h.Clock.Advance(TimeSpan.FromSeconds(10));
        await h.Store(s => s.RecoverAsync(100, default));
        var b = Assert.Single(await h.Store(s => s.ClaimAsync("worker-B", 1, Types, default)));
        Assert.Equal(a.FenceToken + 1, b.FenceToken);

        // Worker A wakes up and reports: it must not win, even with the same result.
        Assert.Equal(CompletionResult.RejectedStale, await h.Store(s => s.CompleteAsync(id, "worker-A", a.FenceToken, "diag:done", false, default)));
        Assert.Equal(WorkTaskStatus.RUNNING, (await h.Load(id)).Status);
        Assert.Equal(CompletionResult.Completed, await h.Store(s => s.CompleteAsync(id, "worker-B", b.FenceToken, "diag:done", false, default)));
        var attempts = await h.Db(db => db.WorkTaskAttempts.Where(x => x.TaskId == id).OrderBy(x => x.AttemptNumber).Select(x => x.Outcome).ToListAsync());
        Assert.Equal(["LEASE_EXPIRED", "COMPLETED"], attempts);
        Assert.Contains("LATE_RESULT_REJECTED", await h.Db(db => db.WorkTaskEvents.Where(e => e.TaskId == id).Select(e => e.EventType).ToListAsync()));
    }

    [Fact]
    public async Task A_stale_failure_report_cannot_disturb_a_newer_attempt()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit()).TaskId;
        var a = Assert.Single(await h.Store(s => s.ClaimAsync("A", 1, Types, default)));
        h.Clock.Advance(TimeSpan.FromSeconds(31));
        await h.Store(s => s.RecoverAsync(100, default));
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        await h.Store(s => s.RecoverAsync(100, default));
        var b = Assert.Single(await h.Store(s => s.ClaimAsync("B", 1, Types, default)));
        Assert.Equal(FailureResult.RejectedStale, await h.Store(s => s.FailAsync(id, "A", a.FenceToken, "X", null, false, default)));
        var t = await h.Load(id);
        Assert.Equal(WorkTaskStatus.RUNNING, t.Status);
        Assert.Equal(b.FenceToken, t.FenceToken);
    }

    [Fact]
    public async Task Heartbeat_extends_the_lease_and_a_lost_owner_is_told()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit()).TaskId;
        var a = Assert.Single(await h.Store(s => s.ClaimAsync("A", 1, Types, default)));
        h.Clock.Advance(TimeSpan.FromSeconds(20));
        Assert.True(await h.Store(s => s.HeartbeatAsync(id, "A", a.FenceToken, default)));
        h.Clock.Advance(TimeSpan.FromSeconds(20)); // 40 s after claim: beyond the original lease, inside the renewed one
        Assert.Equal(0, (await h.Store(s => s.RecoverAsync(100, default))).LeasesExpired);
        Assert.False(await h.Store(s => s.HeartbeatAsync(id, "B", a.FenceToken, default)));
        Assert.False(await h.Store(s => s.HeartbeatAsync(id, "A", a.FenceToken + 1, default)));
    }

    [Fact]
    public async Task Task_exceeding_its_timeout_is_timed_out_even_with_heartbeats()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit("diag:hang", timeout: 20, maxAttempts: 2)).TaskId;
        var a = Assert.Single(await h.Store(s => s.ClaimAsync("A", 1, Types, default)));
        h.Clock.Advance(TimeSpan.FromSeconds(15));
        await h.Store(s => s.HeartbeatAsync(id, "A", a.FenceToken, default));
        h.Clock.Advance(TimeSpan.FromSeconds(10)); // 25 s > timeout 20 s, lease still valid
        Assert.Equal(1, (await h.Store(s => s.RecoverAsync(100, default))).TimedOut);
        var t = await h.Load(id);
        Assert.Equal(WorkTaskStatus.RETRY_PENDING, t.Status); // attempt 1 of 2 timed out: retry
        Assert.Contains("TIMED_OUT", await h.Db(db => db.WorkTaskEvents.Where(e => e.TaskId == id).Select(e => e.EventType).ToListAsync()));

        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await h.Store(s => s.RecoverAsync(100, default));
        var b = Assert.Single(await h.Store(s => s.ClaimAsync("B", 1, Types, default)));
        h.Clock.Advance(TimeSpan.FromSeconds(21));
        await h.Store(s => s.RecoverAsync(100, default));
        Assert.Equal(WorkTaskStatus.TIMED_OUT, (await h.Load(id)).Status); // out of attempts: stays TIMED_OUT
        Assert.Equal(CompletionResult.RejectedStale, await h.Store(s => s.CompleteAsync(id, "B", b.FenceToken, "diag:done", false, default)));
    }

    [Fact]
    public async Task Handler_that_runs_past_its_timeout_is_cancelled_by_the_worker()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit("diag:hang", timeout: 1, maxAttempts: 1)).TaskId;
        await h.Core.RunOnceAsync("w", 1, default); // real one-second timeout: the handler waits for cancellation, no artificial delay
        var t = await h.Load(id);
        Assert.Equal(WorkTaskStatus.TIMED_OUT, t.Status);
        Assert.Equal("TASK_TIMEOUT", t.ErrorCode);
    }

    [Fact]
    public async Task Graceful_shutdown_releases_running_tasks_for_immediate_retry()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit("diag:hang")).TaskId;
        using var shutdown = new CancellationTokenSource();
        var claimed = Assert.Single(await h.Core.ClaimAsync("w", 1, default));
        var run = h.Core.RunClaimedAsync("w", claimed, shutdown.Token);
        await shutdown.CancelAsync();
        await run;
        var t = await h.Load(id);
        Assert.Equal(WorkTaskStatus.RETRY_PENDING, t.Status);
        Assert.Equal("SHUTDOWN", t.ErrorCode);
        Assert.True(t.ScheduledAt <= h.Clock.Now);
        await h.Store(s => s.RecoverAsync(100, default));
        Assert.Single(await h.Store(s => s.ClaimAsync("w2", 1, Types, default)));
    }

    // restart
    [Fact]
    public async Task Queued_and_running_tasks_survive_an_application_restart()
    {
        var name = $"EKyc_Restart_{Guid.NewGuid():N}";
        Guid queued, running;
        var cs = $@"Server={Kyc.Tests.TestSql.Server};Database={name};Trusted_Connection=True;TrustServerCertificate=True";
        ServiceProvider Build(FakeClock clock)
        {
            var s = new ServiceCollection();
            s.AddLogging();
            s.AddSingleton<TimeProvider>(clock);
            s.AddSingleton<IOptions<TaskOptions>>(Options.Create(new TaskOptions { LeaseSeconds = 30, HeartbeatIntervalSeconds = 5, RetryBaseDelaySeconds = 0, EnableDiagnosticTasks = true }));
            s.AddDbContext<KycDbContext>(o => o.UseSqlServer(cs));
            s.AddScoped<ITaskStore, SqlTaskStore>();
            return s.BuildServiceProvider();
        }
        var clock1 = new FakeClock(new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero));
        try
        {
            await using (var first = Build(clock1))
            {
                using var scope = first.CreateScope();
                await scope.ServiceProvider.GetRequiredService<KycDbContext>().Database.MigrateAsync();
                var store = scope.ServiceProvider.GetRequiredService<ITaskStore>();
                queued = (await store.SubmitAsync(new SubmitTaskRequest(TaskTypes.Diagnostic, "q", null, "diag:ok"), default)).TaskId;
                running = (await store.SubmitAsync(new SubmitTaskRequest(TaskTypes.Diagnostic, "r", null, "diag:ok", Priority: 9), default)).TaskId;
                Assert.Single(await store.ClaimAsync("old-process", 1, Types, default)); // takes "r" (higher priority), then the process dies
            }

            // "Restart": a new service provider, a new worker, nothing in memory.
            var clock2 = new FakeClock(clock1.Now.AddSeconds(45));
            await using var second = Build(clock2);
            using var scope2 = second.CreateScope();
            var store2 = scope2.ServiceProvider.GetRequiredService<ITaskStore>();
            var db2 = scope2.ServiceProvider.GetRequiredService<KycDbContext>();
            Assert.Equal(WorkTaskStatus.QUEUED, (await db2.WorkTasks.AsNoTracking().FirstAsync(t => t.Id == queued)).Status);
            Assert.Equal(WorkTaskStatus.RUNNING, (await db2.WorkTasks.AsNoTracking().FirstAsync(t => t.Id == running)).Status);

            var recovery = await store2.RecoverAsync(100, default);
            Assert.Equal(1, recovery.LeasesExpired);
            await store2.RecoverAsync(100, default); // retry delay is 0 in this host: requeue
            var claimed = await store2.ClaimAsync("new-process", 5, Types, default);
            Assert.Equal(2, claimed.Count);
            Assert.Contains(claimed, c => c.Id == running && c.AttemptNumber == 2);
            Assert.Contains(claimed, c => c.Id == queued && c.AttemptNumber == 1);
        }
        finally
        {
            await using var cleanup = Build(clock1);
            using var scope = cleanup.CreateScope();
            try { await scope.ServiceProvider.GetRequiredService<KycDbContext>().Database.EnsureDeletedAsync(); } catch { /* best effort */ }
        }
    }

    // cancellation
    [Fact]
    public async Task Queued_task_can_be_cancelled_and_is_never_run()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit()).TaskId;
        Assert.True(await h.Store(s => s.CancelAsync(id, "TEST", default)));
        Assert.Empty(await h.Store(s => s.ClaimAsync("w", 5, Types, default)));
        Assert.False(await h.Store(s => s.CancelAsync(id, "AGAIN", default))); // already final
    }

    [Fact]
    public async Task Completed_task_cannot_be_cancelled()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit()).TaskId;
        await h.Core.RunOnceAsync("w", 1, default);
        Assert.False(await h.Store(s => s.CancelAsync(id, "TOO_LATE", default)));
        Assert.Equal(WorkTaskStatus.COMPLETED, (await h.Load(id)).Status);
    }

    [Fact]
    public async Task Result_of_a_cancelled_running_task_is_rejected_as_late()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit()).TaskId;
        var c = Assert.Single(await h.Store(s => s.ClaimAsync("w", 1, Types, default)));
        Assert.True(await h.Store(s => s.CancelAsync(id, "ADMIN", default)));
        Assert.Equal(CompletionResult.RejectedStale, await h.Store(s => s.CompleteAsync(id, "w", c.FenceToken, "diag:done", false, default)));
        Assert.Equal(WorkTaskStatus.CANCELLED, (await h.Load(id)).Status);
    }

    // dependencies
    [Fact]
    public async Task Dependent_task_waits_for_its_required_dependency()
    {
        using var h = new TaskTestHost();
        var first = (await h.Submit()).TaskId;
        var second = (await h.Submit(deps: [new TaskDependencyRef(first)])).TaskId;

        var claimed = Assert.Single(await h.Store(s => s.ClaimAsync("w", 5, Types, default)));
        Assert.Equal(first, claimed.Id);
        Assert.Empty(await h.Store(s => s.ClaimAsync("w", 5, Types, default))); // dependency still running
        await h.Store(s => s.CompleteAsync(first, "w", claimed.FenceToken, "diag:done", false, default));
        Assert.Equal(second, Assert.Single(await h.Store(s => s.ClaimAsync("w", 5, Types, default))).Id);
    }

    [Fact]
    public async Task Failed_required_dependency_cancels_dependents()
    {
        using var h = new TaskTestHost();
        var first = (await h.Submit("diag:permanent")).TaskId;
        var second = (await h.Submit(deps: [new TaskDependencyRef(first)])).TaskId;
        await h.Core.RunOnceAsync("w", 5, default);
        Assert.Equal(WorkTaskStatus.FAILED, (await h.Load(first)).Status);
        Assert.Equal(1, (await h.Store(s => s.RecoverAsync(100, default))).DependentsCancelled);
        var t = await h.Load(second);
        Assert.Equal(WorkTaskStatus.CANCELLED, t.Status);
        Assert.Equal("DEPENDENCY_FAILED", t.ErrorCode);
    }

    [Fact]
    public async Task Optional_dependency_must_finish_but_may_fail()
    {
        using var h = new TaskTestHost();
        var optional = (await h.Submit("diag:permanent", required: false)).TaskId;
        var second = (await h.Submit(deps: [new TaskDependencyRef(optional, IsRequired: false)])).TaskId;

        var c = Assert.Single(await h.Store(s => s.ClaimAsync("w", 1, Types, default)));
        Assert.Equal(optional, c.Id);
        Assert.Empty(await h.Store(s => s.ClaimAsync("w", 5, Types, default))); // optional still running: wait for it
        await h.Store(s => s.FailAsync(optional, "w", c.FenceToken, "X", null, false, default));
        Assert.Equal(0, (await h.Store(s => s.RecoverAsync(100, default))).DependentsCancelled); // an optional failure does not cancel
        Assert.Equal(second, Assert.Single(await h.Store(s => s.ClaimAsync("w", 5, Types, default))).Id);
    }

    [Fact]
    public async Task Submitting_with_an_unknown_dependency_is_rejected()
    {
        using var h = new TaskTestHost();
        await Assert.ThrowsAsync<TaskSubmissionException>(() => h.Submit(deps: [new TaskDependencyRef(Guid.NewGuid())]));
    }

    // operations
    [Fact]
    public async Task Operation_with_fan_out_and_final_step_completes_when_required_children_complete()
    {
        using var h = new TaskTestHost();
        var spec = new OperationSpec("TEST_OPERATION", "op-1",
        [
            new("front", TaskTypes.Diagnostic, "diag:ok"),
            new("back", TaskTypes.Diagnostic, "diag:ok"),
            new("extra", TaskTypes.Diagnostic, "diag:permanent", IsRequired: false),
            new("final", TaskTypes.Diagnostic, "diag:ok", DependsOn: [new("front"), new("back"), new("extra", false)]),
        ]);
        var op = await h.Store(s => s.SubmitOperationAsync(spec, default));
        Assert.True(op.Created);

        await h.Core.RunOnceAsync("w", 10, default); // front, back, extra run together
        Assert.Equal(WorkTaskStatus.QUEUED, (await h.Load(op.TaskIds["final"])).Status);
        await h.Core.RunOnceAsync("w", 10, default);
        Assert.Equal(WorkTaskStatus.COMPLETED, (await h.Load(op.TaskIds["final"])).Status);

        var dto = await h.Operation(op.OperationId);
        Assert.Equal(OperationOutcome.COMPLETED_WITH_OPTIONAL_FAILURES, dto.Outcome);
        Assert.Equal(4, dto.Tasks.Count);
    }

    [Fact]
    public async Task Operation_resubmission_is_idempotent()
    {
        using var h = new TaskTestHost();
        var spec = new OperationSpec("T", "op-2", [new("a", TaskTypes.Diagnostic, "diag:ok"), new("b", TaskTypes.Diagnostic, "diag:ok", DependsOn: [new("a")])]);
        var first = await h.Store(s => s.SubmitOperationAsync(spec, default));
        var again = await h.Store(s => s.SubmitOperationAsync(spec, default));
        Assert.False(again.Created);
        Assert.Equal(first.OperationId, again.OperationId);
        Assert.Equal(first.TaskIds["a"], again.TaskIds["a"]);
        Assert.Equal(2, await h.Db(db => db.WorkTasks.CountAsync()));
    }

    [Fact]
    public async Task Operation_with_a_dependency_cycle_is_rejected()
    {
        using var h = new TaskTestHost();
        var spec = new OperationSpec("T", "op-3", [new("a", TaskTypes.Diagnostic, "diag:ok", DependsOn: [new("b")]), new("b", TaskTypes.Diagnostic, "diag:ok", DependsOn: [new("a")])]);
        await Assert.ThrowsAsync<TaskSubmissionException>(() => h.Store(s => s.SubmitOperationAsync(spec, default)));
        Assert.Equal(0, await h.Db(db => db.WorkTasks.CountAsync()));
    }

    [Fact]
    public async Task Required_child_failure_fails_the_operation_and_cancels_dependents()
    {
        using var h = new TaskTestHost();
        var spec = new OperationSpec("T", "op-4", [new("a", TaskTypes.Diagnostic, "diag:permanent"), new("b", TaskTypes.Diagnostic, "diag:ok", DependsOn: [new("a")])]);
        var op = await h.Store(s => s.SubmitOperationAsync(spec, default));
        await h.Core.RunOnceAsync("w", 5, default);
        await h.Store(s => s.RecoverAsync(100, default));
        Assert.Equal(OperationOutcome.FAILED_REQUIRED, (await h.Operation(op.OperationId)).Outcome);
    }

    // outbox
    [Fact]
    public async Task Outbox_messages_are_written_with_the_state_change_and_delivered_later()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit()).TaskId;
        await h.Core.RunOnceAsync("w", 1, default);
        // Nothing has been published yet (a "crash" before dispatch): the messages are durable.
        Assert.Empty(h.Published.Messages);
        Assert.Equal(3, await h.Db(db => db.TaskOutbox.CountAsync(m => m.TaskId == id && m.DispatchedAt == null)));

        using (var scope = h.Scope())
            Assert.Equal(3, await scope.ServiceProvider.GetRequiredService<TaskOutboxDispatcher>().DispatchOnceAsync(50, default));
        Assert.Equal(["WAITING", "IN_PROGRESS", "DONE"], h.Published.Messages.OrderBy(m => m.Id).Select(m => m.Event.Status));
        Assert.All(h.Published.Messages, m => Assert.Equal(id, m.Event.TaskId));
        using (var scope = h.Scope())
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<TaskOutboxDispatcher>().DispatchOnceAsync(50, default));
    }

    [Fact]
    public async Task Failed_delivery_stays_in_the_outbox_and_is_retried()
    {
        using var h = new TaskTestHost();
        await h.Submit();
        h.Published.Fail = true;
        using (var scope = h.Scope())
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<TaskOutboxDispatcher>().DispatchOnceAsync(50, default));
        Assert.Equal(1, await h.Db(db => db.TaskOutbox.CountAsync(m => m.DispatchedAt == null && m.DispatchAttempts == 1)));
        h.Published.Fail = false;
        using (var scope = h.Scope())
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<TaskOutboxDispatcher>().DispatchOnceAsync(50, default));
    }

    [Fact]
    public async Task Progress_events_carry_no_internal_details()
    {
        using var h = new TaskTestHost();
        await h.Submit("diag:permanent");
        await h.Core.RunOnceAsync("worker-secret-name", 1, default);
        using (var scope = h.Scope()) await scope.ServiceProvider.GetRequiredService<TaskOutboxDispatcher>().DispatchOnceAsync(50, default);
        var json = System.Text.Json.JsonSerializer.Serialize(h.Published.Messages.Select(m => m.Event));
        Assert.DoesNotContain("worker-secret-name", json);
        Assert.DoesNotContain("DIAGNOSTIC_PERMANENT", json);
        Assert.Contains("NEEDS_ATTENTION", json);
    }

    // monitoring
    [Fact]
    public async Task Summary_reports_counts_oldest_queued_expired_leases_and_workers()
    {
        using var h = new TaskTestHost();
        await h.Submit("diag:ok");
        await h.Submit("diag:ok");
        await h.Submit("diag:hang");
        await h.Store(s => s.RegisterWorkerAsync("worker-1", 2, default));
        Assert.Single(await h.Store(s => s.ClaimAsync("worker-1", 1, Types, default)));
        h.Clock.Advance(TimeSpan.FromSeconds(40)); // the claimed task's lease has expired and nobody recovered it yet

        using var scope = h.Scope();
        var summary = await scope.ServiceProvider.GetRequiredService<ITaskMonitoringService>().GetSummaryAsync(default);
        Assert.Equal(3, summary.Total);
        Assert.Equal(2, summary.Queued);
        Assert.Equal(1, summary.Running);
        Assert.Equal(1, summary.ExpiredLeases);
        Assert.NotNull(summary.OldestQueuedAt);
        Assert.True(summary.OldestQueuedAgeSeconds >= 40);
        Assert.Equal(TaskTypes.Diagnostic, Assert.Single(summary.ByType).TaskType);
        Assert.False(Assert.Single(summary.Workers).Available); // last heartbeat 40 s ago > 30 s
        Assert.True(summary.PendingOutboxMessages > 0);
    }

    [Fact]
    public async Task Monitoring_shows_attempt_history()
    {
        using var h = new TaskTestHost();
        var id = (await h.Submit("diag:transient-1")).TaskId;
        await h.Core.RunOnceAsync("w", 1, default);
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        await h.Store(s => s.RecoverAsync(100, default));
        await h.Core.RunOnceAsync("w", 1, default);
        using var scope = h.Scope();
        var mon = scope.ServiceProvider.GetRequiredService<ITaskMonitoringService>();
        Assert.Equal(["RETRYABLE_FAILURE", "COMPLETED"], (await mon.GetAttemptsAsync(id, default)).Select(a => a.Outcome));
        Assert.True((await mon.GetEventsAsync(id, default)).Count >= 6);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => mon.GetAttemptsAsync(Guid.NewGuid(), default));
    }
}
