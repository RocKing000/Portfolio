using System.Net.Http.Json;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Microsoft.EntityFrameworkCore;

namespace Kyc.Tests.Integration;

public partial class RequirementCaptureTests
{
    /// <summary>
    /// F1. A requirement that was routed by identification is held by the pages of its effective route. Before the fix, the snapshot's
    /// own side list decided, so a document whose identification never completed (or whose route is missing pages) still counted as held.
    /// </summary>
    [Fact]
    public async Task F1_a_routed_requirement_is_approvable_only_when_its_effective_route_holds_every_required_page()
    {
        var admin = await AdminAsync();
        await UseWorkflowAsync(admin, R("PAN_DOC", RequiredDocumentType.PAN, 1));
        try
        {
            var (state, client) = await StartedAsync();
            factory.Processing.CaptureIssues = ["BLURRY", "NO_DOCUMENT_TEXT"];
            await OkAsync(await CapReqAsync(client, state.Id, "PAN_DOC", "FRONT", 0, extra: Assisted));
            factory.Processing.CaptureIssues = [];
            (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).EnsureSuccessStatusCode();
            var final = await (await client.GetAsync($"/api/kyc/sessions/{state.Id}")).ReadAsync<SessionStateDto>();
            if (final.Status == SessionStatus.IN_PROGRESS)
                await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/process", new { });
            var staff = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);

            // The page exists on the legacy side list, but its requirement went through identification and no route was established.
            await WithDbAsync(async db =>
            {
                var evidence = await db.CapturedEvidence.SingleAsync(e => e.KycSessionId == state.Id && e.RequirementKey == "PAN_DOC" && e.IsCurrent);
                db.IdentificationAttempts.Add(new DocumentIdentificationAttempt
                {
                    Id = Guid.NewGuid(), KycSessionId = state.Id, RequirementKey = "PAN_DOC", EvidenceId = evidence.Id, EvidenceSha256 = evidence.Sha256,
                    AttemptSeq = 1, Operation = "INTAKE", IsCompleted = false, TechnicalFailure = "UNAVAILABLE", SnapshotHash = new string('a', 64),
                    RouteCatalogueVersion = "routes/1", RouteCatalogueHash = new string('b', 64), CreatedAt = DateTimeOffset.UtcNow,
                });
                await db.SaveChangesAsync();
                return 0;
            });
            var refused = await factory.ApproveByExceptionAsync(staff, state.Id);
            Assert.Contains("ORIGINALS_UNAVAILABLE", await refused.Content.ReadAsStringAsync());

            // The route is established and the single PAN page is bound to it: now it holds.
            await WithDbAsync(async db =>
            {
                var evidence = await db.CapturedEvidence.SingleAsync(e => e.KycSessionId == state.Id && e.RequirementKey == "PAN_DOC" && e.IsCurrent);
                var attempt = new DocumentIdentificationAttempt
                {
                    Id = Guid.NewGuid(), KycSessionId = state.Id, RequirementKey = "PAN_DOC", EvidenceId = evidence.Id, EvidenceSha256 = evidence.Sha256,
                    AttemptSeq = 2, Operation = "INTAKE", IsCompleted = true, Outcome = "IDENTIFIED", DocumentType = "PAN", PageRole = "FRONT",
                    SnapshotHash = new string('a', 64), RouteCatalogueVersion = "routes/1", RouteCatalogueHash = new string('b', 64), CreatedAt = DateTimeOffset.UtcNow,
                };
                db.IdentificationAttempts.Add(attempt);
                await db.SaveChangesAsync();
                var selection = new DocumentRouteSelection
                {
                    Id = Guid.NewGuid(), KycSessionId = state.Id, RequirementKey = "PAN_DOC", Seq = 1, DocumentType = "PAN",
                    IdentificationAttemptId = attempt.Id, PrimaryEvidenceId = evidence.Id, Operation = "INTAKE", CreatedAt = DateTimeOffset.UtcNow,
                };
                db.RouteSelections.Add(selection);
                await db.SaveChangesAsync();
                evidence.RouteSelectionId = selection.Id;
                evidence.SideKey = "FRONT";
                evidence.IdentificationAttemptId = attempt.Id;
                // What the lifecycle writes with the binding: the progress of the page names the selection and the page it holds.
                var progress = await db.SessionRequirementProgress.SingleAsync(p => p.KycSessionId == state.Id && p.RequirementKey == "PAN_DOC" && p.SideKey == "FRONT");
                Assert.Equal(evidence.Id, progress.CurrentEvidenceId);
                progress.RouteSelectionId = selection.Id;
                await db.SaveChangesAsync();
                return 0;
            });
            (await factory.ApproveByExceptionAsync(staff, state.Id)).EnsureSuccessStatusCode();
        }
        finally { factory.Processing.CaptureIssues = []; await ResetAsync(admin); }
    }
}
