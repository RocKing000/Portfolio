using System.Net;
using System.Net.Http.Json;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

public class KycApiTests(KycApiFactory factory) : IClassFixture<KycApiFactory>
{
    [Fact]
    public async Task Session_creation_snapshots_active_workflow_and_logs_event()
    {
        factory.Processing.Outcome = "SUCCESS";
        var (state, _) = await factory.NewSessionAsync();

        Assert.Equal(SessionStatus.CREATED, state.Status);
        Assert.Equal(6, state.Stations.Count);
        Assert.Matches(@"^KYC-\d{8}-[A-Z2-9]{6}$", state.Reference);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var session = await db.KycSessions.SingleAsync(s => s.Id == state.Id);
        Assert.Contains("DOCUMENT_CAPTURE", session.ConfigurationSnapshotJson);
        Assert.Equal(64, session.AccessTokenHash.Length); // only the SHA-256 hash of the token is stored
        var events = await db.KycSessionEvents.Where(e => e.KycSessionId == state.Id).Select(e => e.EventType).ToListAsync();
        Assert.Contains(KycEventType.SESSION_CREATED, events);
    }

    [Fact]
    public async Task Full_workflow_with_processing_reaches_demo_result_and_records_events()
    {
        await using var _ = await factory.UseLegacyWorkflowAsync(); // the single-document station path
        factory.Processing.Outcome = "SUCCESS";
        var (state, client) = await factory.NewSessionAsync();
        var id = state.Id;

        (await client.PostAsJsonAsync($"/api/kyc/sessions/{id}/start", new StartSessionRequest(null, 1, "user", 1280, 720))).EnsureSuccessStatusCode();
        (await client.CaptureAsync(id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        var afterDoc = await (await client.CaptureAsync(id, EvidenceType.DOCUMENT_BACK)).ReadAsync<SessionStateDto>();
        Assert.Equal(StationKey.SELFIE_CAPTURE, afterDoc.CurrentStation);
        Assert.Equal("PAN", afterDoc.DocumentType);

        var final = await (await client.CaptureAsync(id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();
        // The checks "pass", but they are simulated or unapproved: a person decides.
        Assert.Equal(SessionStatus.MANUAL_REVIEW, final.Status);
        Assert.Equal(VerificationOutcome.MANUAL_REVIEW, final.Outcome);
        Assert.True(final.IsDemo);

        var result = await (await client.GetAsync($"/api/kyc/sessions/{id}/result")).ReadAsync<KycResultDto>();
        Assert.True(result.IsDemo);
        // Phase 2: OCR is a real (local) engine, so not every result is simulated; biometric checks still are.
        Assert.False(result.AllResultsSimulated);
        Assert.False(result.Ocr!.IsMock);
        // Phase 3 decision: the seeded face match is disabled in the default workflow, so no similarity is produced or shown.
        Assert.Null(result.FaceMatch);
        Assert.True(result.Liveness!.IsMock); // legacy mock liveness (Liveness:Enabled is false)
        Assert.Contains(result.ExtractedFields, f => f.Field == "name" && f.Value == "SAMPLE PERSON");
        Assert.Contains(result.ExtractedFields, f => f.Field == "panNumber" && f.Value == "XXXXXX234E");
        Assert.Equal(CheckStatus.SIMULATED, result.Liveness!.Status);

        var events = (await (await client.GetAsync($"/api/kyc/sessions/{id}/events")).ReadAsync<List<SessionEventDto>>())
            .Select(e => e.EventType).ToList();
        Assert.Equal(KycEventType.SESSION_CREATED, events.First());
        // Waiting for a person: nothing is completed and nothing is deleted.
        Assert.Equal(KycEventType.MANUAL_REVIEW_REQUIRED, events.Last());
        Assert.DoesNotContain(KycEventType.KYC_COMPLETED, events);
        Assert.DoesNotContain(KycEventType.EVIDENCE_DELETED, events);
        foreach (var t in new[] { KycEventType.OCR_STARTED, KycEventType.OCR_COMPLETED, KycEventType.DOCUMENT_VALIDATED,
                     KycEventType.LIVENESS_COMPLETED })
            Assert.Contains(t, events);
        Assert.DoesNotContain(KycEventType.FACE_MATCH_COMPLETED, events);
        // OCR values never leak into the event log.
        var raw = await client.GetStringAsync($"/api/kyc/sessions/{id}/events");
        Assert.DoesNotContain("SAMPLE PERSON", raw);
    }

    [Fact]
    public async Task Face_mismatch_exhausting_retries_goes_to_manual_review()
    {
        factory.Processing.Outcome = "SUCCESS";
        var (state, client) = await factory.NewSessionAsync();
        var id = state.Id;
        await client.PostAsJsonAsync($"/api/kyc/sessions/{id}/start", new { });
        await client.CaptureAsync(id, EvidenceType.DOCUMENT_FRONT);
        await client.CaptureAsync(id, EvidenceType.DOCUMENT_BACK);

        factory.Processing.Outcome = "LOW_FACE";
        SessionStateDto s = null!;
        for (var i = 0; i < 3; i++) // default: 2 retries then MANUAL_REVIEW
            s = await (await client.CaptureAsync(id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();
        factory.Processing.Outcome = "SUCCESS";

        Assert.Equal(SessionStatus.MANUAL_REVIEW, s.Status);
        Assert.Equal(StationStatus.MANUAL_REVIEW, s.Stations.Single(x => x.Key == StationKey.BIOMETRIC_VERIFICATION).Status);
        Assert.Equal(2, s.Stations.Single(x => x.Key == StationKey.BIOMETRIC_VERIFICATION).RetriesUsed);
    }

    [Fact]
    public async Task Processing_unavailable_keeps_station_pending_and_can_be_retried()
    {
        factory.Processing.Outcome = "SUCCESS";
        var (state, client) = await factory.NewSessionAsync();
        var id = state.Id;
        await client.PostAsJsonAsync($"/api/kyc/sessions/{id}/start", new { });
        await client.CaptureAsync(id, EvidenceType.DOCUMENT_FRONT);

        factory.Processing.Outcome = "UNAVAILABLE";
        var pending = await (await client.CaptureAsync(id, EvidenceType.DOCUMENT_BACK)).ReadAsync<SessionStateDto>();
        Assert.True(pending.ProcessingPending);
        Assert.Equal(StationKey.DOCUMENT_VERIFICATION, pending.CurrentStation);

        factory.Processing.Outcome = "SUCCESS";
        var resumed = await (await client.PostAsync($"/api/kyc/sessions/{id}/process", null)).ReadAsync<SessionStateDto>();
        Assert.Equal(StationKey.SELFIE_CAPTURE, resumed.CurrentStation);
    }

    [Fact]
    public async Task Session_token_is_required_and_scoped_to_its_session()
    {
        var (a, clientA) = await factory.NewSessionAsync();
        var (b, _) = await factory.NewSessionAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await factory.CreateClient().GetAsync($"/api/kyc/sessions/{a.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await clientA.GetAsync($"/api/kyc/sessions/{b.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await clientA.GetAsync($"/api/kyc/sessions/{a.Id}")).StatusCode);
    }

    [Fact]
    public async Task Upload_validation_rejects_non_images_and_oversized_files()
    {
        var (state, client) = await factory.NewSessionAsync();
        await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { });

        var gif = "GIF89a"u8.ToArray().Concat(new byte[4000]).ToArray();
        var r1 = await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT, gif);
        Assert.Equal(HttpStatusCode.BadRequest, r1.StatusCode);

        var r2 = await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT, ApiHelpers.Jpeg(5 * 1024 * 1024 + 10));
        Assert.Equal(HttpStatusCode.BadRequest, r2.StatusCode);
    }

    [Fact]
    public async Task Admin_endpoints_enforce_roles()
    {
        var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/dashboard")).StatusCode);

        var op = await factory.LoginAsync("operator", KycApiFactory.OperatorPassword);
        Assert.Equal(HttpStatusCode.OK, (await op.GetAsync("/api/admin/dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await op.GetAsync("/api/admin/sessions")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync("/api/admin/audit-logs")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync("/api/workflows/drafts", new { })).StatusCode);

        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/admin/audit-logs")).StatusCode);
    }

    [Fact]
    public async Task Login_rejects_bad_password_and_logout_revokes_token()
    {
        var bad = await factory.CreateClient().PostAsJsonAsync("/api/auth/login", new LoginRequest("admin", "wrong-password"));
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);

        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var me = await (await admin.GetAsync("/api/auth/me")).ReadAsync<UserDto>();
        Assert.Contains(Roles.Administrator, me.Roles);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync("/api/auth/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task Staff_can_read_but_not_drive_applicant_sessions()
    {
        var (state, _) = await factory.NewSessionAsync();
        var op = await factory.LoginAsync("operator", KycApiFactory.OperatorPassword);
        Assert.Equal(HttpStatusCode.OK, (await op.GetAsync($"/api/kyc/sessions/{state.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).StatusCode);
    }

    [Fact]
    public async Task Public_active_workflow_hides_thresholds()
    {
        var json = await factory.CreateClient().GetStringAsync("/api/workflows/active");
        Assert.Contains("DOCUMENT_CAPTURE", json);
        Assert.DoesNotContain("minConfidence", json);
    }
}

/// <summary>Separate database: these tests publish new workflow versions.</summary>
public class WorkflowVersioningTests(KycApiFactory factory) : IClassFixture<KycApiFactory>
{
    private static UpdateStationRequest ToUpdate(StationConfigurationDto s) => new(
        s.Title, s.Instructions, s.IsEnabled, s.CaptureType, s.RequireBackSide, s.OcrEnabled, s.FraudCheckEnabled,
        s.FaceMatchEnabled, s.LivenessEnabled, s.MinConfidence, s.LivenessThreshold, s.MaxRetries, s.TimeoutSeconds,
        s.FailureAction, s.AlwaysRequireManualReview);

    [Fact]
    public async Task Published_version_applies_to_new_sessions_only()
    {
        await using var legacyDefault = await factory.UseLegacyWorkflowAsync(); // versions of the single-document workflow
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var (existing, existingClient) = await factory.NewSessionAsync();
        Assert.Equal(1, existing.WorkflowVersion);

        var draft = await (await admin.PostAsJsonAsync("/api/workflows/drafts", new CreateDraftRequest("test"))).ReadAsync<WorkflowVersionDto>();
        Assert.Equal(WorkflowVersionStatus.DRAFT, draft.Status);
        Assert.Equal(2, draft.VersionNumber);

        // A second draft is not allowed while one exists.
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/workflows/drafts", new { })).StatusCode);

        var capture = draft.Stations.Single(s => s.Key == StationKey.DOCUMENT_CAPTURE);
        var update = ToUpdate(capture) with { Title = "Scan ID card", RequireBackSide = false };
        (await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/stations/DOCUMENT_CAPTURE", update, ApiHelpers.Json)).EnsureSuccessStatusCode();

        // Sessions created before publishing still get v1.
        var (beforePublish, _) = await factory.NewSessionAsync();
        Assert.Equal(1, beforePublish.WorkflowVersion);

        (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest("go"))).EnsureSuccessStatusCode();

        var (fresh, _) = await factory.NewSessionAsync();
        Assert.Equal(2, fresh.WorkflowVersion);
        Assert.Equal("Scan ID card", fresh.Stations[1].Title);
        Assert.False(fresh.Stations[1].RequireBackSide);

        var old = await (await existingClient.GetAsync($"/api/kyc/sessions/{existing.Id}")).ReadAsync<SessionStateDto>();
        Assert.Equal(1, old.WorkflowVersion);
        Assert.Equal("Document Capture", old.Stations[1].Title);
        Assert.True(old.Stations[1].RequireBackSide);

        // Existing v1 session continues with v1 rules (back side still required).
        await existingClient.PostAsJsonAsync($"/api/kyc/sessions/{existing.Id}/start", new { });
        var afterFront = await (await existingClient.CaptureAsync(existing.Id, EvidenceType.DOCUMENT_FRONT)).ReadAsync<SessionStateDto>();
        Assert.Equal(EvidenceType.DOCUMENT_BACK, afterFront.ExpectedCapture);

        // The seeded one-document workflow has a version 1 of its own, so only this workflow's versions are read.
        var versions = (await (await admin.GetAsync("/api/workflows/versions")).ReadAsync<List<WorkflowVersionSummaryDto>>())
            .Where(v => v.WorkflowCode == Kyc.API.Services.Workflow.DefaultWorkflow.Code).ToList();
        Assert.Equal(WorkflowVersionStatus.PUBLISHED, versions.Single(v => v.VersionNumber == 2).Status);
        Assert.Equal(WorkflowVersionStatus.RETIRED, versions.Single(v => v.VersionNumber == 1).Status);

        var audit = await (await admin.GetAsync("/api/admin/audit-logs")).ReadAsync<PagedResult<AuditLogDto>>();
        var stationAudit = audit.Items.Single(a => a.Action == "STATION_UPDATED" && a.EntityId == "2:DOCUMENT_CAPTURE");
        Assert.Equal("admin", stationAudit.UserName);
        Assert.Contains("Document Capture", stationAudit.PreviousValue);
        Assert.Contains("Scan ID card", stationAudit.NewValue);
        Assert.DoesNotContain("instructions", stationAudit.NewValue); // only changed fields are audited
        Assert.Contains(audit.Items, a => a.Action == "WORKFLOW_PUBLISHED");
    }

    [Fact]
    public async Task Invalid_configuration_cannot_be_saved_or_published()
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var draftResponse = await admin.PostAsJsonAsync("/api/workflows/drafts", new { });
        var versions = await (await admin.GetAsync("/api/workflows/versions")).ReadAsync<List<WorkflowVersionSummaryDto>>();
        var draftId = versions.Single(v => v.Status == WorkflowVersionStatus.DRAFT).Id;
        var draft = await (await admin.GetAsync($"/api/workflows/{draftId}")).ReadAsync<WorkflowVersionDto>();

        var result = ToUpdate(draft.Stations.Single(s => s.Key == StationKey.VERIFICATION_RESULT)) with { IsEnabled = false };
        var r = await admin.PutAsJsonAsync($"/api/workflows/{draftId}/stations/VERIFICATION_RESULT", result, ApiHelpers.Json);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);

        var selfie = ToUpdate(draft.Stations.Single(s => s.Key == StationKey.SELFIE_CAPTURE)) with { IsEnabled = false };
        (await admin.PutAsJsonAsync($"/api/workflows/{draftId}/stations/SELFIE_CAPTURE", selfie, ApiHelpers.Json)).EnsureSuccessStatusCode();
        var publish = await admin.PostAsJsonAsync($"/api/workflows/{draftId}/publish", new { });
        Assert.Equal(HttpStatusCode.BadRequest, publish.StatusCode);
        Assert.Contains("BIOMETRIC_VERIFICATION.isEnabled", await publish.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/workflows/{draftId}")).StatusCode);
        _ = draftResponse;
    }
}
