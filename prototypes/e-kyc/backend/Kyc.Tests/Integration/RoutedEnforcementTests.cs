using System.Text.Json;
using Kyc.API.Data;
using Kyc.API.DTOs;
using DocumentAnalyzeResponse = Kyc.API.DTOs.Processing.DocumentAnalyzeResponse;
using Kyc.API.Models;
using Kyc.API.Services.Identification;
using Kyc.API.Services.Workflow;
using System.Net.Http.Json;
using Kyc.API.Validators;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Kyc.Tests.ScriptedIdentification;

namespace Kyc.Tests.Integration;

/// <summary>
/// Effective-route enforcement, the gate blocker and the production fuse of the routed workflow. Identification is scripted;
/// nothing here verifies a document. Synthetic bytes only.
/// </summary>
[Collection("RoutedWorkflow")]
public sealed class RoutedEnforcementTests(RoutedFactory factory) : IClassFixture<RoutedFactory>
{
    private async Task<(Guid Id, HttpClient Client, HttpClient Admin)> RoutedSessionAsync()
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var code = "R3_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var draft = await (await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(code, $"Routed {code}", "t"))).ReadAsync<WorkflowVersionDto>();
        (await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/routing", new SetRoutingRequest("IDENTIFY_AND_ROUTE", "one-identity-document/2"), ApiHelpers.Json)).EnsureSuccessStatusCode();
        var pub = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null))).ReadAsync<WorkflowVersionDto>();
        (await admin.PostAsync($"/api/workflows/definitions/{pub.WorkflowDefinitionId}/default", null)).EnsureSuccessStatusCode();
        var (state, client) = await factory.NewSessionAsync();
        var started = await (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).ReadAsync<SessionStateDto>();
        return (started.Id, client, admin);
    }

    private static async Task ResetAsync(HttpClient admin)
    {
        var defs = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>();
        var seeded = defs.Single(d => d.Code == ApiHelpers.SeededDefault);
        if (!seeded.IsDefault) (await admin.PostAsync($"/api/workflows/definitions/{seeded.Id}/default", null)).EnsureSuccessStatusCode();
    }

    private static Task<HttpResponseMessage> Primary(HttpClient c, Guid id, byte kind)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Image(kind)); file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "p.jpg");
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/kyc/sessions/{id}/identity-document/primary") { Content = form };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        return c.SendAsync(req);
    }

    private async Task<IReadOnlyList<string>> BlockersAsync(Guid id)
    {
        using var s = factory.Services.CreateScope();
        return await s.ServiceProvider.GetRequiredService<AutomatedApprovalGate>().BlockersAsync(id, default);
    }

    [Fact]
    public async Task With_no_route_the_gate_names_the_unconfirmed_type()
    {
        var (id, _, admin) = await RoutedSessionAsync();
        try { Assert.Contains("DOCUMENT_TYPE_UNCONFIRMED", await BlockersAsync(id)); }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task A_confirmed_route_clears_the_type_blocker_but_approval_stays_blocked()
    {
        var (id, c, admin) = await RoutedSessionAsync();
        try
        {
            Assert.True((await Primary(c, id, PanFront)).IsSuccessStatusCode);
            var blockers = await BlockersAsync(id);
            Assert.DoesNotContain("DOCUMENT_TYPE_UNCONFIRMED", blockers);
            Assert.NotEmpty(blockers); // fail-closed: no approved models or routes
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Intake_evidence_is_never_counted_as_a_required_page()
    {
        var (id, c, admin) = await RoutedSessionAsync();
        try
        {
            // a page the service cannot place leaves only intake evidence; no requirement page may be satisfied by it
            await Primary(c, id, Unsure);
            using var s = factory.Services.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<KycDbContext>();
            Assert.Empty(await db.RouteSelections.Where(x => x.KycSessionId == id).ToListAsync());
            var done = await db.SessionRequirementProgress.AsNoTracking().Where(p => p.KycSessionId == id && p.CurrentEvidenceId != null).ToListAsync();
            Assert.Empty(done);
            Assert.Contains("DOCUMENT_TYPE_UNCONFIRMED", await BlockersAsync(id));
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task A_replacement_leaves_no_progress_or_reading_on_the_superseded_selection()
    {
        var (id, c, admin) = await RoutedSessionAsync();
        try
        {
            await Primary(c, id, AadhaarFront);
            await Primary(c, id, PanFront);
            using var s = factory.Services.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<KycDbContext>();
            var current = await db.RouteSelections.AsNoTracking().Where(x => x.KycSessionId == id).OrderByDescending(x => x.Seq).FirstAsync();
            Assert.Equal("PAN", current.DocumentType);
            var readings = await db.DocumentOcrResults.AsNoTracking().Where(r => r.KycSessionId == id && r.IsCurrent).ToListAsync();
            Assert.All(readings, r => Assert.Equal(current.Id, r.RouteSelectionId));
            var progress = await db.SessionRequirementProgress.AsNoTracking().Where(p => p.KycSessionId == id && p.RouteSelectionId != null).ToListAsync();
            Assert.All(progress, p => Assert.Equal(current.Id, p.RouteSelectionId));
        }
        finally { await ResetAsync(admin); }
    }

    // ---------- fuse ----------

    private async Task<WorkflowSnapshot> SnapshotAsync(Guid id)
    {
        using var s = factory.Services.CreateScope();
        var json = (await s.ServiceProvider.GetRequiredService<KycDbContext>().KycSessions.AsNoTracking().SingleAsync(x => x.Id == id)).ConfigurationSnapshotJson;
        return JsonSerializer.Deserialize<WorkflowSnapshot>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } })!;
    }

    [Fact]
    public async Task The_production_fuse_closes_a_routed_version_and_gives_reasons()
    {
        var (id, _, admin) = await RoutedSessionAsync();
        try
        {
            var snap = await SnapshotAsync(id);
            Assert.True(snap.IsRouted);
            var reasons = new RoutingFuse().ClosedReasons(snap);
            Assert.Contains(reasons, r => r.StartsWith("LIVE_ROUTING_NOT_APPROVED"));
            Assert.Contains(reasons, r => r.StartsWith("MANDATORY_CAPABILITY_MISSING AADHAAR/"));
            Assert.Contains(reasons, r => r.StartsWith("MANDATORY_CAPABILITY_MISSING PASSPORT/"));
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public void The_fuse_never_closes_a_legacy_snapshot()
    {
        var legacy = new WorkflowSnapshot(Guid.NewGuid(), 1, "L", "L", DefaultWorkflow.Stations); // not routed
        Assert.False(legacy.IsRouted);
        Assert.Empty(new RoutingFuse().ClosedReasons(legacy));
    }

    // ---------- validator ----------

    [Fact]
    public void A_routed_version_must_have_exactly_the_identity_requirement()
    {
        var ok = WorkflowRequirementValidator.Validate([DefaultWorkflow.IdentityRequirement], DefaultWorkflow.Stations, true, "IDENTIFY_AND_ROUTE", RoutingModes.OneIdentityDocumentV2);
        Assert.True(ok.IsValid, string.Join(";", ok.Errors.Select(e => e.ToString())));
        var noContract = WorkflowRequirementValidator.Validate([DefaultWorkflow.IdentityRequirement], DefaultWorkflow.Stations, true, "IDENTIFY_AND_ROUTE", null);
        Assert.False(noContract.IsValid);
        var wrongMode = WorkflowRequirementValidator.Validate([DefaultWorkflow.IdentityRequirement], DefaultWorkflow.Stations, true, "BOGUS", RoutingModes.OneIdentityDocumentV2);
        Assert.False(wrongMode.IsValid);
        var two = WorkflowRequirementValidator.Validate([DefaultWorkflow.IdentityRequirement, DefaultWorkflow.IdentityRequirement with { Key = "OTHER" }], DefaultWorkflow.Stations, true, "IDENTIFY_AND_ROUTE", RoutingModes.OneIdentityDocumentV2);
        Assert.False(two.IsValid);
        var unrouted = WorkflowRequirementValidator.Validate([DefaultWorkflow.IdentityRequirement], DefaultWorkflow.Stations, true);
        Assert.False(unrouted.IsValid); // ANY_PAGE exists only in a routed version
    }
}

public sealed class LateReadingTests(RoutedFactory factory) : IClassFixture<RoutedFactory>
{
    [Fact]
    public async Task A_reading_that_finishes_after_a_replacement_never_becomes_current()
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var code = "R4_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var draft = await (await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(code, $"Routed {code}", "t"))).ReadAsync<WorkflowVersionDto>();
        (await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/routing", new SetRoutingRequest("IDENTIFY_AND_ROUTE", "one-identity-document/2"), ApiHelpers.Json)).EnsureSuccessStatusCode();
        var pub = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null))).ReadAsync<WorkflowVersionDto>();
        (await admin.PostAsync($"/api/workflows/definitions/{pub.WorkflowDefinitionId}/default", null)).EnsureSuccessStatusCode();
        try
        {
            var (state, c) = await factory.NewSessionAsync();
            var id = (await (await c.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).ReadAsync<SessionStateDto>()).Id;
            async Task Send(byte kind)
            {
                var form = new MultipartFormDataContent();
                var file = new ByteArrayContent(Image(kind)); file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
                form.Add(file, "file", "p.jpg");
                var req = new HttpRequestMessage(HttpMethod.Post, $"/api/kyc/sessions/{id}/identity-document/primary") { Content = form };
                req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
                (await c.SendAsync(req)).EnsureSuccessStatusCode();
            }
            await Send(AadhaarFront);
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
            var first = await db.RouteSelections.AsNoTracking().SingleAsync(s => s.KycSessionId == id);
            var ev = await db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == id && e.RouteSelectionId == first.Id).Select(e => e.Id).FirstAsync();
            await Send(PanFront);
            var ocr = scope.ServiceProvider.GetRequiredService<Kyc.API.Services.Ocr.IDocumentOcrService>();
            var late = await ocr.RecordAsync(id, 1, ev, null, new DocumentAnalyzeResponse { Status = "SUCCESS", DocumentType = "AADHAAR" },
                default, "IDENTITY_DOCUMENT", first.Id);
            await db.SaveChangesAsync();
            Assert.False(late.IsCurrent);
            Assert.Equal(first.Id, late.RouteSelectionId);
            Assert.DoesNotContain(await db.DocumentOcrResults.AsNoTracking().Where(r => r.KycSessionId == id && r.IsCurrent).ToListAsync(), r => r.Id == late.Id);
        }
        finally
        {
            var defs = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>();
            var seeded = defs.Single(d => d.Code == ApiHelpers.SeededDefault);
            if (!seeded.IsDefault) (await admin.PostAsync($"/api/workflows/definitions/{seeded.Id}/default", null)).EnsureSuccessStatusCode();
        }
    }
}
