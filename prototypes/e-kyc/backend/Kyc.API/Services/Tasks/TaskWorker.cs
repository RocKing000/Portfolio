using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services.Tasks;

/// <summary>
/// Executes claimed tasks. Contains no timers of its own except the per-task heartbeat, so tests drive it directly:
/// claim, run handler, report. Handlers return facts; they never change workflow state.
/// Each store call uses its own DI scope because a DbContext must not be shared between concurrent operations.
/// </summary>
public sealed class TaskWorkerCore(
    IServiceScopeFactory scopes,
    IEnumerable<TaskHandlerDescriptor> descriptors,
    IOptions<TaskOptions> options,
    IOptions<ShadowImageQualityOptions> shadowOptions,
    ILogger<TaskWorkerCore> logger)
{
    // Read from options (not at registration) so configuration supplied by the final host is honoured.
    private readonly Dictionary<string, Type> _handlers = descriptors
        .Where(d => !d.DiagnosticOnly || options.Value.EnableDiagnosticTasks)
        .ToDictionary(d => d.TaskType, d => d.HandlerType);

    public IReadOnlyCollection<string> TaskTypes => _handlers.Keys;

    /// <summary>Per-type concurrency limits, enforced at claim time so a backlog of a capped type can never exceed its cap.</summary>
    private IReadOnlyDictionary<string, int> Caps() =>
        _handlers.ContainsKey(Kyc.API.Services.Tasks.TaskTypes.DocumentImageQualityShadow)
            ? new Dictionary<string, int> { [Kyc.API.Services.Tasks.TaskTypes.DocumentImageQualityShadow] = shadowOptions.Value.MaxConcurrentTasks }
            : new Dictionary<string, int>();

    public async Task<IReadOnlyList<ClaimedTask>> ClaimAsync(string workerId, int max, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ITaskStore>();
        var caps = Caps();
        var claimed = new List<ClaimedTask>(await store.ClaimAsync(workerId, max, TaskTypes.Where(t => !caps.ContainsKey(t)).ToList(), ct));
        foreach (var (type, cap) in caps)
        {
            var take = Math.Min(max - claimed.Count, cap - await scope.ServiceProvider.GetRequiredService<KycDbContext>().WorkTasks
                .CountAsync(t => t.TaskType == type && t.Status == WorkTaskStatus.RUNNING, ct));
            if (take > 0) claimed.AddRange(await store.ClaimAsync(workerId, take, [type], ct));
        }
        return claimed;
    }

    /// <summary>Claims up to <paramref name="max"/> tasks and runs them concurrently to completion. For tests and one-shot use.</summary>
    public async Task<int> RunOnceAsync(string workerId, int max, CancellationToken ct)
    {
        var claimed = await ClaimAsync(workerId, max, ct);
        await Task.WhenAll(claimed.Select(c => RunClaimedAsync(workerId, c, ct)));
        return claimed.Count;
    }

    /// <summary>
    /// Runs one claimed task and reports the outcome. <paramref name="shutdown"/> cancels cooperatively: the task is
    /// released for immediate retry rather than left to lease expiry.
    /// </summary>
    public async Task RunClaimedAsync(string workerId, ClaimedTask task, CancellationToken shutdown)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        timeout.CancelAfter(TimeSpan.FromSeconds(task.TimeoutSeconds));
        using var leaseLost = new CancellationTokenSource();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, leaseLost.Token);
        using var stopHeartbeat = new CancellationTokenSource();

        var heartbeat = HeartbeatLoopAsync(workerId, task, leaseLost, stopHeartbeat.Token);
        TaskHandlerResult result;
        try
        {
            result = await ExecuteHandlerAsync(task, run.Token);
        }
        catch (OperationCanceledException) when (leaseLost.IsCancellationRequested)
        {
            logger.LogWarning("Task {TaskId} lost its lease; abandoning execution without reporting", task.Id);
            await StopAsync(heartbeat, stopHeartbeat);
            return;
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            await StopAsync(heartbeat, stopHeartbeat);
            using var scope = scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ITaskStore>().ReleaseAsync(task.Id, workerId, task.FenceToken, CancellationToken.None);
            return;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            await StopAsync(heartbeat, stopHeartbeat);
            using var scope = scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ITaskStore>().TimeOutAsync(task.Id, workerId, task.FenceToken, CancellationToken.None);
            return;
        }
        catch (PermanentTaskException ex)
        {
            result = new TaskHandlerResult.Permanent(ex.Code);
        }
        catch (Exception ex)
        {
            // Only the exception type is kept: messages can contain data from the document being processed.
            logger.LogError("Task {TaskId} ({TaskType}) attempt {Attempt} threw {ExceptionType}", task.Id, task.TaskType, task.AttemptNumber, ex.GetType().Name);
            result = new TaskHandlerResult.Retryable("HANDLER_EXCEPTION", ex.GetType().Name);
        }
        await StopAsync(heartbeat, stopHeartbeat);

        using var reportScope = scopes.CreateScope();
        var store = reportScope.ServiceProvider.GetRequiredService<ITaskStore>();
        switch (result)
        {
            case TaskHandlerResult.Success ok:
                var completion = await store.CompleteAsync(task.Id, workerId, task.FenceToken, ok.ResultReference, ok.ReviewRequired, CancellationToken.None);
                if (completion is CompletionResult.RejectedStale or CompletionResult.RejectedConflict)
                    logger.LogWarning("Task {TaskId} result was rejected: {Result}", task.Id, completion);
                break;
            case TaskHandlerResult.Retryable r:
                await store.FailAsync(task.Id, workerId, task.FenceToken, r.Code, r.SafeDescription, true, CancellationToken.None);
                break;
            case TaskHandlerResult.Permanent p:
                await store.FailAsync(task.Id, workerId, task.FenceToken, p.Code, p.SafeDescription, false, CancellationToken.None);
                break;
        }
    }

    private async Task<TaskHandlerResult> ExecuteHandlerAsync(ClaimedTask task, CancellationToken ct)
    {
        if (!_handlers.TryGetValue(task.TaskType, out var type))
            return new TaskHandlerResult.Permanent("NO_HANDLER", "No handler is registered for this task type.");
        using var scope = scopes.CreateScope();
        var handler = (ITaskHandler)scope.ServiceProvider.GetRequiredService(type);
        var context = new TaskExecutionContext(task.Id, task.SessionId, task.PayloadReference, task.AttemptNumber, task.CorrelationId, scope.ServiceProvider);
        using (logger.BeginScope(new Dictionary<string, object> { ["TaskId"] = task.Id, ["CorrelationId"] = task.CorrelationId, ["TaskType"] = task.TaskType }))
            return await handler.ExecuteAsync(context, ct);
    }

    private async Task HeartbeatLoopAsync(string workerId, ClaimedTask task, CancellationTokenSource leaseLost, CancellationToken stop)
    {
        var interval = TimeSpan.FromSeconds(options.Value.HeartbeatIntervalSeconds);
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var alive = await scope.ServiceProvider.GetRequiredService<ITaskStore>()
                        .HeartbeatAsync(task.Id, workerId, task.FenceToken, stop);
                    if (!alive)
                    {
                        leaseLost.Cancel();
                        return;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A transient database error must not stop the heartbeat; if it persists the lease simply lapses.
                    logger.LogWarning("Heartbeat for task {TaskId} failed: {ExceptionType}", task.Id, ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) { /* execution finished */ }
    }

    private static async Task StopAsync(Task heartbeat, CancellationTokenSource stop)
    {
        await stop.CancelAsync();
        try { await heartbeat; } catch (OperationCanceledException) { }
    }
}
