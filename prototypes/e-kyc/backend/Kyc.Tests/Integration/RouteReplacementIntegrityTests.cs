using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Kyc.API.Services;
using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Assessments;
using Kyc.API.Services.Identification;
using Kyc.API.Services.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Kyc.Tests.ScriptedIdentification;

namespace Kyc.Tests.Integration;

/// <summary>
/// After a replacement nothing worked out from the replaced document may look current, satisfy a check or be shown as current.
/// Identification is scripted and processing is the test double: orchestration only, no document is recognised or verified.
/// </summary>
[Collection("RoutedWorkflow")]
public sealed class RouteReplacementIntegrityTests(RoutedFactory factory) : IClassFixture<RoutedFactory>
{
    private async Task<(Guid Id, HttpClient Client, HttpClient Admin)> RoutedSessionAsync()
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var code = "R5_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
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

    private static Task<HttpResponseMessage> Page(HttpClient c, Guid id, byte kind, string which = "primary", byte[]? bytes = null)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes ?? Image(kind)); file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "p.jpg");
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/kyc/sessions/{id}/identity-document/{which}") { Content = form };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        return c.SendAsync(req);
    }

    private async Task<T> Scoped<T>(Func<IServiceProvider, Task<T>> f)
    {
        using var s = factory.Services.CreateScope();
        return await f(s.ServiceProvider);
    }

    private Task<T> Db<T>(Func<KycDbContext, Task<T>> f) => Scoped(s => f(s.GetRequiredService<KycDbContext>()));

    private Task<DocumentRouteSelection> CurrentAsync(Guid id) =>
        Db(db => db.RouteSelections.AsNoTracking().Where(x => x.KycSessionId == id).OrderByDescending(x => x.Seq).FirstAsync());

    private Task<CaseFacts> FactsAsync(Guid id) => Scoped(s => CaseFacts.LoadAsync(s.GetRequiredService<KycDbContext>(), id, default));

    /// <summary>A completed document can only be replaced after a reviewer asks for it again.</summary>
    [Fact]
    public async Task A_reviewers_recapture_makes_every_result_of_the_old_document_historical()
    {
        var (id, c, admin) = await RoutedSessionAsync();
        try
        {
            (await Page(c, id, PanFront)).EnsureSuccessStatusCode();
            (await c.CaptureAsync(id, EvidenceType.SELFIE)).EnsureSuccessStatusCode();
            var status = (await (await c.GetAsync($"/api/kyc/sessions/{id}")).ReadAsync<SessionStateDto>()).Status;
            if (status == SessionStatus.IN_PROGRESS) await c.PostAsJsonAsync($"/api/kyc/sessions/{id}/process", new { });
            // Closed before the reviewer reopens it.
            Assert.Equal(HttpStatusCode.Conflict, (await Page(c, id, AadhaarFront)).StatusCode);
            var oldResults = await Db(db => db.VerificationResults.Where(r => r.KycSessionId == id && r.IsCurrent && r.Station == StationKey.DOCUMENT_VERIFICATION).Select(r => r.Id).ToListAsync());
            var oldPages = (await FactsAsync(id)).Evidence.Where(e => e.EvidenceType != EvidenceType.SELFIE).Select(e => e.Id).ToList();
            Assert.NotEmpty(oldResults);
            Assert.NotEmpty(oldPages);

            var asked = await admin.PostAsJsonAsync($"/api/reviews/{id}/actions",
                new ReviewActionRequest(ReviewAction.REQUEST_INFO, "Synthetic recapture.", RecaptureTarget.DOCUMENT, "Send the document again."), ApiHelpers.Json);
            Assert.True(asked.IsSuccessStatusCode, await asked.Content.ReadAsStringAsync());
            var reopened = await FactsAsync(id);
            Assert.DoesNotContain(reopened.Evidence, e => e.EvidenceType != EvidenceType.SELFIE);
            Assert.Empty(await Db(db => db.DocumentOcrResults.Where(r => r.KycSessionId == id && r.IsCurrent).ToListAsync()));
            // The primary page cannot be re-filled on the old selection.
            var extra = await Page(c, id, PanFront, "additional");
            Assert.Contains("PRIMARY_PAGE_REQUIRED", await extra.Content.ReadAsStringAsync());

            var again = await Page(c, id, AadhaarFront);
            Assert.True(again.IsSuccessStatusCode, await again.Content.ReadAsStringAsync());

            Assert.Empty(await Db(db => db.VerificationResults.Where(r => oldResults.Contains(r.Id) && r.IsCurrent).ToListAsync()));
            var current = await CurrentAsync(id);
            Assert.Equal("AADHAAR", current.DocumentType);
            Assert.All(await Db(db => db.DocumentOcrResults.AsNoTracking().Where(r => r.KycSessionId == id && r.IsCurrent).ToListAsync()),
                r => Assert.Equal(current.Id, r.RouteSelectionId));
            Assert.DoesNotContain((await FactsAsync(id)).Evidence, e => oldPages.Contains(e.Id));
            var state = await (await c.GetAsync($"/api/kyc/sessions/{id}")).Content.ReadAsStringAsync();
            Assert.DoesNotContain("\"PAN\"", state);

            var detail = await (await admin.GetAsync($"/api/admin/sessions/{id}")).ReadAsync<AdminSessionDetailDto>();
            Assert.All(detail.Evidence.Where(e => oldPages.Contains(e.Id)), e => Assert.Equal("SUPERSEDED_ROUTE", e.RouteStatus));
            Assert.Contains(detail.Evidence, e => e.RouteStatus == "CURRENT_ROUTE");
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Replacing_an_incomplete_document_shows_only_the_replacement()
    {
        var (id, c, admin) = await RoutedSessionAsync();
        try
        {
            (await Page(c, id, AadhaarFront)).EnsureSuccessStatusCode();
            var old = (await FactsAsync(id)).Evidence.Single().Id;
            (await Page(c, id, PassportInfo)).EnsureSuccessStatusCode();

            var facts = await FactsAsync(id);
            Assert.Equal("PASSPORT", Assert.Single(facts.Documents).ExpectedType);
            Assert.DoesNotContain(facts.Evidence, e => e.Id == old);
            var state = await (await c.GetAsync($"/api/kyc/sessions/{id}")).Content.ReadAsStringAsync();
            Assert.DoesNotContain("\"AADHAAR\"", state);
            var detail = await (await admin.GetAsync($"/api/admin/sessions/{id}")).ReadAsync<AdminSessionDetailDto>();
            Assert.Equal("SUPERSEDED_ROUTE", detail.Evidence.Single(e => e.Id == old).RouteStatus);
            Assert.Contains(detail.Evidence, e => e.RouteStatus == "CURRENT_ROUTE");
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task A_verification_that_finishes_after_a_replacement_leaves_nothing_current()
    {
        var (id, c, admin) = await RoutedSessionAsync();
        try
        {
            var replaced = HttpStatusCode.Unused;
            factory.Processing.DuringAnalysis = async () => replaced = (await Page(c, id, AadhaarFront)).StatusCode;
            var late = await Page(c, id, PanFront);

            Assert.Equal(HttpStatusCode.OK, replaced);
            Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
            var current = await CurrentAsync(id);
            Assert.Equal("AADHAAR", current.DocumentType);
            Assert.DoesNotContain(await Db(db => db.DocumentOcrResults.AsNoTracking().Where(r => r.KycSessionId == id && r.IsCurrent).ToListAsync()),
                r => r.RouteSelectionId != current.Id);
            // The back page is still missing, so nothing about the document can be current.
            Assert.Empty(await Db(db => db.VerificationResults.Where(r => r.KycSessionId == id && r.IsCurrent && r.Station == StationKey.DOCUMENT_VERIFICATION).ToListAsync()));
            var document = Assert.Single((await FactsAsync(id)).Documents);
            Assert.Equal("AADHAAR", document.ExpectedType);
            Assert.Equal(["FRONT"], document.Pages.Keys);
            Assert.Equal(["FRONT", "BACK"], document.RequiredSides);
        }
        finally { factory.Processing.DuringAnalysis = null; await ResetAsync(admin); }
    }

    [Fact]
    public async Task An_assessment_made_from_the_replaced_document_does_not_satisfy_the_new_one()
    {
        var (id, c, admin) = await RoutedSessionAsync();
        try
        {
            (await Page(c, id, AadhaarFront)).EnsureSuccessStatusCode();
            var before = await FactsAsync(id);
            var page = before.Evidence.Single(e => e.EvidenceType != EvidenceType.SELFIE);
            var record = new AssessmentRecord
            {
                Type = AssessmentType.DOCUMENT_CLASSIFICATION, RequirementKey = before.Documents[0].Key, Outcome = CheckOutcome.PASSED,
                SubjectKey = "k", ReasonCode = "SYNTHETIC", Explanation = "Synthetic.", RuleVersion = "r", PolicyVersion = "p", IdempotencyKey = "i",
                EvidenceRefsJson = $"[\"{page.Id}\"]",
            };
            Assert.False(AssessmentGate.IsStale(record, before.HeldEvidence));
            Assert.False(AssessmentGate.IsMismatched(record, before));

            (await Page(c, id, PanFront)).EnsureSuccessStatusCode();
            var after = await FactsAsync(id);
            Assert.True(AssessmentGate.IsStale(record, after.HeldEvidence) || AssessmentGate.IsMismatched(record, after));
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task A_deleted_page_satisfies_nothing()
    {
        var (id, c, admin) = await RoutedSessionAsync();
        try
        {
            (await Page(c, id, PanFront)).EnsureSuccessStatusCode();
            Assert.True(Assert.Single((await FactsAsync(id)).Documents).Supplied);
            await Db(async db =>
            {
                var page = await db.CapturedEvidence.SingleAsync(e => e.KycSessionId == id && e.IsCurrent && e.RouteSelectionId != null);
                page.DeletedAt = DateTimeOffset.UtcNow;
                return await db.SaveChangesAsync();
            });
            var facts = await FactsAsync(id);
            Assert.False(Assert.Single(facts.Documents).Supplied);
            Assert.Contains("MANDATORY_PAGE_MISSING", await Scoped(s => s.GetRequiredService<AutomatedApprovalGate>().BlockersAsync(id, default)));
            var state = await Scoped(s => EffectiveRoute.LoadAsync(s.GetRequiredService<KycDbContext>(), id, facts.Documents[0].Key, default));
            Assert.False(state.Complete);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Only_a_page_bound_to_the_current_selection_with_provenance_is_eligible()
    {
        var (id, c, admin) = await RoutedSessionAsync();
        try
        {
            (await Page(c, id, PanFront)).EnsureSuccessStatusCode();
            var selection = await CurrentAsync(id);
            var (pages, progress) = await Db(async db => (
                await db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == id).ToListAsync(),
                await db.SessionRequirementProgress.AsNoTracking().Where(p => p.KycSessionId == id).ToListAsync()));
            var held = Assert.Single(EffectiveRoute.Eligible(selection, pages, progress));

            void Refused(Action<CapturedEvidence> spoil)
            {
                var (selected, routeId, attempt, role, current, type, deleted) =
                    (held.EvidenceType, held.RouteSelectionId, held.IdentificationAttemptId, held.SideKey, held.IsCurrent, held.RequirementKey, held.DeletedAt);
                spoil(held);
                Assert.Empty(EffectiveRoute.Eligible(selection, pages, progress));
                (held.EvidenceType, held.RouteSelectionId, held.IdentificationAttemptId, held.SideKey, held.IsCurrent, held.RequirementKey, held.DeletedAt) =
                    (selected, routeId, attempt, role, current, type, deleted);
            }
            Refused(e => e.EvidenceType = EvidenceType.DOCUMENT_INTAKE);
            Refused(e => e.RouteSelectionId = Guid.NewGuid());
            Refused(e => e.RouteSelectionId = null);
            Refused(e => e.IdentificationAttemptId = null);
            Refused(e => e.SideKey = "BACK");
            Refused(e => e.IsCurrent = false);
            Refused(e => e.RequirementKey = "OTHER");
            Refused(e => e.DeletedAt = DateTimeOffset.UtcNow);
            Assert.Empty(EffectiveRoute.Eligible(null, pages, progress));
            Assert.Empty(EffectiveRoute.Eligible(selection, pages, []));
        }
        finally { await ResetAsync(admin); }
    }
}

/// <summary>Face matching on as shipped (no approved model, so the case goes to a person): the portrait and the comparison follow the current selection.</summary>
[Collection("RoutedWorkflow")]
public sealed class RouteReplacementFaceMatchTests(FaceMatchShippedFactory factory) : FaceMatchJourney(factory), IClassFixture<FaceMatchShippedFactory>
{
    private static Task<HttpResponseMessage> Page(HttpClient c, Guid id, byte[] bytes)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes); file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "p.jpg");
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/kyc/sessions/{id}/identity-document/primary") { Content = form };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        return c.SendAsync(req);
    }

    [Fact]
    public async Task The_same_image_sent_again_is_compared_as_the_new_page_and_never_as_the_old_one()
    {
        Reset();
        var admin = await Factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var code = "R6_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var draft = await (await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(code, $"Routed {code}", "t"))).ReadAsync<WorkflowVersionDto>();
        (await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/routing", new SetRoutingRequest("IDENTIFY_AND_ROUTE", "one-identity-document/2"), ApiHelpers.Json)).EnsureSuccessStatusCode();
        var pub = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null))).ReadAsync<WorkflowVersionDto>();
        (await admin.PostAsync($"/api/workflows/definitions/{pub.WorkflowDefinitionId}/default", null)).EnsureSuccessStatusCode();
        try
        {
            var (id, c) = await StartAsync();
            var bytes = Image(PanFront);
            (await Page(c, id, bytes)).EnsureSuccessStatusCode();
            var state = await SelfieAsync(c, id);
            if (state.Status == SessionStatus.IN_PROGRESS) await c.PostAsJsonAsync($"/api/kyc/sessions/{id}/process", new { });
            var first = Assert.Single(await Comparisons(id));

            (await admin.PostAsJsonAsync($"/api/reviews/{id}/actions", new ReviewActionRequest(ReviewAction.REQUEST_INFO,
                "Synthetic recapture.", RecaptureTarget.DOCUMENT, "Send the document again."), ApiHelpers.Json)).EnsureSuccessStatusCode();
            Assert.Empty(await Comparisons(id));

            var again = await Page(c, id, bytes);
            Assert.True(again.IsSuccessStatusCode, await again.Content.ReadAsStringAsync());
            // The document recapture reopened the selfie station too.
            var retaken = await SelfieAsync(c, id);
            if (retaken.Status == SessionStatus.IN_PROGRESS) await c.PostAsJsonAsync($"/api/kyc/sessions/{id}/process", new { });
            var second = Assert.Single(await Comparisons(id));
            var current = await Db(db => db.RouteSelections.AsNoTracking().Where(x => x.KycSessionId == id).OrderByDescending(x => x.Seq).FirstAsync());
            Assert.NotEqual(first.Id, second.Id);
            Assert.NotEqual(first.DocumentEvidenceId, second.DocumentEvidenceId);
            Assert.Equal(current.PrimaryEvidenceId, second.DocumentEvidenceId);
        }
        finally
        {
            var defs = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>();
            var seeded = defs.Single(d => d.Code == ApiHelpers.SeededDefault);
            if (!seeded.IsDefault) (await admin.PostAsync($"/api/workflows/definitions/{seeded.Id}/default", null)).EnsureSuccessStatusCode();
        }
    }
}
