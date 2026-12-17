using System.Net.Http.Headers;
using System.Net.Http.Json;
using Kyc.API.DTOs;
using Kyc.API.Models;
using static Kyc.Tests.ScriptedIdentification;

namespace Kyc.Tests.Integration;

/// <summary>
/// ORCHESTRATION ONLY. Scripted identification drives the applicant API for each document type to the end of document capture.
/// Nothing is read or verified: the Aadhaar secure QR, PAN issuer check, passport chip and issuer check, speech, PAD, injection
/// and a face-match model do not exist, so none of these journeys can or does end in an approval.
/// </summary>
public sealed class ScriptedJourneyTests(RoutedFactory factory) : IClassFixture<RoutedFactory>
{
    public static IEnumerable<object[]> Journeys() =>
    [
        [new byte[] { AadhaarFront, AadhaarBack }],
        [new byte[] { PanFront }],
        [new byte[] { PassportInfo, PassportAddress }],
    ];

    [Theory]
    [MemberData(nameof(Journeys))]
    public async Task A_scripted_journey_leaves_document_capture_with_every_page_and_is_never_approved(byte[] pages)
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var code = "R5_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var draft = await (await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(code, $"Routed {code}", "t"))).ReadAsync<WorkflowVersionDto>();
        (await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/routing", new SetRoutingRequest("IDENTIFY_AND_ROUTE", "one-identity-document/2"), ApiHelpers.Json)).EnsureSuccessStatusCode();
        var pub = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null))).ReadAsync<WorkflowVersionDto>();
        (await admin.PostAsync($"/api/workflows/definitions/{pub.WorkflowDefinitionId}/default", null)).EnsureSuccessStatusCode();
        try
        {
            var (state, c) = await factory.NewSessionAsync();
            var id = (await (await c.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).ReadAsync<SessionStateDto>()).Id;
            for (var i = 0; i < pages.Length; i++)
            {
                var form = new MultipartFormDataContent();
                var file = new ByteArrayContent(Image(pages[i])); file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                form.Add(file, "file", "p.jpg");
                var req = new HttpRequestMessage(HttpMethod.Post, $"/api/kyc/sessions/{id}/identity-document/{(i == 0 ? "primary" : "additional")}") { Content = form };
                req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
                var r = await c.SendAsync(req);
                Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            }
            var after = await (await c.GetAsync($"/api/kyc/sessions/{id}")).ReadAsync<SessionStateDto>();
            Assert.Equal(SessionStatus.IN_PROGRESS, after.Status); Assert.Equal(VerificationOutcome.PENDING, after.Outcome);
            Assert.NotEqual(StationKey.DOCUMENT_CAPTURE, after.CurrentStation); // capture is complete; the next station is the selfie
        }
        finally
        {
            var defs = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>();
            var seeded = defs.Single(d => d.Code == ApiHelpers.SeededDefault);
            if (!seeded.IsDefault) (await admin.PostAsync($"/api/workflows/definitions/{seeded.Id}/default", null)).EnsureSuccessStatusCode();
        }
    }
}
