using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Kyc.Tests.Integration;

/// <summary>
/// TEST ONLY. Parks the host's own task coordinator at its claim statement, so that a test can play another worker without
/// racing it. The coordinator polls on one loop: once that loop is parked here, it can claim nothing until released.
/// </summary>
public sealed class ClaimGate : DbCommandInterceptor
{
    private sealed record Hold(string Worker, TaskCompletionSource Parked, TaskCompletionSource Open);
    private Hold? _hold;

    /// <summary>Returns once the coordinator is parked. Only <paramref name="worker"/> can claim until the result is disposed.</summary>
    public async Task<IDisposable> OnlyAsync(string worker)
    {
        var hold = new Hold(worker, new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously));
        Volatile.Write(ref _hold, hold);
        var release = new Release(this, hold);
        try { await hold.Parked.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
        catch { release.Dispose(); throw; }
        return release;
    }

    private sealed class Release(ClaimGate gate, Hold hold) : IDisposable
    {
        public void Dispose()
        {
            Interlocked.CompareExchange(ref gate._hold, null, hold);
            hold.Open.TrySetResult();
        }
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
        CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _hold) is { } hold && command.CommandText.Contains("WITH due AS", StringComparison.Ordinal)
            && !Equals(command.Parameters["@worker"].Value, hold.Worker))
        {
            hold.Parked.TrySetResult();
            await hold.Open.Task.WaitAsync(ct);
        }
        return result;
    }
}
