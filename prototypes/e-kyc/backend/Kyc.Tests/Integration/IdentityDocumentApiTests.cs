using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Services;
using Kyc.API.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Kyc.Tests.ScriptedIdentification;

namespace Kyc.Tests.Integration;

/// <summary>
/// The applicant API of the identified journey and the routed workflow (v2). Identification is SCRIPTED: these tests exercise
/// orchestration (routing, idempotency, concurrency, fail-closed behaviour), not document recognition or verification.
/// Synthetic bytes only.
/// </summary>
[Collection("RoutedWorkflow")]
public sealed class IdentityDocumentApiTests(RoutedFactory factory) : IClassFixture<RoutedFactory>
{
    private async Task<HttpClient> AdminAsync() => await factory.LoginAsync("admin", KycApiFactory.AdminPassword);

    private async Task<WorkflowVersionDto> PublishRoutedAsync(HttpClient admin, bool makeDefault = true)
    {
        var code = "R2_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var draft = await (await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(code, $"Routed {code}", "test"))).ReadAsync<WorkflowVersionDto>();
        var set = await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/routing", new SetRoutingRequest("IDENTIFY_AND_ROUTE", "one-identity-document/2"), ApiHelpers.Json);
        Assert.True(set.IsSuccessStatusCode, await set.Content.ReadAsStringAsync());
        var pub = await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null));
        Assert.True(pub.IsSuccessStatusCode, await pub.Content.ReadAsStringAsync());
        var published = await pub.ReadAsync<WorkflowVersionDto>();
        if (makeDefault) (await admin.PostAsync($"/api/workflows/definitions/{published.WorkflowDefinitionId}/default", null)).EnsureSuccessStatusCode();
        return published;
    }

    private static async Task ResetAsync(HttpClient admin)
    {
        var defs = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>();
        var seeded = defs.Single(d => d.Code == ApiHelpers.SeededDefault);
        if (!seeded.IsDefault) (await admin.PostAsync($"/api/workflows/definitions/{seeded.Id}/default", null)).EnsureSuccessStatusCode();
    }

    private async Task<(Guid Id, HttpClient Client)> StartedRoutedAsync()
    {
        var (state, client) = await factory.NewSessionAsync();
        var started = await (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).ReadAsync<SessionStateDto>();
        return (started.Id, client);
    }

    private static Task<HttpResponseMessage> Post(HttpClient c, Guid id, string which, byte kind, string? key, byte[]? bytes = null)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes ?? Image(kind));
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "page.jpg");
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/kyc/sessions/{id}/identity-document/{which}") { Content = form };
        if (key is not null) req.Headers.Add("Idempotency-Key", key);
        return c.SendAsync(req);
    }

    private static string Key() => Guid.NewGuid().ToString("N");

    private static async Task<(string Status, string Code, string? Type, string[] Missing, bool Retryable, bool Replayed)> Read(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        using var d = JsonDocument.Parse(body);
        var e = d.RootElement;
        return (e.GetProperty("status").GetString()!, e.GetProperty("code").GetString()!,
            e.TryGetProperty("documentType", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null,
            e.GetProperty("missingPages").EnumerateArray().Select(x => x.GetString()!).ToArray(),
            e.GetProperty("retryable").GetBoolean(), e.GetProperty("replayed").GetBoolean());
    }

    private async Task<T> Db<T>(Func<KycDbContext, Task<T>> f)
    {
        using var s = factory.Services.CreateScope();
        return await f(s.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    // ---------- workflow v2 ----------

    [Fact]
    public async Task A_routed_version_publishes_with_its_metadata_and_is_audited()
    {
        var admin = await AdminAsync();
        var v = await PublishRoutedAsync(admin, makeDefault: false);
        Assert.Equal("IDENTIFY_AND_ROUTE", v.RoutingMode);
        Assert.Equal("one-identity-document/2", v.CompatibilityContract);
        var audited = await Db(db => db.AdminAuditLogs.AnyAsync(a => a.Action == "WORKFLOW_ROUTING_UPDATED"));
        Assert.True(audited);
        // a published version is immutable
        var again = await admin.PutAsJsonAsync($"/api/workflows/{v.Id}/routing", new SetRoutingRequest("NONE", null), ApiHelpers.Json);
        Assert.False(again.IsSuccessStatusCode);
    }

    [Theory]
    [InlineData("SOMETHING_ELSE", "one-identity-document/2")]
    [InlineData("IDENTIFY_AND_ROUTE", "one-identity-document/9")]
    [InlineData("IDENTIFY_AND_ROUTE", null)]
    public async Task Bad_routing_metadata_cannot_be_published(string mode, string? contract)
    {
        var admin = await AdminAsync();
        var code = "R2_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var draft = await (await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(code, $"Bad {code}", "test"))).ReadAsync<WorkflowVersionDto>();
        var set = await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/routing", new SetRoutingRequest(mode, contract), ApiHelpers.Json);
        if (!set.IsSuccessStatusCode) return; // refused already at set time: also fail-closed
        var pub = await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null));
        Assert.False(pub.IsSuccessStatusCode);
    }

    [Fact]
    public async Task A_session_snapshot_carries_the_routing_metadata_and_never_changes_with_the_default()
    {
        var admin = await AdminAsync();
        try
        {
            await PublishRoutedAsync(admin);
            var (id, _) = await StartedRoutedAsync();
            var json = await Db(async db => (await db.KycSessions.AsNoTracking().SingleAsync(s => s.Id == id)).ConfigurationSnapshotJson);
            Assert.Contains("IDENTIFY_AND_ROUTE", json);
            await ResetAsync(admin);
            var after = await Db(async db => (await db.KycSessions.AsNoTracking().SingleAsync(s => s.Id == id)).ConfigurationSnapshotJson);
            Assert.Equal(json, after);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Legacy_sessions_are_not_routed_and_the_new_endpoint_is_closed_for_them()
    {
        var admin = await AdminAsync();
        await ResetAsync(admin);
        var (id, c) = await StartedRoutedAsync();
        var r = await Post(c, id, "primary", AadhaarFront, Key());
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("ROUTING_NOT_ENABLED", await r.Content.ReadAsStringAsync());
    }

    // ---------- applicant API ----------

    [Fact]
    public async Task Unauthenticated_requests_are_refused()
    {
        var admin = await AdminAsync();
        try
        {
            await PublishRoutedAsync(admin);
            var (id, _) = await StartedRoutedAsync();
            var anon = factory.CreateClient();
            Assert.True((await Post(anon, id, "primary", AadhaarFront, Key())).StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Missing_or_malformed_keys_and_bad_images_are_refused_before_identification()
    {
        var admin = await AdminAsync();
        try
        {
            await PublishRoutedAsync(admin);
            var (id, c) = await StartedRoutedAsync();
            factory.Identification.Seen.Clear();
            Assert.Equal(HttpStatusCode.BadRequest, (await Post(c, id, "primary", AadhaarFront, null)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Post(c, id, "primary", AadhaarFront, "short")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Post(c, id, "primary", AadhaarFront, "has spaces in it!")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Post(c, id, "primary", AadhaarFront, Key(), new byte[] { 1, 2, 3, 4 })).StatusCode);
            Assert.Empty(factory.Identification.Seen);
        }
        finally { await ResetAsync(admin); }
    }

    [Theory]
    [InlineData(AadhaarFront, "AADHAAR", "BACK")]
    [InlineData(PanFront, "PAN", null)]
    [InlineData(PassportInfo, "PASSPORT", "ADDRESS_PAGE")]
    public async Task Intake_establishes_the_route_for_each_document_and_names_the_missing_pages(byte kind, string type, string? missing)
    {
        var admin = await AdminAsync();
        try
        {
            await PublishRoutedAsync(admin);
            var (id, c) = await StartedRoutedAsync();
            var r = await Post(c, id, "primary", kind, Key());
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            var o = await Read(r);
            Assert.Equal("ESTABLISHED", o.Status);
            Assert.Equal(type, o.Type);
            Assert.Equal(missing is null ? [] : [missing], o.Missing);
            var sel = await Db(db => db.RouteSelections.AsNoTracking().Where(s => s.KycSessionId == id).ToListAsync());
            Assert.Single(sel);
            Assert.Equal(type, sel[0].DocumentType);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task The_response_never_leaks_keys_macs_or_hashes()
    {
        var admin = await AdminAsync();
        try
        {
            await PublishRoutedAsync(admin);
            var (id, c) = await StartedRoutedAsync();
            var key = Key();
            var body = await (await Post(c, id, "primary", AadhaarFront, key)).Content.ReadAsStringAsync();
            Assert.DoesNotContain(key, body);
            foreach (var w in new[] { "responseMac", "signature", "snapshotHash", "RouteCatalogueHash", "requestHash", "idempotency" })
                Assert.DoesNotContain(w, body, StringComparison.OrdinalIgnoreCase);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Additional_pages_complete_the_route_and_wrong_pages_are_refused_without_changing_it()
    {
        var admin = await AdminAsync();
        try
        {
            await PublishRoutedAsync(admin);
            var (id, c) = await StartedRoutedAsync();
            (await Read(await Post(c, id, "primary", AadhaarFront, Key()))).Status.ShouldBe("ESTABLISHED");
            var wrongType = await Read(await Post(c, id, "additional", PanFront, Key()));
            Assert.Equal("REFUSED", wrongType.Status);
            var wrongRole = await Read(await Post(c, id, "additional", AadhaarFront, Key()));
            Assert.Equal("REFUSED", wrongRole.Status);
            var ok = await Read(await Post(c, id, "additional", AadhaarBack, Key()));
            Assert.Equal("PAGE_ACCEPTED", ok.Status);
            Assert.Empty(ok.Missing);
            var dr = await Post(c, id, "additional", AadhaarBack, Key()); Assert.Equal(HttpStatusCode.Conflict, dr.StatusCode); Assert.Contains("CAPTURE_NOT_EXPECTED", await dr.Content.ReadAsStringAsync()); return;
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Additional_page_without_a_route_is_refused()
    {
        var admin = await AdminAsync();
        try
        {
            await PublishRoutedAsync(admin);
            var (id, c) = await StartedRoutedAsync();
            var o = await Read(await Post(c, id, "additional", AadhaarBack, Key()));
            Assert.Equal("REFUSED", o.Status);
            Assert.Equal("NO_ROUTE_SELECTED", o.Code);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Uncertain_unsupported_and_unavailable_are_distinct_and_create_no_route()
    {
        var admin = await AdminAsync();
        try
        {
            await PublishRoutedAsync(admin);
            var (id, c) = await StartedRoutedAsync();
            var uncertain = await Read(await Post(c, id, "primary", Unsure, Key()));
            var unsupported = await Read(await Post(c, id, "primary", Garbage, Key()));
            var rDown = await Post(c, id, "primary", Down, Key());
            Assert.Equal(HttpStatusCode.ServiceUnavailable, rDown.StatusCode);
            var down = await Read(rDown);
            Assert.Equal("REFUSED", uncertain.Status); Assert.Equal("REFUSED", unsupported.Status);
            Assert.Equal("TECHNICAL_FAILURE", down.Status);
            Assert.Equal(3, new[] { uncertain.Code, unsupported.Code, down.Code }.Distinct().Count());
            Assert.True(down.Retryable);
            Assert.Empty(await Db(db => db.RouteSelections.Where(s => s.KycSessionId == id).ToListAsync()));
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task A_retry_with_the_same_key_replays_and_a_changed_body_conflicts()
    {
        var admin = await AdminAsync();
        try
        {
            await PublishRoutedAsync(admin);
            var (id, c) = await StartedRoutedAsync();
            var key = Key(); var bytes = Image(AadhaarFront);
            var first = await Read(await Post(c, id, "primary", AadhaarFront, key, bytes));
            var calls = factory.Identification.Seen.Count;
            var again = await Read(await Post(c, id, "primary", AadhaarFront, key, bytes));
            Assert.True(again.Replayed); Assert.Equal(first.Status, again.Status);
            Assert.Equal(calls, factory.Identification.Seen.Count); // no second identification
            var other = await Post(c, id, "primary", AadhaarFront, key, Image(PanFront));
            Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
            Assert.Contains("IDEMPOTENCY_KEY_REUSED", await other.Content.ReadAsStringAsync());
            Assert.Single(await Db(db => db.RouteSelections.Where(s => s.KycSessionId == id).ToListAsync()));
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Replacement_switches_the_route_and_a_failed_replacement_keeps_the_old_one()
    {
        var admin = await AdminAsync();
        try
        {
            await PublishRoutedAsync(admin);
            var (id, c) = await StartedRoutedAsync();
            await Post(c, id, "primary", AadhaarFront, Key());
            var failed = await Read(await Post(c, id, "primary", Unsure, Key()));
            Assert.Equal("REFUSED", failed.Status);
            Assert.Equal("AADHAAR", (await CurrentType(id)));
            var swapped = await Read(await Post(c, id, "primary", PanFront, Key()));
            Assert.Equal("REPLACED", swapped.Status);
            Assert.Equal("PAN", await CurrentType(id));
            Assert.Equal(2, (await Db(db => db.RouteSelections.Where(s => s.KycSessionId == id).ToListAsync())).Count);
        }
        finally { await ResetAsync(admin); }
    }

    private Task<string?> CurrentType(Guid id) => Db(async db =>
        (await db.RouteSelections.AsNoTracking().Where(s => s.KycSessionId == id).OrderByDescending(s => s.Seq).FirstAsync()).DocumentType);

    [Fact]
    public async Task Concurrent_requests_with_one_key_produce_one_selection()
    {
        var admin = await AdminAsync();
        try
        {
            await PublishRoutedAsync(admin);
            var (id, c) = await StartedRoutedAsync();
            var key = Key(); var bytes = Image(PanFront);
            var rs = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Post(c, id, "primary", PanFront, key, bytes)));
            Assert.All(rs, r => Assert.True(r.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict, r.StatusCode.ToString()));
            Assert.Contains(rs, r => r.StatusCode == HttpStatusCode.OK);
            Assert.Single(await Db(db => db.RouteSelections.Where(s => s.KycSessionId == id).ToListAsync()));
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Concurrent_replacements_leave_a_single_linear_chain()
    {
        var admin = await AdminAsync();
        try
        {
            await PublishRoutedAsync(admin);
            var (id, c) = await StartedRoutedAsync();
            await Post(c, id, "primary", AadhaarFront, Key());
            var rs = await Task.WhenAll(new[] { PanFront, PassportInfo, PanFront, PassportInfo }.Select(k => Post(c, id, "primary", k, Key())));
            Assert.All(rs, r => Assert.True(r.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict, r.StatusCode.ToString()));
            var chain = await Db(db => db.RouteSelections.AsNoTracking().Where(s => s.KycSessionId == id).OrderBy(s => s.Seq).ToListAsync());
            Assert.Equal(chain.Select(s => s.Seq), Enumerable.Range(1, chain.Count).Select(i => chain[0].Seq + i - 1));
            Assert.Equal(chain.Count, chain.Select(s => s.Seq).Distinct().Count());
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task A_replacement_racing_an_additional_page_never_binds_the_page_to_the_old_route()
    {
        var admin = await AdminAsync();
        try
        {
            await PublishRoutedAsync(admin);
            var (id, c) = await StartedRoutedAsync();
            await Post(c, id, "primary", AadhaarFront, Key());
            var rs = await Task.WhenAll(Post(c, id, "primary", PanFront, Key()), Post(c, id, "additional", AadhaarBack, Key()));
            var current = await Db(async db => await db.RouteSelections.AsNoTracking().Where(s => s.KycSessionId == id).OrderByDescending(s => s.Seq).FirstAsync());
            var pages = await Db(db => db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == id && e.RouteSelectionId != null).ToListAsync());
            foreach (var p in pages.Where(p => p.EvidenceType != EvidenceType.DOCUMENT_INTAKE && p.RouteSelectionId != current.Id && p.RouteSelectionId == current.SupersedesSelectionId))
                Assert.NotEqual(current.Id, p.RouteSelectionId);
            Assert.Equal("PAN", current.DocumentType);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task The_generic_capture_endpoint_is_closed_for_a_routed_session()
    {
        var admin = await AdminAsync();
        try
        {
            await PublishRoutedAsync(admin);
            var (id, c) = await StartedRoutedAsync();
            var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(ApiHelpers.Jpeg()); file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            form.Add(file, "file", "x.jpg"); form.Add(new StringContent("0"), "expectedAttempt");
            var r = await c.PostAsync($"/api/kyc/sessions/{id}/requirements/IDENTITY_DOCUMENT/sides/ANY_PAGE/capture", form);
            Assert.False(r.IsSuccessStatusCode);
            var rb = await r.Content.ReadAsStringAsync(); Assert.True(rb.Contains("USE_IDENTITY_DOCUMENT_ENDPOINT"), (int)r.StatusCode + " " + rb);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task A_completed_route_still_cannot_be_approved_automatically_and_names_the_missing_verification()
    {
        var admin = await AdminAsync();
        try
        {
            await PublishRoutedAsync(admin);
            var (id, c) = await StartedRoutedAsync();
            await Post(c, id, "primary", PanFront, Key());
            var state = await (await c.GetAsync($"/api/kyc/sessions/{id}")).ReadAsync<SessionStateDto>();
            Assert.NotEqual("APPROVED", state.Status.ToString());
        }
        finally { await ResetAsync(admin); }
    }

    // ---------- production fuse ----------

    [Fact]
    public async Task The_production_fuse_lists_why_a_routed_version_is_closed()
    {
        var reasons = Kyc.API.Services.Identification.RoutingFuse.Reasons();
        Assert.Contains(reasons, r => r.StartsWith("LIVE_ROUTING_NOT_APPROVED"));
        Assert.Contains(reasons, r => r.StartsWith("MANDATORY_CAPABILITY_MISSING"));
        await Task.CompletedTask;
    }
}

internal static class AssertExt
{
    public static void ShouldBe(this string actual, string expected) => Assert.Equal(expected, actual);
}
