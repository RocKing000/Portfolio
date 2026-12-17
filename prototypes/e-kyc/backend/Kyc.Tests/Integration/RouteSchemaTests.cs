using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>
/// The invariants of the document-routing schema (migration DocumentRouting), proved against the throw-away database the test
/// host creates for itself (its name is generated per run; nothing else is touched). Synthetic rows only.
/// </summary>
public sealed class RouteSchemaTests(KycApiFactory factory) : IClassFixture<KycApiFactory>
{
    private const string Req = "identity-document";

    private async Task<(IServiceScope Scope, KycDbContext Db, Guid Session)> StartAsync()
    {
        var (state, _) = await factory.NewSessionAsync();
        var scope = factory.Services.CreateScope();
        return (scope, scope.ServiceProvider.GetRequiredService<KycDbContext>(), state.Id);
    }

    private static CapturedEvidence Evidence(Guid session, EvidenceType type = EvidenceType.DOCUMENT_INTAKE) => new()
    {
        Id = Guid.NewGuid(), KycSessionId = session, EvidenceType = type, StorageKey = "synthetic/" + Guid.NewGuid(), ContentType = "image/jpeg",
        SizeBytes = 1, Sha256 = new string('A', 64), IsCurrent = true, CapturedAt = DateTimeOffset.UtcNow,
    };

    private static DocumentIdentificationAttempt Attempt(Guid session, Guid evidence, int seq, bool completed, string req = Req) => new()
    {
        Id = Guid.NewGuid(), KycSessionId = session, RequirementKey = req, EvidenceId = evidence, EvidenceSha256 = new string('A', 64),
        AttemptSeq = seq, Operation = "INTAKE", IsCompleted = completed, Outcome = completed ? "IDENTIFIED" : null,
        TechnicalFailure = completed ? null : "TIMEOUT", DocumentType = completed ? "PAN" : null, PageRole = completed ? "FRONT" : null,
        SnapshotHash = new string('a', 64), RouteCatalogueVersion = "routes/1", RouteCatalogueHash = new string('b', 64), CreatedAt = DateTimeOffset.UtcNow,
    };

    private static DocumentRouteSelection Selection(Guid session, Guid attempt, Guid evidence, int seq, DocumentRouteSelection? prev = null, string req = Req) => new()
    {
        Id = Guid.NewGuid(), KycSessionId = session, RequirementKey = req, Seq = seq, PrevSeq = prev?.Seq, SupersedesSelectionId = prev?.Id,
        DocumentType = "PAN", IdentificationAttemptId = attempt, PrimaryEvidenceId = evidence, Operation = "INTAKE", CreatedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>A completed attempt on new evidence, ready to establish a selection.</summary>
    private static async Task<(CapturedEvidence Evidence, DocumentIdentificationAttempt Attempt)> CompletedAsync(KycDbContext db, Guid session, string req = Req)
    {
        var ev = Evidence(session);
        db.CapturedEvidence.Add(ev);
        var at = Attempt(session, ev.Id, 1, true, req);
        db.IdentificationAttempts.Add(at);
        await db.SaveChangesAsync();
        return (ev, at);
    }

    private static async Task<DocumentRouteSelection> AddAsync(KycDbContext db, Guid session, int seq, DocumentRouteSelection? prev = null, string req = Req)
    {
        var (ev, at) = await CompletedAsync(db, session, req);
        var s = Selection(session, at.Id, ev.Id, seq, prev, req);
        db.RouteSelections.Add(s);
        await db.SaveChangesAsync();
        return s;
    }

    /// <summary>The change is made in a context of its own, so the refusal comes from the database and not from EF's tracking.</summary>
    private async Task RefusedAsync(KycDbContext _, Action<KycDbContext> change)
    {
        using var scope = factory.Services.CreateScope();
        var fresh = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        change(fresh);
        await Assert.ThrowsAnyAsync<DbUpdateException>(() => fresh.SaveChangesAsync());
    }

    [Fact]
    public async Task A_linear_chain_of_selections_is_accepted_and_the_current_one_is_the_highest_Seq()
    {
        var (scope, db, session) = await StartAsync();
        using var _ = scope;
        var root = await AddAsync(db, session, 1);
        var second = await AddAsync(db, session, 2, root);
        var third = await AddAsync(db, session, 3, second);
        var current = await db.RouteSelections.Where(s => s.KycSessionId == session && s.RequirementKey == Req).OrderByDescending(s => s.Seq).FirstAsync();
        Assert.Equal(third.Id, current.Id);
    }

    [Fact]
    public async Task There_is_one_root_and_no_fork_and_no_skipped_or_foreign_predecessor()
    {
        var (scope, db, session) = await StartAsync();
        using var _ = scope;
        var root = await AddAsync(db, session, 1);
        var second = await AddAsync(db, session, 2, root);

        var (e1, a1) = await CompletedAsync(db, session);
        await RefusedAsync(db, c => c.RouteSelections.Add(Selection(session, a1.Id, e1.Id, 1)));                    // a second root
        var (e2, a2) = await CompletedAsync(db, session);
        await RefusedAsync(db, c => c.RouteSelections.Add(Selection(session, a2.Id, e2.Id, 2, root)));             // a fork (two Seq 2)
        var (e3, a3) = await CompletedAsync(db, session);
        await RefusedAsync(db, c => c.RouteSelections.Add(Selection(session, a3.Id, e3.Id, 3, root)));             // skips Seq 2: PrevSeq must be Seq-1 and name that row
        var (e4, a4) = await CompletedAsync(db, session);
        var wrongSeq = Selection(session, a4.Id, e4.Id, 3, second); wrongSeq.PrevSeq = 1;                            // names Seq 2's row but claims Seq 1
        await RefusedAsync(db, c => c.RouteSelections.Add(wrongSeq));
        var (e5, a5) = await CompletedAsync(db, session);
        var rootWithPredecessor = Selection(session, a5.Id, e5.Id, 1, root, "other-requirement");                    // predecessor of another requirement
        await RefusedAsync(db, c => c.RouteSelections.Add(rootWithPredecessor));
        var (e6, a6) = await CompletedAsync(db, session);
        var selfLoop = Selection(session, a6.Id, e6.Id, 2); selfLoop.SupersedesSelectionId = selfLoop.Id; selfLoop.PrevSeq = 1;
        await RefusedAsync(db, c => c.RouteSelections.Add(selfLoop));                                              // no cycle can name a row that does not yet exist
    }

    [Fact]
    public async Task A_selection_cannot_supersede_a_selection_of_another_session()
    {
        var (scope, db, session) = await StartAsync();
        using var _ = scope;
        var (_, db2, other) = await StartAsync();
        var theirs = await AddAsync(db2, other, 1);
        var (ev, at) = await CompletedAsync(db, session);
        await RefusedAsync(db, c => c.RouteSelections.Add(Selection(session, at.Id, ev.Id, 2, theirs)));
    }

    [Fact]
    public async Task One_completed_identification_establishes_at_most_one_selection()
    {
        var (scope, db, session) = await StartAsync();
        using var _ = scope;
        var (ev, at) = await CompletedAsync(db, session);
        db.RouteSelections.Add(Selection(session, at.Id, ev.Id, 1));
        await db.SaveChangesAsync();
        await RefusedAsync(db, c => c.RouteSelections.Add(Selection(session, at.Id, ev.Id, 2, db.RouteSelections.Local.First())));
    }

    [Fact]
    public async Task Retries_are_allowed_after_technical_failures_but_only_one_attempt_can_be_a_completed_outcome()
    {
        var (scope, db, session) = await StartAsync();
        using var _ = scope;
        var ev = Evidence(session);
        db.CapturedEvidence.Add(ev);
        db.IdentificationAttempts.AddRange(Attempt(session, ev.Id, 1, false), Attempt(session, ev.Id, 2, false));
        await db.SaveChangesAsync();
        db.IdentificationAttempts.Add(Attempt(session, ev.Id, 3, true));
        await db.SaveChangesAsync();

        await RefusedAsync(db, c => c.IdentificationAttempts.Add(Attempt(session, ev.Id, 4, true)));   // a second completed outcome
        await RefusedAsync(db, c => c.IdentificationAttempts.Add(Attempt(session, ev.Id, 3, false)));  // the same attempt number twice
        var neither = Attempt(session, ev.Id, 5, false); neither.TechnicalFailure = null;
        await RefusedAsync(db, c => c.IdentificationAttempts.Add(neither));                              // neither an outcome nor a failure
        var both = Attempt(session, ev.Id, 6, true); both.TechnicalFailure = "TIMEOUT";
        await RefusedAsync(db, c => c.IdentificationAttempts.Add(both));                                 // a technical failure is never an outcome
    }

    [Theory]
    [InlineData("DocumentRouteSelections")]
    [InlineData("DocumentIdentificationAttempts")]
    [InlineData("CaptureRequests")]
    public async Task The_routing_tables_are_append_only_in_the_database_itself(string table)
    {
        var (scope, db, session) = await StartAsync();
        using var _ = scope;
        var root = await AddAsync(db, session, 1);
        db.CaptureRequests.Add(new CaptureRequest { Id = Guid.NewGuid(), KycSessionId = session, IdempotencyKey = "k-" + Guid.NewGuid(), RequestHash = new string('c', 64),
            Operation = "INTAKE", ResponseStatus = 200, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        var update = await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync($"UPDATE [{table}] SET [CreatedAt] = SYSDATETIMEOFFSET()"));
        Assert.Contains("append-only", update.ToString());
        var delete = await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync($"DELETE FROM [{table}]"));
        // A row that something references is refused by the foreign key before the trigger runs; either way it is refused.
        Assert.True(delete.ToString().Contains("append-only") || delete.ToString().Contains("REFERENCE constraint"), delete.ToString());
        Assert.NotNull(root);
    }

    [Fact]
    public async Task A_capture_request_key_is_unique_per_session_and_may_repeat_across_sessions()
    {
        var (scope, db, session) = await StartAsync();
        using var _ = scope;
        CaptureRequest Make(Guid s, string key) => new() { Id = Guid.NewGuid(), KycSessionId = s, IdempotencyKey = key, RequestHash = new string('c', 64),
            Operation = "INTAKE", ResponseStatus = 200, CreatedAt = DateTimeOffset.UtcNow };
        db.CaptureRequests.Add(Make(session, "same-key"));
        await db.SaveChangesAsync();
        await RefusedAsync(db, c => c.CaptureRequests.Add(Make(session, "same-key")));
        var (scope2, db2, other) = await StartAsync();
        using var __ = scope2;
        db2.CaptureRequests.Add(Make(other, "same-key"));
        await db2.SaveChangesAsync();
    }

    [Fact]
    public async Task Existing_rows_stay_on_the_legacy_path_because_every_new_reference_is_nullable()
    {
        var (scope, db, session) = await StartAsync();
        using var _ = scope;
        var legacy = Evidence(session, EvidenceType.DOCUMENT_FRONT);
        db.CapturedEvidence.Add(legacy);
        await db.SaveChangesAsync();
        var row = await db.CapturedEvidence.AsNoTracking().SingleAsync(e => e.Id == legacy.Id);
        Assert.Null(row.RouteSelectionId);
        Assert.Null(row.IdentificationAttemptId);
        var versions = await db.WorkflowVersions.AsNoTracking().ToListAsync();
        Assert.All(versions, v => Assert.True(v.RoutingMode is null && v.CompatibilityContract is null));
    }

    [Fact]
    public async Task Neutral_intake_evidence_is_stored_as_text_without_a_schema_change()
    {
        var (scope, db, session) = await StartAsync();
        using var _ = scope;
        var intake = Evidence(session);
        db.CapturedEvidence.Add(intake);
        await db.SaveChangesAsync();
        var stored = await db.Database.SqlQuery<string>($"SELECT [EvidenceType] AS [Value] FROM [CapturedEvidence] WHERE [Id] = {intake.Id}").SingleAsync();
        Assert.Equal("DOCUMENT_INTAKE", stored);
    }
}
