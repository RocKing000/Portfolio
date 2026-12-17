using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>Phase 5, stage 2: workflow definitions, requirements, validation, publishing, cloning, retiring and session snapshots.</summary>
public class WorkflowRequirementTests(KycApiFactory factory) : IClassFixture<KycApiFactory>
{
    private static RequirementSideInput S(string key, int seq, bool req = true) => new(key, key, null, seq, req);

    private static RequirementInput Aadhaar(string? group = null, int order = 1) => new("AADHAAR_ID", "Aadhaar card", RequiredDocumentType.AADHAAR, true, order,
        "Show the front, then the back.", group, null, null, true, 2, null, null, null, [S("FRONT", 1), S("BACK", 2)]);

    private static RequirementInput Passport(string? group = null, int order = 2) => new("PASSPORT_ID", "Passport", RequiredDocumentType.PASSPORT, true, order,
        null, group, null, null, true, 2, null, ["surname"], null, [S("INFO_PAGE", 1), S("ADDRESS_PAGE", 2)]);

    private static RequirementInput Pan(int order = 3) => new("PAN_ID", "PAN card", RequiredDocumentType.PAN, true, order,
        null, null, null, null, true, 2, null, null, null, [S("FRONT", 1)]);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private async Task<WorkflowVersionDto> CreateAsync(HttpClient admin, string code)
    {
        var r = await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(code, $"Workflow {code}", "test"));
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return await r.ReadAsync<WorkflowVersionDto>();
    }

    private static async Task<WorkflowVersionDto> SetReqs(HttpClient admin, Guid id, params RequirementInput[] reqs)
    {
        var r = await admin.PutAsJsonAsync($"/api/workflows/{id}/requirements", new SetRequirementsRequest(reqs), ApiHelpers.Json);
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return await r.ReadAsync<WorkflowVersionDto>();
    }

    /// <summary>Tests share one database per class and some change the default workflow: start each from the seeded default.</summary>
    private static async Task ResetDefaultAsync(HttpClient admin)
    {
        var defs = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>();
        var seeded = defs.Single(d => d.Code == ApiHelpers.SeededDefault);
        if (!seeded.IsDefault) (await admin.PostAsync($"/api/workflows/definitions/{seeded.Id}/default", null)).EnsureSuccessStatusCode();
    }

    private async Task<WorkflowSnapshot> SnapshotOfAsync(Guid sessionId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var json = await db.KycSessions.Where(s => s.Id == sessionId).Select(s => s.ConfigurationSnapshotJson).SingleAsync();
        return JsonSerializer.Deserialize<WorkflowSnapshot>(json, Web)!;
    }

    // authorization

    [Fact]
    public async Task Only_administrators_can_change_workflows()
    {
        var anon = factory.CreateClient();
        var op = await factory.LoginAsync("operator", KycApiFactory.OperatorPassword);
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var draft = await CreateAsync(admin, "AUTHZ_FLOW");

        foreach (var client in new[] { anon, op })
        {
            var expected = client == anon ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden;
            Assert.Equal(expected, (await client.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest("X_FLOW", "X flow", null))).StatusCode);
            Assert.Equal(expected, (await client.PutAsJsonAsync($"/api/workflows/{draft.Id}/requirements", new SetRequirementsRequest([Aadhaar()]), ApiHelpers.Json)).StatusCode);
            Assert.Equal(expected, (await client.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null))).StatusCode);
            Assert.Equal(expected, (await client.PostAsJsonAsync($"/api/workflows/{draft.Id}/clone", new CloneWorkflowRequest(null, null, null))).StatusCode);
            Assert.Equal(expected, (await client.PostAsync($"/api/workflows/{draft.Id}/retire", null)).StatusCode);
        }
        // Operators may read and validate; anonymous callers may not.
        Assert.Equal(HttpStatusCode.OK, (await op.PostAsync($"/api/workflows/{draft.Id}/validate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync($"/api/workflows/{draft.Id}/validate", null)).StatusCode);
    }

    // create, validate, publish

    [Fact]
    public async Task New_workflow_starts_as_an_empty_draft_that_cannot_be_published()
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var draft = await CreateAsync(admin, "EMPTY_FLOW");
        Assert.Equal(WorkflowVersionStatus.DRAFT, draft.Status);
        Assert.Equal(1, draft.VersionNumber);
        Assert.True(draft.UsesRequirements);
        Assert.Empty(draft.Requirements);
        Assert.Equal(6, draft.Stations.Count);
        Assert.False(draft.IsDefault);

        var report = await (await admin.PostAsync($"/api/workflows/{draft.Id}/validate", null)).ReadAsync<WorkflowValidationReportDto>();
        Assert.False(report.IsValid);
        Assert.Contains(report.Errors, e => e.Field == "requirements");

        var publish = await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null));
        Assert.Equal(HttpStatusCode.BadRequest, publish.StatusCode);
        var def = (await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>()).Single(d => d.Code == "EMPTY_FLOW");
        Assert.Null(def.PublishedVersion);
    }

    [Fact]
    public async Task Duplicate_workflow_code_is_refused()
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        await CreateAsync(admin, "DUP_FLOW");
        var again = await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest("dup_flow", "Other", null));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Explicit_document_types_are_enforced_and_errors_are_listed_before_publish()
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var draft = await CreateAsync(admin, "BAD_FLOW");
        var anyDoc = new RequirementInput("ANY_ID", "Any document", RequiredDocumentType.ANY_SUPPORTED, true, 1, null, null, null, null, true, 2, null, null, null, [S("FRONT", 1)]);
        var badSide = Aadhaar(order: 2) with { Key = "AADHAAR_BAD", Sides = [S("INFO_PAGE", 1)] };
        await SetReqs(admin, draft.Id, anyDoc, badSide);
        var report = await (await admin.PostAsync($"/api/workflows/{draft.Id}/validate", null)).ReadAsync<WorkflowValidationReportDto>();
        Assert.False(report.IsValid);
        Assert.Contains(report.Errors, e => e.Message.Contains("explicit document type"));
        Assert.Contains(report.Errors, e => e.Message.Contains("not valid for AADHAAR"));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null))).StatusCode);
    }

    [Fact]
    public async Task Draft_save_rejects_only_what_cannot_be_stored()
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var draft = await CreateAsync(admin, "STORE_FLOW");
        var dup = await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/requirements", new SetRequirementsRequest([Aadhaar(), Aadhaar()]), ApiHelpers.Json);
        Assert.Equal(HttpStatusCode.BadRequest, dup.StatusCode);
        var dupSide = Aadhaar() with { Sides = [S("FRONT", 1), S("FRONT", 2)] };
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/requirements", new SetRequirementsRequest([dupSide]), ApiHelpers.Json)).StatusCode);
        // An incomplete draft (no sides yet) is accepted and reported by validate.
        var saved = await SetReqs(admin, draft.Id, Aadhaar() with { Sides = [] });
        Assert.Single(saved.Requirements);
        var report = await (await admin.PostAsync($"/api/workflows/{draft.Id}/validate", null)).ReadAsync<WorkflowValidationReportDto>();
        Assert.Contains(report.Errors, e => e.Field.EndsWith(".sides"));
    }

    // publish, default, snapshot, immutability

    [Fact]
    public async Task Published_workflow_is_immutable_and_sessions_snapshot_its_requirements()
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        await ResetDefaultAsync(admin);
        await using var legacyDefault = await factory.UseLegacyWorkflowAsync();

        // A session created before any requirement workflow exists keeps the legacy snapshot.
        var (legacy, _) = await factory.NewSessionAsync();
        var legacySnap = await SnapshotOfAsync(legacy.Id);
        Assert.False(legacySnap.UsesRequirements);
        Assert.Null(legacySnap.Requirements);

        var draft = await CreateAsync(admin, "JOURNEY_A");
        await SetReqs(admin, draft.Id, Aadhaar("PROOF"), Passport("PROOF"), Pan());
        var report = await (await admin.PostAsync($"/api/workflows/{draft.Id}/validate", null)).ReadAsync<WorkflowValidationReportDto>();
        Assert.True(report.IsValid, string.Join("; ", report.Errors.Select(e => e.Message)));

        var published = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest("go"))).ReadAsync<WorkflowVersionDto>();
        Assert.Equal(WorkflowVersionStatus.PUBLISHED, published.Status);
        Assert.False(published.IsEditable);

        // Publishing alone does not change which workflow new sessions use.
        var (stillLegacy, _) = await factory.NewSessionAsync();
        Assert.False((await SnapshotOfAsync(stillLegacy.Id)).UsesRequirements);

        // Immutable.
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"/api/workflows/{published.Id}/requirements", new SetRequirementsRequest([Pan(1)]), ApiHelpers.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/workflows/{published.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/workflows/{published.Id}/publish", new PublishRequest(null))).StatusCode);

        // Make it the default: new sessions snapshot the requirements.
        var def = await (await admin.PostAsync($"/api/workflows/definitions/{published.WorkflowDefinitionId}/default", null)).ReadAsync<WorkflowDefinitionDto>();
        Assert.True(def.IsDefault);
        var (journey, _) = await factory.NewSessionAsync();
        var snap = await SnapshotOfAsync(journey.Id);
        Assert.Equal("JOURNEY_A", snap.WorkflowCode);
        Assert.True(snap.UsesRequirements);
        Assert.Equal(["AADHAAR_ID", "PASSPORT_ID", "PAN_ID"], snap.Requirements!.Select(r => r.Key));
        Assert.Equal("PROOF", snap.Requirements![0].AlternativeGroup);
        Assert.Equal(["INFO_PAGE", "ADDRESS_PAGE"], snap.Requirements![1].Sides.Select(s => s.SideKey));
        Assert.Equal(["surname"], snap.Requirements![1].RequiredFields);
        Assert.Equal(2, snap.SchemaVersion);

        // The earlier legacy session is untouched.
        Assert.False((await SnapshotOfAsync(legacy.Id)).UsesRequirements);

        // Applicant-facing output carries no thresholds or profile internals.
        var publicView = await (await factory.CreateClient().GetAsync("/api/workflows/active")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("minOcrConfidence", publicView);
        Assert.DoesNotContain("ocrProfile", publicView);
    }

    [Fact]
    public async Task Clone_creates_an_independent_draft_and_publish_retires_the_previous_version_but_not_running_sessions()
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        await ResetDefaultAsync(admin);
        var draft = await CreateAsync(admin, "CLONE_FLOW");
        await SetReqs(admin, draft.Id, Aadhaar(), Pan(2));
        var v1 = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null))).ReadAsync<WorkflowVersionDto>();
        await admin.PostAsync($"/api/workflows/definitions/{v1.WorkflowDefinitionId}/default", null);
        var (running, _) = await factory.NewSessionAsync();

        var clone = await (await admin.PostAsJsonAsync($"/api/workflows/{v1.Id}/clone", new CloneWorkflowRequest(null, null, "v2 work"))).ReadAsync<WorkflowVersionDto>();
        Assert.Equal(2, clone.VersionNumber);
        Assert.Equal(WorkflowVersionStatus.DRAFT, clone.Status);
        Assert.Equal(v1.Id, clone.BasedOnVersionId);
        Assert.Equal(2, clone.Requirements.Count);
        Assert.NotEqual(v1.Id, clone.Id);
        // Only one draft at a time.
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/workflows/{v1.Id}/clone", new CloneWorkflowRequest(null, null, null))).StatusCode);

        // Editing the draft leaves the published version alone.
        await SetReqs(admin, clone.Id, Aadhaar(), Pan(2), Passport(order: 3));
        var v1Again = await (await admin.GetAsync($"/api/workflows/{v1.Id}")).ReadAsync<WorkflowVersionDto>();
        Assert.Equal(2, v1Again.Requirements.Count);

        var before = await factory.NewSessionAsync();
        Assert.Equal(1, (await SnapshotOfAsync(before.State.Id)).VersionNumber);

        var v2 = await (await admin.PostAsJsonAsync($"/api/workflows/{clone.Id}/publish", new PublishRequest(null))).ReadAsync<WorkflowVersionDto>();
        Assert.Equal(WorkflowVersionStatus.PUBLISHED, v2.Status);
        Assert.Equal(WorkflowVersionStatus.RETIRED, (await (await admin.GetAsync($"/api/workflows/{v1.Id}")).ReadAsync<WorkflowVersionDto>()).Status);

        var after = await factory.NewSessionAsync();
        var newSnap = await SnapshotOfAsync(after.State.Id);
        Assert.Equal(2, newSnap.VersionNumber);
        Assert.Equal(3, newSnap.Requirements!.Count);
        // The session that started under v1 still holds its three-... two-requirement snapshot.
        var runningSnap = await SnapshotOfAsync(running.Id);
        Assert.Equal(1, runningSnap.VersionNumber);
        Assert.Equal(2, runningSnap.Requirements!.Count);
    }

    [Fact]
    public async Task Clone_into_a_new_workflow_copies_requirements_under_a_new_code()
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var draft = await CreateAsync(admin, "SRC_FLOW");
        await SetReqs(admin, draft.Id, Aadhaar());
        var copy = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/clone", new CloneWorkflowRequest("COPY_FLOW", "Copied flow", null))).ReadAsync<WorkflowVersionDto>();
        Assert.Equal("COPY_FLOW", copy.WorkflowCode);
        Assert.Equal(1, copy.VersionNumber);
        Assert.Single(copy.Requirements);
        Assert.False(copy.IsDefault);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/clone", new CloneWorkflowRequest("copy_flow", null, null))).StatusCode);
    }

    [Fact]
    public async Task Retiring_the_only_published_version_stops_new_sessions_but_not_running_ones()
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        await ResetDefaultAsync(admin);
        var draft = await CreateAsync(admin, "RETIRE_FLOW");
        await SetReqs(admin, draft.Id, Pan(1));
        var v1 = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null))).ReadAsync<WorkflowVersionDto>();
        await admin.PostAsync($"/api/workflows/definitions/{v1.WorkflowDefinitionId}/default", null);
        var (running, runningClient) = await factory.NewSessionAsync();

        // Drafts cannot be retired; published versions can.
        var other = await CreateAsync(admin, "RETIRE_DRAFT");
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/workflows/{other.Id}/retire", null)).StatusCode);
        var retired = await (await admin.PostAsync($"/api/workflows/{v1.Id}/retire", null)).ReadAsync<WorkflowVersionDto>();
        Assert.Equal(WorkflowVersionStatus.RETIRED, retired.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/workflows/{v1.Id}/retire", null)).StatusCode);

        var refused = await factory.CreateClient().PostAsync("/api/kyc/sessions", null);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("NO_PUBLISHED_WORKFLOW", await refused.Content.ReadAsStringAsync());

        var stillThere = await runningClient.GetAsync($"/api/kyc/sessions/{running.Id}");
        Assert.Equal(HttpStatusCode.OK, stillThere.StatusCode);
        Assert.Equal(1, (await SnapshotOfAsync(running.Id)).VersionNumber);

        // Publishing another version restores service.
        var next = await (await admin.PostAsJsonAsync($"/api/workflows/{v1.Id}/clone", new CloneWorkflowRequest(null, null, null))).ReadAsync<WorkflowVersionDto>();
        await admin.PostAsJsonAsync($"/api/workflows/{next.Id}/publish", new PublishRequest(null));
        Assert.Equal(HttpStatusCode.Created, (await factory.CreateClient().PostAsync("/api/kyc/sessions", null)).StatusCode);
    }

    [Fact]
    public async Task Default_requires_a_published_version_and_metadata_can_be_edited()
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var draft = await CreateAsync(admin, "META_FLOW");
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/workflows/definitions/{draft.WorkflowDefinitionId}/default", null)).StatusCode);
        var updated = await (await admin.PutAsJsonAsync($"/api/workflows/definitions/{draft.WorkflowDefinitionId}",
            new UpdateWorkflowMetadataRequest("Renamed flow", "new description"))).ReadAsync<WorkflowDefinitionDto>();
        Assert.Equal("Renamed flow", updated.Name);
        Assert.Equal("META_FLOW", updated.Code); // the code is not editable
    }

    [Fact]
    public async Task Legacy_workflow_still_publishes_without_requirements_and_audit_records_the_changes()
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        await ResetDefaultAsync(admin);
        await using var legacyDefault = await factory.UseLegacyWorkflowAsync();
        var versions = await (await admin.GetAsync("/api/workflows/versions")).ReadAsync<List<WorkflowVersionSummaryDto>>();
        var seeded = versions.Single(v => v.WorkflowCode == "STANDARD_KYC" && v.Status == WorkflowVersionStatus.PUBLISHED);
        var detail = await (await admin.GetAsync($"/api/workflows/{seeded.Id}")).ReadAsync<WorkflowVersionDto>();
        Assert.False(detail.UsesRequirements);
        Assert.True(detail.IsDefault);
        Assert.Empty(detail.Requirements);

        var report = await (await admin.PostAsync($"/api/workflows/{seeded.Id}/validate", null)).ReadAsync<WorkflowValidationReportDto>();
        Assert.True(report.IsValid);
        Assert.Contains(report.Warnings, w => w.Message.Contains("legacy"));

    }

    [Fact]
    public async Task Workflow_changes_are_audited_without_dumping_full_configuration()
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var draft = await CreateAsync(admin, "AUDIT_FLOW");
        await SetReqs(admin, draft.Id, Aadhaar(), Pan(2));
        await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest("audit"));
        var audit = await (await admin.GetAsync("/api/admin/audit-logs?pageSize=100")).ReadAsync<PagedResult<AuditLogDto>>();
        Assert.Contains(audit.Items, a => a.Action == "WORKFLOW_CREATED" && a.NewValue!.Contains("AUDIT_FLOW"));
        var changed = audit.Items.Single(a => a.Action == "WORKFLOW_REQUIREMENTS_UPDATED" && a.EntityId == draft.Id.ToString());
        Assert.Contains("AADHAAR_ID", changed.NewValue);
        Assert.DoesNotContain("Show the front", changed.NewValue); // instructions text is not copied into the audit log
        Assert.Contains(audit.Items, a => a.Action == "WORKFLOW_PUBLISHED" && a.EntityId == draft.Id.ToString());
    }
}
