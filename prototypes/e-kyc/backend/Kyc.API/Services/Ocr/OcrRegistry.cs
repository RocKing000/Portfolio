using System.Text.Json;

namespace Kyc.API.Services.Ocr;

/// <summary>
/// The canonical OCR field registry (shared/ocr-registry/ocr-field-registry.v1.json), embedded at build time. The processing
/// service reads the same file and the Angular app imports it; document, field and sensitivity definitions live nowhere else.
/// </summary>
public static class OcrRegistry
{
    private const string Resource = "ocr-field-registry.v1.json";

    public sealed record Field(string Name, string Label, string Sensitivity, string CanonicalKey, string? Side,
        bool Required, string Validator, string? RequiredGroup, bool Derived);

    public sealed record Document(string Id, string DisplayName, string PrimaryIdentifier, string UncertaintyPolicy, bool FullText,
        IReadOnlyList<Field> Fields);

    private static readonly (string Version, IReadOnlyDictionary<string, Document> Documents) Loaded = Load();

    public static string Version => Loaded.Version;
    public static IReadOnlyDictionary<string, Document> Documents => Loaded.Documents;

    public static bool IsIdentifier(string sensitivity) => sensitivity is "PRIMARY_IDENTIFIER" or "SECONDARY_IDENTIFIER";

    /// <summary>Mandatory uncertainty in these documents goes to a human reviewer instead of asking for a recapture.</summary>
    public static bool GoesToHumanReview(string? documentType) =>
        documentType is not null && Documents.TryGetValue(documentType, out var d) && d.UncertaintyPolicy == "HUMAN_REVIEW";

    private static (string, IReadOnlyDictionary<string, Document>) Load()
    {
        using var stream = typeof(OcrRegistry).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"Embedded OCR registry '{Resource}' is missing.");
        using var json = JsonDocument.Parse(stream);
        var root = json.RootElement;
        var documents = root.GetProperty("documents").EnumerateObject().ToDictionary(d => d.Name, d =>
        {
            var v = d.Value;
            return new Document(d.Name, v.GetProperty("displayName").GetString()!, v.GetProperty("primaryIdentifier").GetString()!,
                v.TryGetProperty("uncertaintyPolicy", out var p) ? p.GetString()! : "RECAPTURE_THEN_REVIEW",
                v.TryGetProperty("fullText", out var t) && t.GetBoolean(),
                v.GetProperty("fields").EnumerateArray().Select(f => new Field(f.GetProperty("name").GetString()!,
                    f.GetProperty("label").GetString()!, f.GetProperty("sensitivity").GetString()!,
                    f.GetProperty("canonicalKey").GetString()!,
                    f.TryGetProperty("side", out var s) ? s.GetString() : null,
                    f.TryGetProperty("required", out var r) && r.GetBoolean(), f.GetProperty("validator").GetString()!,
                    f.TryGetProperty("requiredGroup", out var g) ? g.GetString() : null,
                    f.TryGetProperty("derived", out var x) && x.GetBoolean())).ToList());
        });
        return (root.GetProperty("registryVersion").GetString()!, documents);
    }
}
