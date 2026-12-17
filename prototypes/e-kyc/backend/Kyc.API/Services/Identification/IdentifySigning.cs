using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kyc.API.Services.Identification;

/// <summary>
/// Request signing and response authentication for identify/1. Must stay byte-compatible with
/// ai-engine/modules/identification/security.py:
/// <code>
/// signing string = "identify/1\nMETHOD\npath\ntimestamp\nnonce\nsha256(body) lowercase hex"
/// request key    = HMAC-SHA256(serviceKey, "ekyc-identify/1|request")
/// response key   = HMAC-SHA256(serviceKey, "ekyc-identify/1|response")
/// response MAC   = HMAC-SHA256(response key, canonical JSON of the response without "responseMac")
/// </code>
/// Canonical JSON: keys sorted by ordinal comparison, no whitespace, numbers exactly as received, strings escaped like Python's
/// json.dumps(ensure_ascii=False).
/// </summary>
public static class IdentifySigning
{
    private static byte[] Derive(string serviceKey, string purpose) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(serviceKey), Encoding.UTF8.GetBytes($"ekyc-identify/1|{purpose}"));

    public static string SigningString(string method, string path, string timestamp, string nonce, ReadOnlySpan<byte> body) =>
        string.Join('\n', "identify/1", method.ToUpperInvariant(), path, timestamp, nonce,
            Convert.ToHexStringLower(SHA256.HashData(body)));

    public static string SignRequest(string serviceKey, string method, string path, string timestamp, string nonce, ReadOnlySpan<byte> body) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Derive(serviceKey, "request"),
            Encoding.UTF8.GetBytes(SigningString(method, path, timestamp, nonce, body))));

    public static string ResponseMac(string serviceKey, JsonElement response)
    {
        var canonical = Canonical(response, skipTopLevel: "responseMac");
        return Convert.ToHexStringLower(HMACSHA256.HashData(Derive(serviceKey, "response"), Encoding.UTF8.GetBytes(canonical)));
    }

    public static bool MacMatches(string expected, string? received) =>
        received is { Length: 64 } && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(received.ToLowerInvariant()));

    public static string Canonical(JsonElement element, string? skipTopLevel = null)
    {
        var sb = new StringBuilder();
        Write(sb, element, skipTopLevel);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, JsonElement e, string? skip)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                sb.Append('{');
                var first = true;
                foreach (var p in e.EnumerateObject().Where(p => p.Name != skip).OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteString(sb, p.Name);
                    sb.Append(':');
                    Write(sb, p.Value, null);
                }
                sb.Append('}');
                break;
            case JsonValueKind.Array:
                sb.Append('[');
                var i = 0;
                foreach (var item in e.EnumerateArray())
                {
                    if (i++ > 0) sb.Append(',');
                    Write(sb, item, null);
                }
                sb.Append(']');
                break;
            case JsonValueKind.String: WriteString(sb, e.GetString()!); break;
            case JsonValueKind.Number: sb.Append(e.GetRawText()); break;
            case JsonValueKind.True: sb.Append("true"); break;
            case JsonValueKind.False: sb.Append("false"); break;
            default: sb.Append("null"); break;
        }
    }

    private static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case < ' ': sb.Append("\\u").Append(((int)c).ToString("x4")); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
    }
}
