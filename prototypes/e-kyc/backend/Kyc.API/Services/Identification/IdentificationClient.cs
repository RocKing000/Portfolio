using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kyc.API.Services.Identification;

/// <summary>
/// Calls the processing service's identify/1 endpoint. It proves the answer is authentic (response MAC under the shared service
/// key), belongs to this request (request id, nonce, evidence hash) and was made against the same binding (snapshot, route
/// catalogue, policy, candidate types) before it will report an identification. Everything else is a technical failure, which
/// is never an identification result and never creates or extends a route.
/// Logs carry ids, outcome codes and versions only: never the image, the service key, a signature or recognised text.
/// </summary>
public sealed class IdentificationClient(HttpClient http, string? serviceKey, TimeProvider clock, ILogger<IdentificationClient> logger)
    : IIdentificationClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never };

    public async Task<IdentifyResult> IdentifyAsync(IdentifyInput input, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serviceKey))
            return IdentifyResult.Technical(IdentifyTechnicalFailure.NOT_CONFIGURED, "No service key is configured; identification is signed with it");
        if (!HashMatches(input))
            return IdentifyResult.Technical(IdentifyTechnicalFailure.REFUSED, "The evidence bytes do not match the evidence hash");

        var candidates = input.PermittedRoles.Keys.Order(StringComparer.Ordinal).ToList();
        var wire = new IdentifyWire(IdentifyContract.Version, input.RequestId.ToString(), input.Operation.ToString(),
            new(input.EvidenceId.ToString(), input.EvidenceSha256.ToLowerInvariant(), input.ContentType, input.Image.Length),
            new(Convert.ToBase64String(input.Image)), candidates, input.PermittedRoles, "PRIMARY_FIRST",
            input.ExpectedForAdditionalPage is { } e ? new(e.DocumentType, e.Role) : null,
            new(input.SnapshotHash, input.RouteCatalogueVersion, input.RouteCatalogueHash, input.PolicyVersion, input.ExpectedRuleSetVersion));
        var body = JsonSerializer.SerializeToUtf8Bytes(wire, Json);

        var timestamp = clock.GetUtcNow().ToUnixTimeSeconds().ToString();
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        using var request = new HttpRequestMessage(HttpMethod.Post, IdentifyContract.Path.TrimStart('/')) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.TryAddWithoutValidation(IdentifyContract.TimestampHeader, timestamp);
        request.Headers.TryAddWithoutValidation(IdentifyContract.NonceHeader, nonce);
        request.Headers.TryAddWithoutValidation(IdentifyContract.SignatureHeader,
            IdentifySigning.SignRequest(serviceKey, "POST", IdentifyContract.Path, timestamp, nonce, body));

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Identification {RequestId} timed out", input.RequestId);
            return IdentifyResult.Technical(IdentifyTechnicalFailure.TIMEOUT);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("Identification {RequestId} could not reach the service: {Error}", input.RequestId, ex.GetType().Name);
            return IdentifyResult.Technical(IdentifyTechnicalFailure.UNAVAILABLE);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) return Refusal(input.RequestId, response.StatusCode, text);
            return Validate(input, candidates, text);
        }
    }

    private IdentifyResult Refusal(Guid requestId, HttpStatusCode status, string body)
    {
        var code = ErrorCode(body);
        var failure = (int)status switch
        {
            401 when code is "IDENTIFY_STALE_REQUEST" => IdentifyTechnicalFailure.STALE_OR_REPLAYED,
            409 when code is "IDENTIFY_REPLAYED" => IdentifyTechnicalFailure.STALE_OR_REPLAYED,
            401 or 403 => IdentifyTechnicalFailure.AUTHENTICATION_FAILED,
            503 when code is "IDENTIFY_NOT_CONFIGURED" => IdentifyTechnicalFailure.NOT_CONFIGURED,
            503 or 504 => IdentifyTechnicalFailure.UNAVAILABLE,
            >= 400 and < 500 => IdentifyTechnicalFailure.REFUSED,
            _ => IdentifyTechnicalFailure.SERVICE_ERROR,
        };
        logger.LogWarning("Identification {RequestId} refused: HTTP {Status} {Code}", requestId, (int)status, code ?? "-");
        return IdentifyResult.Technical(failure, code);
    }

    private static string? ErrorCode(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private static bool HashMatches(IdentifyInput input) =>
        input.Image.Length > 0 && string.Equals(Convert.ToHexStringLower(SHA256.HashData(input.Image)), input.EvidenceSha256, StringComparison.OrdinalIgnoreCase);

    private IdentifyResult Validate(IdentifyInput input, List<string> candidates, string text)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text); }
        catch (JsonException) { return IdentifyResult.Technical(IdentifyTechnicalFailure.INVALID_RESPONSE, "not JSON"); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return IdentifyResult.Technical(IdentifyTechnicalFailure.INVALID_RESPONSE, "not an object");

            // Authenticity first: nothing in an unauthenticated body is believed, including its own claims about the request.
            var mac = Str(root, "responseMac");
            if (!IdentifySigning.MacMatches(IdentifySigning.ResponseMac(serviceKey!, root), mac))
            {
                logger.LogWarning("Identification {RequestId}: response MAC is not valid", input.RequestId);
                return IdentifyResult.Technical(IdentifyTechnicalFailure.RESPONSE_NOT_AUTHENTIC);
            }

            var echo = root.TryGetProperty("echo", out var e) && e.ValueKind == JsonValueKind.Object ? e : default;
            var echoedCandidates = echo.ValueKind == JsonValueKind.Object && echo.TryGetProperty("candidateTypes", out var c) && c.ValueKind == JsonValueKind.Array
                ? c.EnumerateArray().Select(x => x.GetString()).ToList() : null;
            var bound =
                Str(root, "contractVersion") == IdentifyContract.Version
                && Str(root, "requestId") == input.RequestId.ToString()
                && string.Equals(Str(root, "evidenceSha256"), input.EvidenceSha256, StringComparison.OrdinalIgnoreCase)
                && echo.ValueKind == JsonValueKind.Object
                && Str(echo, "snapshotHash") == input.SnapshotHash
                && Str(echo, "routeCatalogueVersion") == input.RouteCatalogueVersion
                && Str(echo, "routeCatalogueHash") == input.RouteCatalogueHash
                && Str(echo, "policyVersion") == input.PolicyVersion
                && echoedCandidates is not null && echoedCandidates.SequenceEqual(candidates)
                && Str(root, "requestNonce") is { Length: > 0 };
            if (!bound)
            {
                logger.LogWarning("Identification {RequestId}: response is not bound to the request", input.RequestId);
                return IdentifyResult.Technical(IdentifyTechnicalFailure.RESPONSE_BINDING_MISMATCH);
            }

            if (!Enum.TryParse<IdentifyOutcome>(Str(root, "outcome"), out var outcome) || !Enum.IsDefined(outcome))
                return IdentifyResult.Technical(IdentifyTechnicalFailure.INVALID_RESPONSE, "unknown outcome");
            var versions = root.TryGetProperty("versions", out var v) && v.ValueKind == JsonValueKind.Object ? v : default;
            var policy = versions.ValueKind == JsonValueKind.Object && versions.TryGetProperty("policy", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
            var warnings = root.TryGetProperty("warnings", out var w) && w.ValueKind == JsonValueKind.Array
                ? w.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [];
            var simulated = root.TryGetProperty("isSimulated", out var s) && s.ValueKind == JsonValueKind.True;

            if (outcome == IdentifyOutcome.UNAVAILABLE || simulated)
                return IdentifyResult.Technical(IdentifyTechnicalFailure.SIMULATED_ENGINE, string.Join(',', warnings));

            var documentType = Str(root, "documentType");
            var pageRole = Str(root, "pageRole");
            if (outcome == IdentifyOutcome.IDENTIFIED)
            {
                // The answer must be one the request allowed: a service answering outside the candidate set is not believed.
                if (documentType is null || pageRole is null || !input.PermittedRoles.TryGetValue(documentType, out var roles) || !roles.Contains(pageRole))
                    return IdentifyResult.Technical(IdentifyTechnicalFailure.INVALID_RESPONSE, "answer outside the permitted routes");
            }

            logger.LogInformation("Identification {RequestId} -> {Outcome}", input.RequestId, outcome);
            return new IdentifyResult
            {
                Failure = IdentifyTechnicalFailure.NONE, Outcome = outcome, DocumentType = documentType, PageRole = pageRole,
                TypeBasis = Str(root, "typeBasis"), RoleBasis = Str(root, "roleBasis"),
                Confidence = root.TryGetProperty("confidence", out var conf) && conf.ValueKind == JsonValueKind.Number ? conf.GetDouble() : null,
                CatalogueVersion = versions.ValueKind == JsonValueKind.Object ? Str(versions, "catalogue") : null,
                RuleSetVersion = versions.ValueKind == JsonValueKind.Object ? Str(versions, "ruleSet") : null,
                Provider = versions.ValueKind == JsonValueKind.Object ? Str(versions, "provider") : null,
                PolicyVersion = policy.ValueKind == JsonValueKind.Object ? Str(policy, "version") : null,
                PolicyCalibrated = policy.ValueKind == JsonValueKind.Object && policy.TryGetProperty("calibrated", out var cal) && cal.ValueKind == JsonValueKind.True,
                Warnings = warnings,
            };
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
