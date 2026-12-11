using System.Text.Json;
using Kyc.API.Entities;

namespace Kyc.API.Services.Shadow;

/// <summary>
/// Versioned, structured image-quality result used for comparison. It carries exactly what the existing assessment already
/// produces (size, brightness, contrast, acceptability, issue codes) with the same meaning and units, plus provenance.
/// No metric is invented: the current implementation has no blur, glare, orientation or confidence outputs, so none are
/// represented here. No image content, OCR text or identifier can appear in it.
/// </summary>
public sealed record ImageQualityResultV1(
    int SchemaVersion,
    bool DocumentDetected,
    int? Width,
    int? Height,
    double? Brightness,
    double? Contrast,
    bool? IsAcceptable,
    IReadOnlyList<string> Issues,
    string EvidenceSha256,
    string ImplementationVersion,
    string ConfigVersion)
{
    public const int CurrentSchema = 1;
    public const string UnknownVersion = "unknown";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Builds the contract from the existing <see cref="Kyc.API.DTOs.Processing.DocumentDetectionResponse"/>; issues are sorted so order never causes a difference.</summary>
    public static ImageQualityResultV1 From(Kyc.API.DTOs.Processing.DocumentDetectionResponse detection, string evidenceSha256, string implementation, string config)
    {
        var q = detection.Quality;
        return new(CurrentSchema, detection.DocumentDetected, q?.Width, q?.Height, q?.Brightness, q?.Contrast, q?.IsAcceptable,
            q?.Issues?.OrderBy(i => i, StringComparer.Ordinal).ToList() ?? [], evidenceSha256.ToUpperInvariant(), implementation, config);
    }

    [System.Text.Json.Serialization.JsonIgnore] public bool IsComplete => Width is not null && Height is not null && Brightness is not null && Contrast is not null && IsAcceptable is not null;
    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static ImageQualityResultV1? Parse(string? json) => json is null ? null : JsonSerializer.Deserialize<ImageQualityResultV1>(json, Json);
}

public sealed record FieldDifference(string Field, string Baseline, string Shadow);

/// <summary>What the synchronous path observed, captured at the point it ran (before the session is saved).</summary>
public sealed record BaselineQuality(
    Guid SessionId, Guid EvidenceId, string BytesSha256, Kyc.API.DTOs.Processing.DocumentDetectionResponse Detection,
    DateTimeOffset StartedAt, DateTimeOffset CompletedAt, int DurationMs, string CorrelationId);

public enum ShadowOutcomeKind { Result, EvidenceUnavailable, NotComparable }

/// <summary>What the shadow task observed. Exactly one of Result / Code is meaningful, depending on Kind.</summary>
public sealed record ShadowOutcome(
    ShadowOutcomeKind Kind, string? Code, ImageQualityResultV1? Result, string? EvidenceSha256,
    DateTimeOffset StartedAt, DateTimeOffset CompletedAt, int DurationMs, int QueueDelayMs);

/// <summary>Pure comparison of two results. Deterministic and side-effect free so it can be tested exhaustively.</summary>
public static class QualityComparer
{
    public sealed record Verdict(ComparisonStatus Status, string? Code, IReadOnlyList<FieldDifference> Differences);

    public static Verdict Compare(ImageQualityResultV1 baseline, ImageQualityResultV1 shadow, double tolerance)
    {
        // Same bytes and the same implementation/config are preconditions: otherwise a difference is expected, not a defect.
        if (!string.Equals(baseline.EvidenceSha256, shadow.EvidenceSha256, StringComparison.OrdinalIgnoreCase))
            return new(ComparisonStatus.NOT_COMPARABLE, "EVIDENCE_HASH_DIFFERS", []);
        if (baseline.ImplementationVersion == ImageQualityResultV1.UnknownVersion || shadow.ImplementationVersion == ImageQualityResultV1.UnknownVersion ||
            baseline.ConfigVersion == ImageQualityResultV1.UnknownVersion || shadow.ConfigVersion == ImageQualityResultV1.UnknownVersion)
            return new(ComparisonStatus.NOT_COMPARABLE, "VERSION_UNKNOWN", []);
        if (baseline.ImplementationVersion != shadow.ImplementationVersion || baseline.ConfigVersion != shadow.ConfigVersion)
            return new(ComparisonStatus.NOT_COMPARABLE, "VERSION_DIFFERS", []);
        if (baseline.SchemaVersion != shadow.SchemaVersion)
            return new(ComparisonStatus.NOT_COMPARABLE, "SCHEMA_DIFFERS", []);
        // A result missing quality data on one side only cannot be judged field by field.
        if (baseline.IsComplete != shadow.IsComplete) return new(ComparisonStatus.NOT_COMPARABLE, "RESULT_INCOMPLETE", []);

        var diffs = new List<FieldDifference>();
        void Eq<T>(string field, T? a, T? b) where T : struct
        {
            if (!Nullable.Equals(a, b)) diffs.Add(new(field, a?.ToString() ?? "null", b?.ToString() ?? "null"));
        }
        void Near(string field, double? a, double? b)
        {
            if (a is null || b is null) { if (a != b) diffs.Add(new(field, a?.ToString() ?? "null", b?.ToString() ?? "null")); return; }
            if (Math.Abs(a.Value - b.Value) > tolerance + 1e-9) diffs.Add(new(field, a.Value.ToString("R"), b.Value.ToString("R")));
        }

        Eq("documentDetected", (bool?)baseline.DocumentDetected, (bool?)shadow.DocumentDetected);
        Eq("width", baseline.Width, shadow.Width);
        Eq("height", baseline.Height, shadow.Height);
        Near("brightness", baseline.Brightness, shadow.Brightness);
        Near("contrast", baseline.Contrast, shadow.Contrast);
        Eq("isAcceptable", baseline.IsAcceptable, shadow.IsAcceptable);
        var a = string.Join(",", baseline.Issues.OrderBy(i => i, StringComparer.Ordinal));
        var b = string.Join(",", shadow.Issues.OrderBy(i => i, StringComparer.Ordinal));
        if (a != b) diffs.Add(new("issues", a.Length == 0 ? "none" : a, b.Length == 0 ? "none" : b));

        return diffs.Count == 0 ? new(ComparisonStatus.MATCH, null, []) : new(ComparisonStatus.MISMATCH, "FIELDS_DIFFER", diffs);
    }
}
