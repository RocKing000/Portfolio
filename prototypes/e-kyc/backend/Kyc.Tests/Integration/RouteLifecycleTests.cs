using System.Security.Cryptography;
using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Identification;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>
/// The three capture operations of an identified journey against a real database, with a scripted identification service
/// (every answer here is labelled by the test; nothing is identified by real OCR). Synthetic bytes only.
/// </summary>
public sealed class RouteLifecycleTests(KycApiFactory factory) : IClassFixture<KycApiFactory>
{
    private const string Req = "identity-document";
    private static readonly string[] AllTypes = ["AADHAAR", "PAN", "PASSPORT"];

    /// <summary>Answers by the first byte of the image: the test decides what each "image" is.</summary>
    private sealed class Scripted : IIdentificationClient
    {
        public Func<IdentifyInput, Task<IdentifyResult>>? Hook;
        public List<IdentifyInput> Seen { get; } = [];
        public async Task<IdentifyResult> IdentifyAsync(IdentifyInput input, CancellationToken ct = default)
        {
            lock (Seen) Seen.Add(input);
            if (Hook is not null) return await Hook(input);
            return Answer(input.Image[0], input);
        }
    }

    // first byte → what the service "reads"
    private const byte AadhaarFront = 1, AadhaarBack = 2, PanFront = 3, PassportInfo = 4, PassportAddress = 5, Unsure = 6, Down = 7, Garbage = 8;

    private static IdentifyResult Answer(byte kind, IdentifyInput input)
    {
        IdentifyResult Ok(string type, string role) =>
            new() { Outcome = IdentifyOutcome.IDENTIFIED, DocumentType = type, PageRole = role, TypeBasis = "CLASSIFIER", Confidence = 1.0, Provider = "scripted" };
        var read = kind switch
        {
            AadhaarFront => ("AADHAAR", "FRONT"), AadhaarBack => ("AADHAAR", "BACK"), PanFront => ("PAN", "FRONT"),
            PassportInfo => ("PASSPORT", "INFO_PAGE"), PassportAddress => ("PASSPORT", "ADDRESS_PAGE"), _ => (null, null),
        };
        if (kind == Down) return IdentifyResult.Technical(IdentifyTechnicalFailure.UNAVAILABLE);
        if (kind == Unsure) return new() { Outcome = IdentifyOutcome.UNCERTAIN_TYPE };
        if (read.Item1 is null) return new() { Outcome = IdentifyOutcome.UNSUPPORTED_DOCUMENT };
        // The service answers only within what the request permitted and asked for, as the real one does.
        if (!input.PermittedRoles.TryGetValue(read.Item1, out var roles)) return new() { Outcome = IdentifyOutcome.NOT_ACCEPTED_BY_WORKFLOW, DocumentType = read.Item1 };
        if (input.Operation == IdentifyOperation.ADDITIONAL_PAGE)
            return read.Item1 != input.ExpectedForAdditionalPage!.DocumentType ? new() { Outcome = IdentifyOutcome.PAGE_TYPE_MISMATCH, DocumentType = read.Item1 }
                : read.Item2 != input.ExpectedForAdditionalPage.Role ? new() { Outcome = IdentifyOutcome.PAGE_ROLE_MISMATCH, DocumentType = read.Item1, PageRole = read.Item2 }
                : Ok(read.Item1, read.Item2!);
        if (!roles.Contains(read.Item2!)) return new() { Outcome = IdentifyOutcome.ROLE_NOT_IN_ROUTE, DocumentType = read.Item1, PageRole = read.Item2 };
        return read.Item2 != roles[0] ? new() { Outcome = IdentifyOutcome.PRIMARY_PAGE_REQUIRED, DocumentType = read.Item1, PageRole = read.Item2 } : Ok(read.Item1, read.Item2!);
    }

    private static byte[] Img(byte kind) { var b = RandomNumberGenerator.GetBytes(64); b[0] = kind; return b; }

    private sealed class Ctx(IServiceScope scope, KycDbContext db, Guid session, Scripted client)
    {
        public KycDbContext Db => db; public Guid Session => session; public Scripted Client => client;
        public RouteLifecycleService Service => new(db, client, scope.ServiceProvider.GetRequiredService<IEvidenceStorage>(), TimeProvider.System);
        public Ctx Another() { var s = factory0!.Services.CreateScope(); return new(s, s.ServiceProvider.GetRequiredService<KycDbContext>(), session, client); }
        public static KycApiFactory? factory0;
    }

    private async Task<Ctx> StartAsync()
    {
        Ctx.factory0 = factory;
        var (state, _) = await factory.NewSessionAsync();
        var scope = factory.Services.CreateScope();
        return new(scope, scope.ServiceProvider.GetRequiredService<KycDbContext>(), state.Id, new Scripted());
    }

    private static RouteRequest Req_(Ctx c, byte[] image, string? key = null, IReadOnlyList<string>? candidates = null) =>
        new(c.Session, Req, candidates ?? AllTypes, new string('a', 64), key ?? Guid.NewGuid().ToString("N"), image, "image/jpeg", "jpg");

    private static Task<LifecycleResult> Primary(Ctx c, byte kind, string? key = null) => c.Service.SubmitPrimaryPageAsync(Req_(c, Img(kind), key), default);
    private static Task<LifecycleResult> More(Ctx c, byte kind, string? key = null) => c.Service.SubmitAdditionalPageAsync(Req_(c, Img(kind), key), default);

    private static async Task<EffectiveRouteState> StateAsync(Ctx c)
    {
        var (scope, db) = factory0Scope(c);
        using (scope) return await EffectiveRoute.LoadAsync(db, c.Session, Req, default);
    }
    private static (IServiceScope, KycDbContext) factory0Scope(Ctx c) { var s = Ctx.factory0!.Services.CreateScope(); return (s, s.ServiceProvider.GetRequiredService<KycDbContext>()); }

    // ------------------------------------------------------------------------------------------------ the three routes

    [Fact]
    public async Task Aadhaar_needs_front_then_back_and_is_complete_only_then()
    {
        var c = await StartAsync();
        var first = await Primary(c, AadhaarFront);
        Assert.Equal((LifecycleStatus.ESTABLISHED, "AADHAAR"), (first.Status, first.DocumentType));
        Assert.Equal(["BACK"], first.MissingPages);
        Assert.False((await StateAsync(c)).Complete);

        var second = await More(c, AadhaarBack);
        Assert.Equal(LifecycleStatus.PAGE_ACCEPTED, second.Status);
        var state = await StateAsync(c);
        Assert.True(state.Complete);
        Assert.Equal(first.SelectionId, second.SelectionId);                       // an additional page never creates a selection
        Assert.Equal(1, await c.Db.RouteSelections.CountAsync(s => s.KycSessionId == c.Session));
    }

    [Fact]
    public async Task Pan_is_complete_with_its_single_page()
    {
        var c = await StartAsync();
        var r = await Primary(c, PanFront);
        Assert.Equal(("PAN", true), (r.DocumentType, (await StateAsync(c)).Complete));
        Assert.Empty(r.MissingPages);
        Assert.Equal(LifecycleStatus.REFUSED, (await More(c, PanFront)).Status);     // nothing further is expected
    }

    [Fact]
    public async Task Passport_needs_the_info_page_then_the_address_page()
    {
        var c = await StartAsync();
        var r = await Primary(c, PassportInfo);
        Assert.Equal(["ADDRESS_PAGE"], r.MissingPages);
        Assert.Equal(LifecycleStatus.PAGE_ACCEPTED, (await More(c, PassportAddress)).Status);
        Assert.True((await StateAsync(c)).Complete);
    }

    // ------------------------------------------------------------------------------------------------ refusals

    [Theory]
    [InlineData(AadhaarBack, "PRIMARY_PAGE_REQUIRED")]
    [InlineData(PassportAddress, "PRIMARY_PAGE_REQUIRED")]
    [InlineData(Unsure, "UNCERTAIN_TYPE")]
    [InlineData(Garbage, "UNSUPPORTED_DOCUMENT")]
    public async Task Only_an_identified_primary_page_creates_a_route(byte kind, string code)
    {
        var c = await StartAsync();
        var r = await Primary(c, kind);
        Assert.Equal((LifecycleStatus.REFUSED, code), (r.Status, r.Code));
        var state = await StateAsync(c);
        Assert.False(state.HasRoute);
        Assert.Equal(0, await c.Db.RouteSelections.CountAsync(s => s.KycSessionId == c.Session));
        // the page was kept (preserved captures) as neutral evidence that satisfies nothing
        var kept = await c.Db.CapturedEvidence.SingleAsync(e => e.Id == r.EvidenceId);
        Assert.Equal((EvidenceType.DOCUMENT_INTAKE, false, null), (kept.EvidenceType, kept.IsCurrent, kept.RouteSelectionId));
        Assert.True(await c.Db.IdentificationAttempts.AnyAsync(a => a.EvidenceId == kept.Id && a.IsCompleted && a.Outcome == code));
    }

    [Fact]
    public async Task A_type_the_workflow_does_not_accept_is_refused_by_name()
    {
        var c = await StartAsync();
        var r = await c.Service.SubmitPrimaryPageAsync(Req_(c, Img(PanFront), candidates: ["AADHAAR"]), default);
        Assert.Equal((LifecycleStatus.REFUSED, "NOT_ACCEPTED_BY_WORKFLOW"), (r.Status, r.Code));
    }

    [Fact]
    public async Task A_technical_failure_creates_nothing_and_leaves_the_applicant_free_to_try_again()
    {
        var c = await StartAsync();
        var down = await Primary(c, Down);
        Assert.Equal((LifecycleStatus.TECHNICAL_FAILURE, "UNAVAILABLE"), (down.Status, down.Code));
        Assert.False((await StateAsync(c)).HasRoute);
        var attempt = await c.Db.IdentificationAttempts.SingleAsync(a => a.EvidenceId == down.EvidenceId);
        Assert.False(attempt.IsCompleted);
        Assert.Equal("UNAVAILABLE", attempt.TechnicalFailure);
        Assert.Equal(LifecycleStatus.ESTABLISHED, (await Primary(c, PanFront)).Status);
    }

    [Theory]
    [InlineData(AadhaarFront, "PAGE_ROLE_MISMATCH")]      // the same page again
    [InlineData(PanFront, "NOT_ACCEPTED_BY_WORKFLOW")]    // another document
    [InlineData(PassportInfo, "NOT_ACCEPTED_BY_WORKFLOW")]
    [InlineData(Unsure, "UNCERTAIN_TYPE")]
    public async Task A_wrong_or_uncertain_additional_page_is_refused_and_the_route_is_unchanged(byte kind, string code)
    {
        var c = await StartAsync();
        var first = await Primary(c, AadhaarFront);
        var r = await More(c, kind);
        Assert.Equal((LifecycleStatus.REFUSED, code), (r.Status, r.Code));
        var state = await StateAsync(c);
        Assert.Equal(first.SelectionId, state.Selection!.Id);
        Assert.Equal(["BACK"], state.MissingRoles);
        Assert.Equal(1, await c.Db.RouteSelections.CountAsync(s => s.KycSessionId == c.Session));
    }

    [Fact]
    public async Task An_additional_page_with_no_route_is_refused()
    {
        var c = await StartAsync();
        Assert.Equal("NO_ROUTE_SELECTED", (await More(c, AadhaarBack)).Code);
    }

    // ------------------------------------------------------------------------------------------------ replacement

    [Theory]
    [InlineData(AadhaarFront, "AADHAAR", new[] { "BACK" })]     // the same type: still a new selection
    [InlineData(PanFront, "PAN", new string[0])]
    [InlineData(PassportInfo, "PASSPORT", new[] { "ADDRESS_PAGE" })]
    public async Task A_replacement_supersedes_the_selection_even_for_the_same_type_and_carries_no_pages_forward(byte kind, string type, string[] missing)
    {
        var c = await StartAsync();
        var first = await Primary(c, AadhaarFront);
        await More(c, AadhaarBack);
        var oldPages = await c.Db.CapturedEvidence.Where(e => e.RouteSelectionId == first.SelectionId).Select(e => e.Id).ToListAsync();

        var r = await Primary(c, kind);
        Assert.Equal((LifecycleStatus.REPLACED, type), (r.Status, r.DocumentType));
        Assert.Equal(missing, r.MissingPages);
        Assert.NotEqual(first.SelectionId, r.SelectionId);

        var state = await StateAsync(c);
        Assert.Equal(r.SelectionId, state.Selection!.Id);
        Assert.Equal(2, state.Selection.Seq);
        Assert.Equal(first.SelectionId, state.Selection.SupersedesSelectionId);
        Assert.Equal(missing, state.MissingRoles.Skip(0).Where(m => missing.Contains(m)).ToArray());
        Assert.All(oldPages, id => Assert.DoesNotContain(state.HeldPages.Values, e => e.Id == id));   // old pages satisfy nothing
        // retained, not deleted
        var retained = await c.Db.CapturedEvidence.AsNoTracking().Where(e => oldPages.Contains(e.Id)).ToListAsync();
        Assert.All(retained, e => Assert.True(e.DeletedAt is null && !e.IsCurrent));
        Assert.Equal(2, await c.Db.RouteSelections.CountAsync(s => s.KycSessionId == c.Session));
    }

    [Fact]
    public async Task A_replacement_resets_progress_and_a_second_page_must_be_captured_again()
    {
        var c = await StartAsync();
        await Primary(c, AadhaarFront);
        await More(c, AadhaarBack);
        await Primary(c, AadhaarFront);                       // replaced
        var rows = await c.Db.SessionRequirementProgress.AsNoTracking().Where(p => p.KycSessionId == c.Session && p.RequirementKey == Req).ToListAsync();
        Assert.Equal(RequirementSideStatus.PENDING, rows.Single(p => p.SideKey == "BACK").Status);
        Assert.Null(rows.Single(p => p.SideKey == "BACK").CurrentEvidenceId);
        Assert.False((await StateAsync(c)).Complete);
        Assert.Equal(LifecycleStatus.PAGE_ACCEPTED, (await More(c, AadhaarBack)).Status);
        Assert.True((await StateAsync(c)).Complete);
    }

    [Theory]
    [InlineData(Unsure)] [InlineData(Garbage)] [InlineData(Down)] [InlineData(AadhaarBack)]
    public async Task A_failed_replacement_leaves_the_current_selection_and_its_pages_in_force(byte kind)
    {
        var c = await StartAsync();
        var first = await Primary(c, AadhaarFront);
        await More(c, AadhaarBack);
        var r = await Primary(c, kind);
        Assert.NotEqual(LifecycleStatus.REPLACED, r.Status);
        var state = await StateAsync(c);
        Assert.Equal(first.SelectionId, state.Selection!.Id);
        Assert.True(state.Complete);
        Assert.Equal(1, await c.Db.RouteSelections.CountAsync(s => s.KycSessionId == c.Session));
    }

    [Fact]
    public async Task Old_ocr_results_stop_being_current_when_the_route_is_replaced()
    {
        var c = await StartAsync();
        var first = await Primary(c, PanFront);
        c.Db.DocumentOcrResults.Add(new DocumentOcrResult
        {
            Id = Guid.NewGuid(), KycSessionId = c.Session, Attempt = 1, FrontEvidenceId = first.EvidenceId!.Value, RequirementKey = Req,
            RouteSelectionId = first.SelectionId, DocumentType = "PAN", RecommendedAction = "PROCEED", Engine = "synthetic", EngineVersion = "0",
            SchemaVersion = "0", CatalogueVersion = "0", MaskingPolicyVersion = "0", IsCurrent = true,
        });
        await c.Db.SaveChangesAsync();
        await Primary(c, PanFront);
        using var s = factory.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<KycDbContext>();
        Assert.False(await db.DocumentOcrResults.AnyAsync(o => o.KycSessionId == c.Session && o.IsCurrent));
    }

    // ------------------------------------------------------------------------------------------------ idempotency

    [Fact]
    public async Task The_same_key_and_body_returns_the_original_result_without_doing_anything_twice()
    {
        var c = await StartAsync();
        var image = Img(AadhaarFront);
        var key = "key-" + Guid.NewGuid().ToString("N");
        var first = await c.Service.SubmitPrimaryPageAsync(Req_(c, image, key), default);
        var again = await c.Service.SubmitPrimaryPageAsync(Req_(c, image, key), default);
        Assert.True(again.Replayed);
        Assert.Equal((first.Status, first.SelectionId, first.EvidenceId), (again.Status, again.SelectionId, again.EvidenceId));
        Assert.Single(c.Client.Seen);                                   // the service was asked once
        Assert.Equal(1, await c.Db.CapturedEvidence.CountAsync(e => e.KycSessionId == c.Session));
        Assert.Equal(1, await c.Db.RouteSelections.CountAsync(s => s.KycSessionId == c.Session));
    }

    [Fact]
    public async Task The_same_key_with_a_different_body_is_refused_before_any_state_is_looked_at()
    {
        var c = await StartAsync();
        var key = "key-" + Guid.NewGuid().ToString("N");
        await c.Service.SubmitPrimaryPageAsync(Req_(c, Img(AadhaarFront), key), default);
        var reused = await c.Service.SubmitPrimaryPageAsync(Req_(c, Img(PanFront), key), default);
        Assert.Equal((LifecycleStatus.REFUSED, "IDEMPOTENCY_KEY_REUSED"), (reused.Status, reused.Code));
        Assert.Equal("AADHAAR", (await StateAsync(c)).Selection!.DocumentType);
    }

    [Fact]
    public async Task A_refusal_is_replayed_as_the_same_refusal()
    {
        var c = await StartAsync();
        var image = Img(Unsure);
        var key = "key-" + Guid.NewGuid().ToString("N");
        var first = await c.Service.SubmitPrimaryPageAsync(Req_(c, image, key), default);
        var again = await c.Service.SubmitPrimaryPageAsync(Req_(c, image, key), default);
        Assert.Equal((first.Code, true), (again.Code, again.Replayed));
    }

    // ------------------------------------------------------------------------------------------------ concurrency

    [Fact]
    public async Task A_page_identified_against_a_route_that_was_replaced_meanwhile_is_not_bound_to_anything()
    {
        var c = await StartAsync();
        var first = await Primary(c, AadhaarFront);
        var other = c.Another();
        // While the service is "thinking" about the back page, another request replaces the route.
        c.Client.Hook = async input =>
        {
            c.Client.Hook = null;
            Assert.Equal(LifecycleStatus.REPLACED, (await Primary(other, PanFront)).Status);
            return Answer(AadhaarBack, input);
        };
        var late = await More(c, AadhaarBack);
        Assert.Equal((LifecycleStatus.REFUSED, "ROUTE_CHANGED_DURING_IDENTIFICATION"), (late.Status, late.Code));
        var state = await StateAsync(c);
        Assert.Equal("PAN", state.Selection!.DocumentType);
        Assert.NotEqual(first.SelectionId, state.Selection.Id);
        var kept = await c.Db.CapturedEvidence.AsNoTracking().SingleAsync(e => e.Id == late.EvidenceId);
        Assert.False(kept.IsCurrent);
        Assert.Null(kept.RouteSelectionId);
    }

    [Fact]
    public async Task Two_simultaneous_replacements_cannot_both_win()
    {
        var c = await StartAsync();
        await Primary(c, AadhaarFront);
        var a = c.Another();
        var b = c.Another();
        var gate = new TaskCompletionSource();
        var arrived = 0;
        Func<IdentifyInput, Task<IdentifyResult>> hook = async input =>
        {
            if (Interlocked.Increment(ref arrived) == 2) gate.TrySetResult();
            await gate.Task;                                  // both have identified before either commits
            return Answer(input.Image[0], input);
        };
        a.Client.Hook = hook; b.Client.Hook = hook;
        var results = await Task.WhenAll(Primary(a, PanFront), Primary(b, PassportInfo));
        Assert.True(results.Count(r => r.Status == LifecycleStatus.REPLACED) == 1, string.Join(" | ", results.Select(r => r.Status + " " + r.Code)));
        Assert.Equal(1, results.Count(r => r.Status == LifecycleStatus.REFUSED && r.Code == "ROUTE_CHANGED_DURING_IDENTIFICATION"));
        using var s = factory.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<KycDbContext>();
        var seqs = await db.RouteSelections.Where(x => x.KycSessionId == c.Session).OrderBy(x => x.Seq).Select(x => x.Seq).ToListAsync();
        Assert.Equal([1, 2], seqs);
    }

    // ------------------------------------------------------------------------------------------------ what the service was told

    [Fact]
    public async Task The_service_is_told_only_what_the_server_derived()
    {
        var c = await StartAsync();
        await Primary(c, AadhaarFront);
        var intake = c.Client.Seen.Single();
        Assert.Equal(IdentifyOperation.INTAKE, intake.Operation);
        Assert.Equal(["AADHAAR", "PAN", "PASSPORT"], intake.PermittedRoles.Keys.Order());
        Assert.Equal(["FRONT", "BACK"], intake.PermittedRoles["AADHAAR"]);
        Assert.Equal(["INFO_PAGE", "ADDRESS_PAGE"], intake.PermittedRoles["PASSPORT"]);
        Assert.Equal(["FRONT"], intake.PermittedRoles["PAN"]);
        Assert.Equal((RouteCatalogue.Version, RouteCatalogue.Hash), (intake.RouteCatalogueVersion, intake.RouteCatalogueHash));
        await More(c, AadhaarBack);
        var next = c.Client.Seen.Last();
        Assert.Equal(IdentifyOperation.ADDITIONAL_PAGE, next.Operation);
        Assert.Equal(["AADHAAR"], next.PermittedRoles.Keys);         // a route's later pages are checked against that route only
        Assert.Equal(new ExpectedPage("AADHAAR", "BACK"), next.ExpectedForAdditionalPage);
        await Primary(c, PanFront);
        Assert.Equal(IdentifyOperation.REPLACEMENT, c.Client.Seen.Last().Operation);
    }

    // ------------------------------------------------------------------------------------------------ F1

    [Theory]
    [InlineData(AadhaarFront)] [InlineData(PassportInfo)]
    public async Task F1_a_two_page_document_with_only_its_first_page_does_not_hold_its_originals(byte kind)
    {
        var c = await StartAsync();
        await Primary(c, kind);
        var state = await StateAsync(c);
        Assert.False(state.Complete);
        Assert.Single(state.MissingRoles);
    }

    [Fact]
    public async Task F1_intake_evidence_alone_never_satisfies_a_route_page()
    {
        var c = await StartAsync();
        var refused = await Primary(c, AadhaarBack);                 // stored as neutral intake only
        var state = await StateAsync(c);
        Assert.True(state.HasNeutralIntakeOnly is false);            // not current, so it is not even counted as held intake
        Assert.False(state.Complete);
        Assert.Empty(state.HeldPages);
        Assert.NotNull(refused.EvidenceId);
    }
}
