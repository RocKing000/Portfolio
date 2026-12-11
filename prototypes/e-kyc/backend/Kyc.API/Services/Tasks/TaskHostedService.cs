using Kyc.API.Configuration;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services.Tasks;

/// <summary>
/// The in-process coordinator: registers a worker, polls SQL for runnable tasks, runs them on a bounded number of
/// slots, recovers abandoned work and delivers the progress outbox. All state lives in SQL, so a restart loses nothing.
/// The first recovery sweep runs before the first claim, so work orphaned by a previous crash is re-queued as soon
/// as its lease has expired.
/// </summary>
public sealed class TaskHostedService(
    IServiceScopeFactory scopes,
    TaskWorkerCore core,
    IOptions<TaskOptions> options,
    ILogger<TaskHostedService> logger) : BackgroundService
{
    public string WorkerId { get; } = $"{Environment.MachineName}-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..6]}";
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Task> _running = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        if (!o.Enabled)
        {
            logger.LogInformation("Task coordinator is disabled (Tasks:Enabled=false); queued tasks stay in SQL until it is enabled");
            return;
        }
        try
        {
            await WithStoreAsync(s => s.RegisterWorkerAsync(WorkerId, o.WorkerConcurrency, stoppingToken));
            logger.LogInformation("Task worker {WorkerId} started (concurrency {Concurrency}, polling {Poll} ms)", WorkerId, o.WorkerConcurrency, o.PollingIntervalMilliseconds);

            var loops = new[]
            {
                PollLoopAsync(stoppingToken),
                Periodic(TimeSpan.FromSeconds(o.RecoveryIntervalSeconds), "recovery", RecoverAsync, stoppingToken),
                Periodic(TimeSpan.FromMilliseconds(o.PollingIntervalMilliseconds), "outbox", DispatchOutboxAsync, stoppingToken),
                Periodic(TimeSpan.FromSeconds(o.HeartbeatIntervalSeconds), "worker heartbeat", WorkerHeartbeatAsync, stoppingToken),
            };
            await Task.WhenAll(loops);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            await DrainAsync(o);
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        var o = options.Value;
        await RecoverAsync(ct); // pick up work orphaned by a previous run before claiming new work
        var poll = TimeSpan.FromMilliseconds(o.PollingIntervalMilliseconds);
        while (!ct.IsCancellationRequested)
        {
            var moreMayBeWaiting = false;
            try
            {
                int free;
                lock (_gate) free = o.WorkerConcurrency - _running.Count;
                if (free > 0)
                {
                    var want = Math.Min(free, o.MaxClaimPerCycle);
                    var claimed = await core.ClaimAsync(WorkerId, want, ct);
                    moreMayBeWaiting = claimed.Count == want;
                    foreach (var task in claimed)
                    {
                        var id = task.Id;
                        // Executions are not tied to the polling token: shutdown is handled by DrainAsync.
                        var run = Task.Run(async () =>
                        {
                            try { await core.RunClaimedAsync(WorkerId, task, _shutdownToken); }
                            catch (Exception ex) { logger.LogError("Task {TaskId} runner failed: {ExceptionType}", id, ex.GetType().Name); }
                            finally
                            {
                                lock (_gate) _running.Remove(id);
                                _wake.Release(); // a slot is free and a dependent task may have become runnable: poll now
                            }
                        }, CancellationToken.None);
                        lock (_gate) _running[id] = run;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogError("Task polling failed ({ExceptionType}); retrying", ex.GetType().Name);
            }

            // Poll again at once only while there may be more waiting work; otherwise wait for the interval or a completion.
            if (moreMayBeWaiting && FreeSlotsRemain()) continue;
            try { await _wake.WaitAsync(poll, ct); }
            catch (OperationCanceledException) { return; }
            while (_wake.CurrentCount > 0 && await _wake.WaitAsync(0, ct)) { } // coalesce wake-ups
        }
    }

    private readonly SemaphoreSlim _wake = new(0);

    private bool FreeSlotsRemain()
    {
        lock (_gate) return options.Value.WorkerConcurrency - _running.Count > 0;
    }

    private readonly CancellationTokenSource _shutdownCts = new();
    private CancellationToken _shutdownToken => _shutdownCts.Token;

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }

    private async Task Periodic(TimeSpan interval, string name, Func<CancellationToken, Task> work, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(interval);
        do
        {
            try { await work(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogError("Task {Loop} failed ({ExceptionType}); will retry", name, ex.GetType().Name); }
        } while (await WaitAsync(timer, ct));
    }

    private async Task RecoverAsync(CancellationToken ct)
    {
        await WithStoreAsync(s => s.RecoverAsync(100, ct));
        // Shadow-quality reconciliation: close comparisons whose task ended without a result. Measurement only.
        using var scope = scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<Shadow.ImageQualityComparisonService>().ReconcileEndedTasksAsync(100, ct);
    }

    private async Task WorkerHeartbeatAsync(CancellationToken ct)
    {
        int running;
        lock (_gate) running = _running.Count;
        await WithStoreAsync(s => s.WorkerHeartbeatAsync(WorkerId, running, ct));
    }

    private async Task DispatchOutboxAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<TaskOutboxDispatcher>().DispatchOnceAsync(options.Value.OutboxBatchSize, ct);
    }

    private async Task WithStoreAsync(Func<ITaskStore, Task> action)
    {
        using var scope = scopes.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<ITaskStore>());
    }

    /// <summary>Graceful stop: let running tasks finish within the grace period, then release whatever is left.</summary>
    private async Task DrainAsync(TaskOptions o)
    {
        Task[] pending;
        lock (_gate) pending = _running.Values.ToArray();
        if (pending.Length > 0)
        {
            logger.LogInformation("Task worker {WorkerId} stopping; waiting up to {Grace}s for {Count} running task(s)", WorkerId, o.ShutdownGraceSeconds, pending.Length);
            var finished = await Task.WhenAny(Task.WhenAll(pending), Task.Delay(TimeSpan.FromSeconds(o.ShutdownGraceSeconds)));
            if (!pending.All(p => p.IsCompleted))
            {
                await _shutdownCts.CancelAsync(); // handlers observe cancellation; their tasks are released for immediate retry
                await Task.WhenAny(Task.WhenAll(pending), Task.Delay(TimeSpan.FromSeconds(5)));
            }
        }
        try { await WithStoreAsync(s => s.WorkerStoppedAsync(WorkerId, CancellationToken.None)); }
        catch (Exception ex) { logger.LogWarning("Could not record worker stop ({ExceptionType})", ex.GetType().Name); }
        logger.LogInformation("Task worker {WorkerId} stopped", WorkerId);
    }
}

/// <summary>Delivers outbox messages after the transaction that created them has committed (at-least-once).</summary>
public sealed class TaskOutboxDispatcher(ITaskStore store, ITaskProgressPublisher publisher, ILogger<TaskOutboxDispatcher> logger)
{
    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

    public async Task<int> DispatchOnceAsync(int batch, CancellationToken ct)
    {
        var messages = await store.ReadPendingOutboxAsync(batch, ct);
        var delivered = new List<long>();
        foreach (var m in messages)
        {
            try
            {
                var progress = System.Text.Json.JsonSerializer.Deserialize<TaskProgressEvent>(m.PayloadJson, Json)!;
                await publisher.PublishAsync(m.Id, progress, ct);
                delivered.Add(m.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Outbox message {MessageId} could not be delivered ({ExceptionType}); it stays queued", m.Id, ex.GetType().Name);
                await store.RecordOutboxFailureAsync(m.Id, ct);
            }
        }
        await store.MarkOutboxDispatchedAsync(delivered, ct);
        return delivered.Count;
    }
}

/// <summary>Default publisher: records only ids and status. A SignalR publisher can replace it without touching the coordinator.</summary>
public sealed class LoggingTaskProgressPublisher(ILogger<LoggingTaskProgressPublisher> logger) : ITaskProgressPublisher
{
    public Task PublishAsync(long messageId, TaskProgressEvent progress, CancellationToken ct)
    {
        logger.LogDebug("Task progress {MessageId}: task {TaskId} is {Status}", messageId, progress.TaskId, progress.Status);
        return Task.CompletedTask;
    }
}
