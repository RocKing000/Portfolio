using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services;
using Kyc.API.Services.Liveness;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kyc.Tests.Integration;

/// <summary>
/// TEST ONLY. Barriers inside the database calls of the host, so that two requests can be made to overlap exactly: both have
/// read before either writes, or one is held while another runs from start to finish. Nothing waits on a clock.
/// </summary>
public sealed class DbGate
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private sealed class Barrier(int parties)
    {
        private int _left = parties;
        public int Taken = parties;
        public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Open { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Arrive() { if (Interlocked.Decrement(ref _left) == 0) Arrived.TrySetResult(); }
    }

    private Barrier? _save, _read;
    private int _failCommits;

    private static Task Pass(ref Barrier? slot, bool releaseWhenFull)
    {
        var barrier = Volatile.Read(ref slot);
        if (barrier is null || Interlocked.Decrement(ref barrier.Taken) < 0) return Task.CompletedTask;
        barrier.Arrive();
        if (releaseWhenFull && barrier.Arrived.Task.IsCompleted) barrier.Open.TrySetResult();
        return releaseWhenFull
            ? Task.WhenAny(barrier.Arrived.Task, barrier.Open.Task).WaitAsync(Limit)
            : barrier.Open.Task.WaitAsync(Limit);
    }

    /// <summary>The next <paramref name="parties"/> saves that write an attempt wait for each other.</summary>
    public void Rendezvous(int parties) { _meet = true; _save = new(parties); }

    /// <summary>Holds the next save that writes an attempt (or the next read of the attempts) until released.</summary>
    public (Task Arrived, Action Release) HoldSave() => Hold(ref _save);
    public (Task Arrived, Action Release) HoldRead() => Hold(ref _read);

    private bool _meet;

    private (Task, Action) Hold(ref Barrier? slot)
    {
        _meet = false;
        var barrier = new Barrier(1);
        slot = barrier;
        return (barrier.Arrived.Task.WaitAsync(Limit), () => barrier.Open.TrySetResult());
    }

    /// <summary>The next commit of a transaction that wrote an attempt fails, after its statements have run.</summary>
    public void FailNextCommit() => _failCommits = 1;

    public void Clear() { _save = _read = null; _failCommits = 0; }

    public IInterceptor[] Interceptors => [new Saves(this), new Reads(this), new Commits(this)];

    private static bool WritesAttempt(DbContext? db) =>
        db?.ChangeTracker.Entries<LivenessAttempt>().Any(e => e.State is EntityState.Added or EntityState.Modified) == true;

    private sealed class Saves(DbGate gate) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (WritesAttempt(data.Context)) await Pass(ref gate._save, gate._meet);
            return result;
        }
    }

    private sealed class Reads(DbGate gate) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (command.CommandText.StartsWith("SELECT", StringComparison.Ordinal)
                && command.CommandText.Contains("FROM [LivenessAttempts]", StringComparison.Ordinal))
                await Pass(ref gate._read, false);
            return result;
        }
    }

    private sealed class Commits(DbGate gate) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData data, InterceptionResult result, CancellationToken ct = default) =>
            WritesAttempt(data.Context) && Interlocked.Exchange(ref gate._failCommits, 0) == 1
                ? throw new InvalidOperationException("TEST: the commit failed.")
                : ValueTask.FromResult(result);
    }
}

public class ConcurrentAttemptFactory : KycApiFactory
{
    public DbGate Gate { get; } = new();
    public FakeClock Clock { get; } = new(DateTimeOffset.UtcNow.AddMinutes(-45));

    // Blink stays off, as in the other tests, which also leaves the batch challenge available. The product requires blink and
    // so refuses a batch start; the overlap with a batch start is checked for an installation that does not.
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["Liveness:Enabled"] = "true",
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s =>
        {
            s.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
            s.ConfigureDbContext<KycDbContext>(o => o.AddInterceptors(Gate.Interceptors));
        });
    }
}

/// <summary>
/// Requests that start an attempt at the same moment, or late. Whatever the order, one attempt is the current one, a request
/// that lost says so and leaves nothing behind, and nothing is added once the selfie step is over.
/// </summary>
public sealed class ConcurrentAttemptTests(ConcurrentAttemptFactory factory) : IClassFixture<ConcurrentAttemptFactory>
{
    private const int Repetitions = 20;

    private static string Url(Guid id, string tail) => $"/api/kyc/sessions/{id}/liveness/{tail}";
    private static Task<HttpResponseMessage> StartAsync(HttpClient c, Guid id) => c.PostAsync(Url(id, "stream"), null);
    private static Task<HttpResponseMessage> IssueAsync(HttpClient c, Guid id) => c.PostAsync(Url(id, "challenge"), null);
    private static async Task<LivenessStreamDto> ViewAsync(HttpResponseMessage r) => (await r.ReadAsync<LivenessStreamResult>()).Liveness;

    private static async Task<string> CodeAsync(HttpResponseMessage r) => r.IsSuccessStatusCode ? "OK"
        : (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()!;

    private static async Task<(Guid Id, HttpClient Client)> AtSelfieAsync(ConcurrentAttemptFactory host)
    {
        host.Gate.Clear();
        host.Processing.Outcome = "SUCCESS";
        host.Processing.ResetLiveness();
        var (state, client) = await host.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).EnsureSuccessStatusCode();
        return (state.Id, client);
    }

    private static async Task<LivenessStreamDto> CompleteAsync(ConcurrentAttemptFactory host, HttpClient c, Guid id, LivenessStreamDto view)
    {
        for (var sequence = view.NextSequence; sequence <= 40 && view.Outcome is null; sequence++)
        {
            var yaw = view.Instruction.EndsWith("left.") ? 0.4 : view.Instruction.EndsWith("right.") ? -0.4 : 0;
            host.Processing.LiveFrame = new(0, 1, 0.9, 0.2, 0, 0, yaw, 0, 120, 0, 100, [], null, 0.22);
            var image = new ByteArrayContent(ApiHelpers.Jpeg(4000 + sequence));
            image.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            var sent = await c.PostAsync(Url(id, $"stream/{view.ChallengeId}/frames"), new MultipartFormDataContent
            {
                { new StringContent(sequence.ToString()), "sequence" }, { image, "frame", "frame.jpg" },
            });
            view = await ViewAsync(sent);
        }
        Assert.NotNull(view.Outcome);
        return view;
    }

    private static async Task<T> WithDb<T>(ConcurrentAttemptFactory host, Func<KycDbContext, Task<T>> read)
    {
        using var scope = host.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    private static Task<List<LivenessAttempt>> AttemptsAsync(ConcurrentAttemptFactory host, Guid id) => WithDb(host, db =>
        db.LivenessAttempts.AsNoTracking().Where(a => a.KycSessionId == id).OrderBy(a => a.AttemptNumber).ToListAsync());

    /// <summary>
    /// Numbers run 1, 2, 3 with no gap or repeat, only the newest may be open, and every attempt has exactly the one record of
    /// having been started: a request that lost left neither an attempt nor an entry in the append-only trail.
    /// </summary>
    private static async Task AssertOneCurrentAsync(ConcurrentAttemptFactory host, Guid id, params LivenessAttemptState[] states)
    {
        var attempts = await AttemptsAsync(host, id);
        Assert.Equal(states, attempts.Select(a => a.State));
        Assert.Equal(Enumerable.Range(1, states.Length), attempts.Select(a => a.AttemptNumber));
        var issued = await WithDb(host, db => db.Set<KycSessionEvent>()
            .CountAsync(e => e.KycSessionId == id && e.EventType == KycEventType.LIVENESS_CHALLENGE_ISSUED));
        // A resumed stream records nothing, so there are never more records than attempts.
        Assert.Equal(states.Length, issued);
    }

    private static async Task<string[]> OverlapAsync(ConcurrentAttemptFactory host, params Func<Task<HttpResponseMessage>>[] requests)
    {
        host.Gate.Rendezvous(requests.Length);
        var responses = await Task.WhenAll(requests.Select(r => r()));
        host.Gate.Clear();
        var codes = new List<string>();
        foreach (var response in responses) codes.Add(await CodeAsync(response));
        return codes.Order(StringComparer.Ordinal).ToArray();
    }

    private static readonly string[] OneWinner = ["CONCURRENT_UPDATE", "OK"];

    [Fact]
    public async Task Two_streamed_starts_at_once_make_one_attempt()
    {
        for (var i = 0; i < Repetitions; i++)
        {
            var (id, client) = await AtSelfieAsync(factory);
            var codes = await OverlapAsync(factory, () => StartAsync(client, id), () => StartAsync(client, id));
            Assert.Equal(OneWinner, codes);
            await AssertOneCurrentAsync(factory, id, LivenessAttemptState.ISSUED);

            // Asking again resumes that attempt.
            Assert.Equal(1, (await ViewAsync(await StartAsync(client, id))).AttemptNumber);
            await AssertOneCurrentAsync(factory, id, LivenessAttemptState.ISSUED);
        }
    }

    [Fact]
    public async Task A_streamed_and_a_batch_start_at_once_make_one_attempt()
    {
        for (var i = 0; i < Repetitions; i++)
        {
            var (id, client) = await AtSelfieAsync(factory);
            var codes = await OverlapAsync(factory, () => StartAsync(client, id), () => IssueAsync(client, id));
            Assert.Equal(OneWinner, codes);
            await AssertOneCurrentAsync(factory, id, LivenessAttemptState.ISSUED);
        }
    }

    [Fact]
    public async Task Two_retries_at_once_make_one_new_attempt()
    {
        for (var i = 0; i < Repetitions; i++)
        {
            var (id, client) = await AtSelfieAsync(factory);
            (await StartAsync(client, id)).EnsureSuccessStatusCode();
            factory.Clock.Advance(TimeSpan.FromSeconds(80));

            var codes = await OverlapAsync(factory, () => StartAsync(client, id), () => StartAsync(client, id));
            Assert.Equal(OneWinner, codes);
            await AssertOneCurrentAsync(factory, id, LivenessAttemptState.EXPIRED, LivenessAttemptState.ISSUED);
            factory.Clock.Advance(TimeSpan.FromSeconds(-80));
        }
    }

    [Fact]
    public async Task A_start_overtaken_by_session_expiry_adds_nothing()
    {
        var (id, client) = await AtSelfieAsync(factory);
        var (arrived, release) = factory.Gate.HoldSave();
        var start = StartAsync(client, id);
        await arrived;

        using (var scope = factory.Services.CreateScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<IKycSessionService>().ExpireAsync(id, "test", default));
        release();

        Assert.Equal("CONCURRENT_UPDATE", await CodeAsync(await start));
        await AssertOneCurrentAsync(factory, id);
        Assert.NotEqual("OK", await CodeAsync(await StartAsync(client, id)));
    }

    [Fact]
    public async Task A_start_overtaken_by_completion_changes_nothing()
    {
        var (id, client) = await AtSelfieAsync(factory);
        var view = await ViewAsync(await StartAsync(client, id));

        // A second request for the same open attempt, held before it writes. (Time passes, so resuming it is a change.)
        factory.Clock.Advance(TimeSpan.FromSeconds(1));
        var (arrived, release) = factory.Gate.HoldSave();
        var late = StartAsync(client, id);
        await arrived;
        await CompleteAsync(factory, client, id, view);
        var finished = Assert.Single(await AttemptsAsync(factory, id));
        release();

        Assert.Equal("CONCURRENT_UPDATE", await CodeAsync(await late));
        await AssertOneCurrentAsync(factory, id, LivenessAttemptState.FINAL);
        var after = Assert.Single(await AttemptsAsync(factory, id));
        Assert.Equal((finished.EvidenceId, finished.Outcome, finished.ProgressJson), (after.EvidenceId, after.Outcome, after.ProgressJson));
    }

    /// <summary>
    /// The request has read the session at the selfie step, then stalls before reading the attempts. Meanwhile another request
    /// starts and finishes the check. The late one then sees a finished attempt, which looks like a reason to start the next.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_delayed_start_adds_no_attempt_after_the_selfie_step_is_over(bool batchIssue)
    {
        var (id, client) = await AtSelfieAsync(factory);

        var (arrived, release) = factory.Gate.HoldRead();
        var late = batchIssue ? IssueAsync(client, id) : StartAsync(client, id);
        await arrived;
        await CompleteAsync(factory, client, id, await ViewAsync(await StartAsync(client, id)));
        release();

        Assert.Equal("CONCURRENT_UPDATE", await CodeAsync(await late));
        await AssertOneCurrentAsync(factory, id, LivenessAttemptState.FINAL);
        var attempt = Assert.Single(await AttemptsAsync(factory, id));
        Assert.NotNull(attempt.EvidenceId);
    }

    [Fact]
    public async Task A_delayed_start_does_not_bring_back_an_older_attempt()
    {
        var (id, client) = await AtSelfieAsync(factory);
        (await StartAsync(client, id)).EnsureSuccessStatusCode();

        // Held while it is about to resume attempt 1; by the time it writes, attempt 2 exists.
        factory.Clock.Advance(TimeSpan.FromSeconds(1));
        var (arrived, release) = factory.Gate.HoldSave();
        var late = StartAsync(client, id);
        await arrived;
        factory.Clock.Advance(TimeSpan.FromSeconds(80));
        Assert.Equal(2, (await ViewAsync(await StartAsync(client, id))).AttemptNumber);
        release();

        Assert.Equal("CONCURRENT_UPDATE", await CodeAsync(await late));
        await AssertOneCurrentAsync(factory, id, LivenessAttemptState.EXPIRED, LivenessAttemptState.ISSUED);
        Assert.Equal(2, (await ViewAsync(await StartAsync(client, id))).AttemptNumber);
        factory.Clock.Advance(TimeSpan.FromSeconds(-81));
    }

    /// <summary>The other way an attempt comes to be: a photograph sent straight to a person.</summary>
    [Fact]
    public async Task A_start_and_a_request_for_a_person_at_once_leave_one_attempt()
    {
        for (var i = 0; i < Repetitions; i++)
        {
            var (id, client) = await AtSelfieAsync(factory);
            var photo = new ByteArrayContent(ApiHelpers.Jpeg(5001 + i));
            photo.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            var form = new MultipartFormDataContent { { photo, "frame", "frame.jpg" } };

            var codes = await OverlapAsync(factory, () => StartAsync(client, id), () => client.PostAsync(Url(id, "assist"), form));
            Assert.Equal(OneWinner, codes);

            var attempt = Assert.Single(await AttemptsAsync(factory, id));
            var selfies = await WithDb(factory, db => db.CapturedEvidence.AsNoTracking()
                .Where(e => e.KycSessionId == id && e.EvidenceType == EvidenceType.SELFIE).Select(e => e.Id).ToListAsync());
            // Either the start won (an open attempt, no photograph kept) or the request for a person did (closed, with its own).
            if (attempt.State == LivenessAttemptState.ISSUED) Assert.Empty(selfies);
            else Assert.Equal(attempt.EvidenceId, Assert.Single(selfies));
        }
    }

    [Fact]
    public async Task A_start_overtaken_by_a_batch_submission_adds_nothing()
    {
        var (id, client) = await AtSelfieAsync(factory);
        var challenge = (await (await IssueAsync(client, id)).ReadAsync<LivenessChallengeDto>()).ChallengeId;

        // A streamed start would set the batch challenge aside and open attempt 2; the batch is submitted before it writes.
        var (arrived, release) = factory.Gate.HoldSave();
        var late = StartAsync(client, id);
        await arrived;
        var form = new MultipartFormDataContent();
        for (var i = 0; i < 6; i++)
        {
            var frame = new ByteArrayContent(ApiHelpers.Jpeg(3000 + i));
            frame.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            form.Add(frame, "frames", $"f{i}.jpg");
        }
        (await client.PostAsync(Url(id, $"challenge/{challenge}/frames"), form)).EnsureSuccessStatusCode();
        release();

        Assert.Equal("CONCURRENT_UPDATE", await CodeAsync(await late));
        await AssertOneCurrentAsync(factory, id, LivenessAttemptState.FINAL);
    }

    [Fact]
    public async Task A_start_whose_commit_fails_leaves_nothing_and_the_overlapping_one_succeeds()
    {
        var (id, client) = await AtSelfieAsync(factory);
        factory.Gate.FailNextCommit();
        Assert.Equal("INTERNAL_ERROR", await CodeAsync(await StartAsync(client, id)));
        await AssertOneCurrentAsync(factory, id);

        factory.Gate.FailNextCommit();
        var codes = await OverlapAsync(factory, () => StartAsync(client, id), () => StartAsync(client, id));
        Assert.Equal(["INTERNAL_ERROR", "OK"], codes);
        await AssertOneCurrentAsync(factory, id, LivenessAttemptState.ISSUED);
    }
}
