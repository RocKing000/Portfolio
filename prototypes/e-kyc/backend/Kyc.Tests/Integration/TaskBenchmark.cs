using System.Diagnostics;
using System.Text.Json;
using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Services.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>
/// Measures the task foundation (not OCR). Skipped unless EKYC_TASK_BENCH=1 so the normal suite stays fast and deterministic.
/// Results are written to the file named by EKYC_TASK_BENCH_OUT (default: task-benchmark.json in the temp folder).
/// Timings depend on the machine and on whatever else it is running; record the load next to any figure you quote.
/// </summary>
public class TaskBenchmark(TaskCoordinatorFactory factory) : IClassFixture<TaskCoordinatorFactory>
{
    private static double Pct(List<double> v, double p)
    {
        var s = v.OrderBy(x => x).ToList();
        return s.Count == 0 ? 0 : s[Math.Min(s.Count - 1, (int)Math.Ceiling(p * s.Count) - 1)];
    }

    private static object Stats(List<double> v) => new { n = v.Count, medianMs = Math.Round(Pct(v, .5), 1), p95Ms = Math.Round(Pct(v, .95), 1), maxMs = Math.Round(v.Max(), 1) };

    [Fact]
    public async Task Measure_task_foundation()
    {
        if (Environment.GetEnvironmentVariable("EKYC_TASK_BENCH") != "1") return;

        var count = int.Parse(Environment.GetEnvironmentVariable("EKYC_TASK_BENCH_COUNT") ?? "200");
        var proc = Process.GetCurrentProcess();
        var memBefore = proc.WorkingSet64 / 1048576.0;
        var cpuBefore = proc.TotalProcessorTime;

        // Worker start-up: time from host creation until the worker is registered and available.
        var swStart = Stopwatch.StartNew();
        using (var warm = factory.Services.CreateScope()) _ = warm.ServiceProvider.GetRequiredService<KycDbContext>();
        double workerReadyMs;
        while (true)
        {
            using var s = factory.Services.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<KycDbContext>();
            if (await db.TaskWorkers.AnyAsync()) { workerReadyMs = swStart.Elapsed.TotalMilliseconds; break; }
            await Task.Delay(20);
        }

        // 1. Submission latency (sequential, each in its own scope as an API request would be).
        var submitMs = new List<double>();
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            using var scope = factory.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ITaskStore>();
            var sw = Stopwatch.StartNew();
            var r = await store.SubmitAsync(new SubmitTaskRequest(TaskTypes.Diagnostic, $"bench-{Guid.NewGuid():N}", null, "diag:ok"), default);
            submitMs.Add(sw.Elapsed.TotalMilliseconds);
            ids.Add(r.TaskId);
        }

        // 2. Drain: wait until every task is COMPLETED, then derive queue / claim / completion latencies from the recorded timestamps.
        var drain = Stopwatch.StartNew();
        while (drain.Elapsed < TimeSpan.FromMinutes(5))
        {
            using var s = factory.Services.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<KycDbContext>();
            if (await db.WorkTasks.CountAsync(t => ids.Contains(t.Id) && t.Status == WorkTaskStatus.COMPLETED) == count) break;
            await Task.Delay(50);
        }
        var drainMs = drain.Elapsed.TotalMilliseconds;

        List<WorkTask> tasks;
        using (var s = factory.Services.CreateScope())
            tasks = await s.ServiceProvider.GetRequiredService<KycDbContext>().WorkTasks.AsNoTracking().Where(t => ids.Contains(t.Id)).ToListAsync();
        Assert.All(tasks, t => Assert.Equal(WorkTaskStatus.COMPLETED, t.Status));
        var queueToStart = tasks.Select(t => (t.StartedAt!.Value - t.CreatedAt).TotalMilliseconds).ToList();
        var runToDone = tasks.Select(t => (t.CompletedAt!.Value - t.StartedAt!.Value).TotalMilliseconds).ToList();

        // 3. Single-task round trip on an idle queue.
        var roundTrip = new List<double>();
        for (var i = 0; i < 20; i++)
        {
            using var scope = factory.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ITaskStore>();
            var sw = Stopwatch.StartNew();
            var r = await store.SubmitAsync(new SubmitTaskRequest(TaskTypes.Diagnostic, $"rt-{Guid.NewGuid():N}", null, "diag:ok"), default);
            while (true)
            {
                using var s = factory.Services.CreateScope();
                var t = await s.ServiceProvider.GetRequiredService<KycDbContext>().WorkTasks.AsNoTracking().FirstAsync(x => x.Id == r.TaskId);
                if (t.Status == WorkTaskStatus.COMPLETED) break;
                await Task.Delay(5);
            }
            roundTrip.Add(sw.Elapsed.TotalMilliseconds);
        }

        // 4. Query overhead of the claim path on an empty queue and of the monitoring summary.
        var emptyClaim = new List<double>();
        var summaryMs = new List<double>();
        for (var i = 0; i < 30; i++)
        {
            using var scope = factory.Services.CreateScope();
            var sw = Stopwatch.StartNew();
            await scope.ServiceProvider.GetRequiredService<ITaskStore>().ClaimAsync("bench-probe", 4, [TaskTypes.Diagnostic], default);
            emptyClaim.Add(sw.Elapsed.TotalMilliseconds);
            sw.Restart();
            await scope.ServiceProvider.GetRequiredService<ITaskMonitoringService>().GetSummaryAsync(default);
            summaryMs.Add(sw.Elapsed.TotalMilliseconds);
        }

        // 5. Recovery after a worker crash: a task is claimed by a "worker" that then never reports (lease 5 s in this host,
        //    recovery sweep every 10 s by default); time until the live coordinator has re-run and completed it.
        double recoveryMs;
        {
            using var scope = factory.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ITaskStore>();
            var r = await store.SubmitAsync(new SubmitTaskRequest(TaskTypes.Diagnostic, $"crash-{Guid.NewGuid():N}", null, "diag:ok", Priority: 100), default);
            var sw = Stopwatch.StartNew();
            // Claim it before the live coordinator can (it polls every 100 ms); retry until the crashed worker wins the race.
            IReadOnlyList<ClaimedTask> mine = [];
            while (mine.Count == 0 && sw.Elapsed < TimeSpan.FromSeconds(5))
                mine = await store.ClaimAsync("crashed-worker", 1, [TaskTypes.Diagnostic], default);
            sw.Restart();
            while (sw.Elapsed < TimeSpan.FromMinutes(2))
            {
                using var s = factory.Services.CreateScope();
                var t = await s.ServiceProvider.GetRequiredService<KycDbContext>().WorkTasks.AsNoTracking().FirstAsync(x => x.Id == r.TaskId);
                if (t.Status == WorkTaskStatus.COMPLETED) break;
                await Task.Delay(50);
            }
            recoveryMs = sw.Elapsed.TotalMilliseconds;
        }

        proc.Refresh();
        var result = new
        {
            measuredAt = DateTimeOffset.UtcNow,
            machine = new { logicalCpus = Environment.ProcessorCount, note = "shared Windows laptop; other workloads were running" },
            configuration = new { pollingMs = 100, workerConcurrency = 2, maxClaimPerCycle = 4, note = "test host: polling 100 ms (production default 1000 ms)" },
            workerReadyMs = Math.Round(workerReadyMs),
            submit = Stats(submitMs),
            queueWaitUntilStarted = Stats(queueToStart),
            handlerPlusCompletion = Stats(runToDone),
            idleRoundTrip = Stats(roundTrip),
            emptyClaimQuery = Stats(emptyClaim),
            monitoringSummary = Stats(summaryMs),
            recoveryAfterWorkerCrashMs = Math.Round(recoveryMs),
            drain = new { tasks = count, totalMs = Math.Round(drainMs), tasksPerSecond = Math.Round(count / (drainMs / 1000), 1) },
            testHostProcess = new
            {
                workingSetMiBBefore = Math.Round(memBefore, 1), workingSetMiBAfter = Math.Round(proc.WorkingSet64 / 1048576.0, 1),
                peakWorkingSetMiB = Math.Round(proc.PeakWorkingSet64 / 1048576.0, 1),
                cpuSecondsDuringRun = Math.Round((proc.TotalProcessorTime - cpuBefore).TotalSeconds, 1),
            },
        };
        var path = Environment.GetEnvironmentVariable("EKYC_TASK_BENCH_OUT") ?? Path.Combine(Path.GetTempPath(), "task-benchmark.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
    }
}
