using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kyc.API.Services.Identification;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kyc.Tests.Unit;

/// <summary>identify/1 client: signing compatibility with the Python service, response authentication and binding, and the rule
/// that no technical failure is ever an identification. A scripted handler stands in for the service; nothing is called.</summary>
public sealed class IdentificationClientTests
{
    private const string Key = "vector-key";
    private static readonly byte[] Image = [1, 2, 3, 4, 5, 6, 7, 8];
    private static readonly string Hash = Convert.ToHexStringLower(SHA256.HashData(Image));
    private static readonly Guid RequestId = Guid.NewGuid();

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> Routes = new Dictionary<string, IReadOnlyList<string>>
    {
        ["AADHAAR"] = new[] { "FRONT", "BACK" }, ["PAN"] = new[] { "FRONT" }, ["PASSPORT"] = new[] { "INFO_PAGE", "ADDRESS_PAGE" },
    };

    private static IdentifyInput Input(IdentifyOperation op = IdentifyOperation.INTAKE, ExpectedPage? expected = null) => new(
        RequestId, op, Guid.NewGuid(), Hash, "image/jpeg", Image, Routes, expected, new string('a', 64), "routes/1", new string('b', 64), "p/1", null);

    // vectors computed by ai-engine/modules/identification/security.py
    [Fact]
    public void The_request_signature_equals_the_value_the_python_service_computes()
    {
        var sig = IdentifySigning.SignRequest("vector-key", "POST", IdentifyContract.Path, "1700000000",
            "0123456789abcdef0123456789abcdef", Encoding.UTF8.GetBytes("{\"a\":1}"));
        Assert.Equal("5930f540f3b1c68bae32096afe5971882f5437e4e94f57ff0b817d1cd191885a", sig);
    }

    [Fact]
    public void The_response_mac_equals_the_python_value_for_numbers_nulls_escapes_and_key_order()
    {
        using var doc = JsonDocument.Parse("{\"b\":[1.0,2,\"é\\n\\\"x\"],\"a\":null,\"c\":{\"z\":true,\"y\":0.85},\"responseMac\":\"zzz\"}");
        Assert.Equal("aea35b031692d5eb89e275fa12be399a3bd16736023952611a1797e4e0c7c709", IdentifySigning.ResponseMac("vector-key", doc.RootElement));
    }

    // scripted service
    private sealed class Script(Func<HttpRequestMessage, byte[], Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        public HttpRequestMessage? Seen; public byte[] SeenBody = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen = request; SeenBody = await request.Content!.ReadAsByteArrayAsync(ct);
            return await reply(request, SeenBody);
        }
    }

    private static string Signed(JsonObject body)
    {
        body.Remove("responseMac");
        using var doc = JsonDocument.Parse(body.ToJsonString());
        body["responseMac"] = IdentifySigning.ResponseMac(Key, doc.RootElement);
        return body.ToJsonString();
    }

    private static JsonObject Answer(string outcome = "IDENTIFIED", string? type = "PAN", string? role = "FRONT", Action<JsonObject>? tweak = null)
    {
        var o = new JsonObject
        {
            ["contractVersion"] = "identify/1", ["requestId"] = RequestId.ToString(), ["requestNonce"] = "n".PadRight(32, 'n'),
            ["evidenceSha256"] = Hash, ["outcome"] = outcome, ["documentType"] = type, ["pageRole"] = role,
            ["typeBasis"] = "CLASSIFIER", ["roleBasis"] = "IMPLIED_SINGLE_PAGE_ROUTE", ["confidence"] = 1.0,
            ["scores"] = new JsonObject { ["PAN"] = 10.5 },
            ["versions"] = new JsonObject { ["catalogue"] = "c", ["registry"] = "r", ["ruleSet"] = "identify-rules/1", ["provider"] = "p",
                ["policy"] = new JsonObject { ["version"] = "pol", ["calibrated"] = false, ["thresholdSource"] = "inherited" } },
            ["echo"] = new JsonObject { ["snapshotHash"] = new string('a', 64), ["routeCatalogueVersion"] = "routes/1",
                ["routeCatalogueHash"] = new string('b', 64), ["policyVersion"] = "p/1",
                ["candidateTypes"] = new JsonArray("AADHAAR", "PAN", "PASSPORT") },
            ["warnings"] = new JsonArray(), ["isSimulated"] = false,
        };
        tweak?.Invoke(o);
        return o;
    }

    private static (IdentificationClient Client, Script Handler) Client(Func<HttpRequestMessage, byte[], Task<HttpResponseMessage>> reply, string? key = Key)
    {
        var h = new Script(reply);
        return (new IdentificationClient(new HttpClient(h) { BaseAddress = new Uri("http://127.0.0.1:8000/") }, key, TimeProvider.System,
            NullLogger<IdentificationClient>.Instance), h);
    }

    private static Task<HttpResponseMessage> Json200(string json) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    private static Task<HttpResponseMessage> Status(HttpStatusCode s, string json = "{}") => Task.FromResult(new HttpResponseMessage(s)
        { Content = new StringContent(json, Encoding.UTF8, "application/json") });

    [Fact]
    public async Task An_authentic_bound_identification_is_established_and_the_request_was_correctly_signed()
    {
        var (client, handler) = Client((_, _) => Json200(Signed(Answer())));
        var r = await client.IdentifyAsync(Input());
        Assert.True(r.Established);
        Assert.Equal(("PAN", "FRONT"), (r.DocumentType, r.PageRole));
        Assert.False(r.PolicyCalibrated);

        var req = handler.Seen!;
        var ts = req.Headers.GetValues(IdentifyContract.TimestampHeader).Single();
        var nonce = req.Headers.GetValues(IdentifyContract.NonceHeader).Single();
        Assert.Equal(IdentifySigning.SignRequest(Key, "POST", "/api/v1/document/identify", ts, nonce, handler.SeenBody),
            req.Headers.GetValues(IdentifyContract.SignatureHeader).Single());
        Assert.Matches("^[0-9a-f]{32}$", nonce);

        var sent = JsonNode.Parse(handler.SeenBody)!;
        Assert.Equal("PRIMARY_FIRST", (string?)sent["pageOrderPolicy"]);
        Assert.Equal(["AADHAAR", "PAN", "PASSPORT"], sent["candidateTypes"]!.AsArray().Select(x => (string?)x));
        Assert.Null(sent["documentTypeHint"]); // there is no way to send a hint
        Assert.Equal(Hash, (string?)sent["evidence"]!["sha256"]);
        Assert.Equal(Image.Length, (int?)sent["evidence"]!["sizeBytes"]);
    }

    [Theory]
    [InlineData("UNSUPPORTED_DOCUMENT")] [InlineData("UNCERTAIN_TYPE")] [InlineData("NOT_ACCEPTED_BY_WORKFLOW")] [InlineData("UNCERTAIN_ROLE")]
    [InlineData("ROLE_NOT_IN_ROUTE")] [InlineData("PRIMARY_PAGE_REQUIRED")] [InlineData("PAGE_TYPE_MISMATCH")] [InlineData("PAGE_ROLE_MISMATCH")]
    public async Task A_completed_answer_that_is_not_IDENTIFIED_is_an_outcome_and_establishes_nothing(string outcome)
    {
        var (client, _) = Client((_, _) => Json200(Signed(Answer(outcome, type: null, role: null))));
        var r = await client.IdentifyAsync(Input());
        Assert.True(r.Completed);
        Assert.False(r.Established);
        Assert.Equal(Enum.Parse<IdentifyOutcome>(outcome), r.Outcome);
    }

    [Fact]
    public async Task A_tampered_or_unsigned_response_is_not_authentic()
    {
        var signed = Signed(Answer());
        var tampered = signed.Replace("\"PAN\"", "\"AADHAAR\"");
        Assert.Equal(IdentifyTechnicalFailure.RESPONSE_NOT_AUTHENTIC, (await Client((_, _) => Json200(tampered)).Client.IdentifyAsync(Input())).Failure);
        var noMac = Answer(); noMac.Remove("responseMac");
        Assert.Equal(IdentifyTechnicalFailure.RESPONSE_NOT_AUTHENTIC, (await Client((_, _) => Json200(noMac.ToJsonString())).Client.IdentifyAsync(Input())).Failure);
        // signed with another key
        using var doc = JsonDocument.Parse(Answer().ToJsonString());
        var other = Answer(); other["responseMac"] = IdentifySigning.ResponseMac("other-key", doc.RootElement);
        Assert.Equal(IdentifyTechnicalFailure.RESPONSE_NOT_AUTHENTIC, (await Client((_, _) => Json200(other.ToJsonString())).Client.IdentifyAsync(Input())).Failure);
    }

    [Theory]
    [InlineData("requestId")] [InlineData("evidenceSha256")] [InlineData("snapshot")] [InlineData("catalogueHash")] [InlineData("policy")]
    [InlineData("candidates")] [InlineData("contract")]
    public async Task An_authentic_answer_to_a_different_request_is_refused(string what)
    {
        var (client, _) = Client((_, _) => Json200(Signed(Answer(tweak: o =>
        {
            switch (what)
            {
                case "requestId": o["requestId"] = Guid.NewGuid().ToString(); break;
                case "evidenceSha256": o["evidenceSha256"] = new string('0', 64); break;
                case "snapshot": o["echo"]!["snapshotHash"] = new string('c', 64); break;
                case "catalogueHash": o["echo"]!["routeCatalogueHash"] = new string('c', 64); break;
                case "policy": o["echo"]!["policyVersion"] = "p/2"; break;
                case "candidates": o["echo"]!["candidateTypes"] = new JsonArray("PAN"); break;
                case "contract": o["contractVersion"] = "identify/2"; break;
            }
        }))));
        Assert.Equal(IdentifyTechnicalFailure.RESPONSE_BINDING_MISMATCH, (await client.IdentifyAsync(Input())).Failure);
    }

    [Fact]
    public async Task An_answer_outside_the_permitted_routes_is_not_believed()
    {
        var wrongType = Client((_, _) => Json200(Signed(Answer(type: "DRIVING_LICENSE", role: "FRONT")))).Client;
        Assert.Equal(IdentifyTechnicalFailure.INVALID_RESPONSE, (await wrongType.IdentifyAsync(Input())).Failure);
        var wrongRole = Client((_, _) => Json200(Signed(Answer(type: "PAN", role: "BACK")))).Client;
        Assert.Equal(IdentifyTechnicalFailure.INVALID_RESPONSE, (await wrongRole.IdentifyAsync(Input())).Failure);
        var missing = Client((_, _) => Json200(Signed(Answer(type: null, role: null)))).Client;
        Assert.False((await missing.IdentifyAsync(Input())).Established);
    }

    [Fact]
    public async Task A_simulated_engine_is_a_technical_failure_even_when_authentic()
    {
        var unavailable = Client((_, _) => Json200(Signed(Answer("UNAVAILABLE", null, null, o => { o["isSimulated"] = true; })))).Client;
        var r = await unavailable.IdentifyAsync(Input());
        Assert.Equal(IdentifyTechnicalFailure.SIMULATED_ENGINE, r.Failure);
        Assert.False(r.Completed);
        var claimsIdentified = Client((_, _) => Json200(Signed(Answer(tweak: o => o["isSimulated"] = true)))).Client;
        Assert.False((await claimsIdentified.IdentifyAsync(Input())).Established);
    }

    [Theory]
    [InlineData(401, "IDENTIFY_SIGNATURE_INVALID", IdentifyTechnicalFailure.AUTHENTICATION_FAILED)]
    [InlineData(401, "IDENTIFY_STALE_REQUEST", IdentifyTechnicalFailure.STALE_OR_REPLAYED)]
    [InlineData(409, "IDENTIFY_REPLAYED", IdentifyTechnicalFailure.STALE_OR_REPLAYED)]
    [InlineData(503, "IDENTIFY_NOT_CONFIGURED", IdentifyTechnicalFailure.NOT_CONFIGURED)]
    [InlineData(503, "OCR_NOT_READY", IdentifyTechnicalFailure.UNAVAILABLE)]
    [InlineData(504, "OCR_TIMEOUT", IdentifyTechnicalFailure.UNAVAILABLE)]
    [InlineData(422, "EVIDENCE_HASH_MISMATCH", IdentifyTechnicalFailure.REFUSED)]
    [InlineData(500, "INTERNAL_ERROR", IdentifyTechnicalFailure.SERVICE_ERROR)]
    public async Task Every_refusal_is_a_named_technical_failure_never_an_identification(int status, string code, IdentifyTechnicalFailure expected)
    {
        var (client, _) = Client((_, _) => Status((HttpStatusCode)status, $"{{\"error\":\"{code}\"}}"));
        var r = await client.IdentifyAsync(Input());
        Assert.Equal(expected, r.Failure);
        Assert.False(r.Completed);
        Assert.False(r.Established);
    }

    [Fact]
    public async Task Unreachable_timed_out_and_malformed_are_technical_failures()
    {
        Assert.Equal(IdentifyTechnicalFailure.UNAVAILABLE,
            (await Client((_, _) => throw new HttpRequestException("down")).Client.IdentifyAsync(Input())).Failure);
        Assert.Equal(IdentifyTechnicalFailure.TIMEOUT,
            (await Client((_, _) => throw new TaskCanceledException("timeout")).Client.IdentifyAsync(Input())).Failure);
        Assert.Equal(IdentifyTechnicalFailure.INVALID_RESPONSE, (await Client((_, _) => Json200("not json")).Client.IdentifyAsync(Input())).Failure);
        Assert.Equal(IdentifyTechnicalFailure.INVALID_RESPONSE, (await Client((_, _) => Json200("[1]")).Client.IdentifyAsync(Input())).Failure);
        Assert.Equal(IdentifyTechnicalFailure.RESPONSE_NOT_AUTHENTIC, (await Client((_, _) => Json200("{}")).Client.IdentifyAsync(Input())).Failure);
    }

    [Fact]
    public async Task Without_a_service_key_or_with_bytes_that_do_not_match_the_hash_nothing_is_sent()
    {
        var calls = 0;
        var (noKey, _) = Client((_, _) => { calls++; return Json200("{}"); }, key: null);
        Assert.Equal(IdentifyTechnicalFailure.NOT_CONFIGURED, (await noKey.IdentifyAsync(Input())).Failure);
        var (client, _) = Client((_, _) => { calls++; return Json200("{}"); });
        var bad = Input() with { EvidenceSha256 = new string('0', 64) };
        Assert.Equal(IdentifyTechnicalFailure.REFUSED, (await client.IdentifyAsync(bad)).Failure);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Additional_page_requests_carry_the_expected_page_taken_from_the_snapshot()
    {
        var (client, handler) = Client((_, _) => Json200(Signed(Answer("PAGE_ROLE_MISMATCH", "AADHAAR", "FRONT"))));
        await client.IdentifyAsync(Input(IdentifyOperation.ADDITIONAL_PAGE, new ExpectedPage("AADHAAR", "BACK")));
        var sent = JsonNode.Parse(handler.SeenBody)!;
        Assert.Equal("ADDITIONAL_PAGE", (string?)sent["operation"]);
        Assert.Equal("BACK", (string?)sent["expectedForAdditionalPage"]!["role"]);
    }
}
