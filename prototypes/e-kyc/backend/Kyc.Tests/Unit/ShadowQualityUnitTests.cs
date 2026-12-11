using Kyc.API.Configuration;
using Kyc.API.DTOs.Processing;
using Kyc.API.Entities;
using Kyc.API.Services.Shadow;
using Kyc.API.Services.Tasks;
using Microsoft.Extensions.Options;

namespace Kyc.Tests.Unit;

/// <summary>Phase 2.6: the pure parts of shadow image-quality measurement (contract, comparison rules, keys, options, statistics).</summary>
public class ShadowQualityUnitTests
{
    private const string Hash = "AAAA1111BBBB2222CCCC3333DDDD4444AAAA1111BBBB2222CCCC3333DDDD4444";

    private static ImageQualityResultV1 Result(double brightness = 120.5, double contrast = 40.25, string[]? issues = null, string hash = Hash,
        string impl = "quality-v1", string cfg = "b35-245-c10-r320x240", int w = 640, int h = 400, bool? acceptable = true, bool detected = true) =>
        new(ImageQualityResultV1.CurrentSchema, detected, w, h, brightness, contrast, acceptable, issues ?? [], hash, impl, cfg);

    [Fact]
    public void Identical_results_match_with_no_differences()
    {
        var v = QualityComparer.Compare(Result(), Result(), 0);
        Assert.Equal(ComparisonStatus.MATCH, v.Status);
        Assert.Empty(v.Differences);
    }

    [Fact]
    public void Different_values_mismatch_and_every_field_difference_is_recorded()
    {
        var v = QualityComparer.Compare(Result(), Result(brightness: 100, contrast: 12, issues: ["LOW_CONTRAST"], acceptable: false, w: 320), 0);
        Assert.Equal(ComparisonStatus.MISMATCH, v.Status);
        Assert.Equal(["width", "brightness", "contrast", "isAcceptable", "issues"], v.Differences.Select(d => d.Field).ToArray());
        Assert.Equal("none", v.Differences.Single(d => d.Field == "issues").Baseline);
        Assert.Equal("LOW_CONTRAST", v.Differences.Single(d => d.Field == "issues").Shadow);
    }

    [Fact]
    public void Tolerance_applies_only_to_the_numeric_measurements()
    {
        Assert.Equal(ComparisonStatus.MATCH, QualityComparer.Compare(Result(), Result(brightness: 120.9), 0.5).Status);
        Assert.Equal(ComparisonStatus.MISMATCH, QualityComparer.Compare(Result(), Result(brightness: 121.5), 0.5).Status);
        // tolerance never excuses a discrete field
        Assert.Equal(ComparisonStatus.MISMATCH, QualityComparer.Compare(Result(), Result(w: 641), 5).Status);
        Assert.Equal(ComparisonStatus.MISMATCH, QualityComparer.Compare(Result(), Result(acceptable: false), 5).Status);
    }

    [Fact]
    public void Issue_order_does_not_cause_a_difference()
    {
        Assert.Equal(ComparisonStatus.MATCH, QualityComparer.Compare(Result(issues: ["TOO_DARK", "LOW_CONTRAST"]), Result(issues: ["LOW_CONTRAST", "TOO_DARK"]), 0).Status);
    }

    [Theory]
    [InlineData("hash", "EVIDENCE_HASH_DIFFERS")]
    [InlineData("impl", "VERSION_DIFFERS")]
    [InlineData("cfg", "VERSION_DIFFERS")]
    [InlineData("unknown", "VERSION_UNKNOWN")]
    public void Different_evidence_or_versions_are_not_comparable_never_a_mismatch(string what, string code)
    {
        var shadow = what switch
        {
            "hash" => Result(hash: "FFFF" + Hash[4..]),
            "impl" => Result(impl: "quality-v2"),
            "cfg" => Result(cfg: "other"),
            _ => Result(impl: ImageQualityResultV1.UnknownVersion, cfg: ImageQualityResultV1.UnknownVersion),
        };
        var v = QualityComparer.Compare(Result(), shadow, 0);
        Assert.Equal(ComparisonStatus.NOT_COMPARABLE, v.Status);
        Assert.Equal(code, v.Code);
    }

    [Fact]
    public void Unknown_versions_on_both_sides_are_still_not_comparable()
    {
        var unknown = Result(impl: ImageQualityResultV1.UnknownVersion, cfg: ImageQualityResultV1.UnknownVersion);
        Assert.Equal("VERSION_UNKNOWN", QualityComparer.Compare(unknown, unknown, 0).Code);
    }

    [Fact]
    public void A_missing_quality_block_on_one_side_only_is_not_comparable()
    {
        var incomplete = Result() with { Width = null, Height = null, Brightness = null, Contrast = null, IsAcceptable = null };
        Assert.Equal("RESULT_INCOMPLETE", QualityComparer.Compare(Result(), incomplete, 0).Code);
        // both sides missing the same data is a legitimate match (for example no document detected)
        Assert.Equal(ComparisonStatus.MATCH, QualityComparer.Compare(incomplete, incomplete, 0).Status);
    }

    [Fact]
    public void Hash_comparison_ignores_case()
    {
        Assert.Equal(ComparisonStatus.MATCH, QualityComparer.Compare(Result(), Result(hash: Hash.ToLowerInvariant()), 0).Status);
    }

    [Fact]
    public void Contract_is_built_from_the_existing_detection_output_with_sorted_issues_and_no_extra_data()
    {
        var detection = new DocumentDetectionResponse
        {
            Status = "LOW_CONFIDENCE", IsMock = true, DocumentDetected = true,
            Quality = new ImageQuality(300, 200, 30.5, 8.25, false, ["TOO_DARK", "LOW_CONTRAST", "LOW_RESOLUTION"]),
        };
        var r = ImageQualityResultV1.From(detection, Hash.ToLowerInvariant(), "quality-v1", "cfg");
        Assert.Equal(1, r.SchemaVersion);
        Assert.Equal(["LOW_CONTRAST", "LOW_RESOLUTION", "TOO_DARK"], r.Issues);
        Assert.Equal(Hash, r.EvidenceSha256);
        Assert.Equal((300, 200, 30.5, 8.25, false), (r.Width!.Value, r.Height!.Value, r.Brightness!.Value, r.Contrast!.Value, r.IsAcceptable!.Value));
        var json = r.ToJson();
        Assert.Equal(json, ImageQualityResultV1.Parse(json)!.ToJson()); // lossless round trip
        // only quality numbers, issue codes, hash and versions: nothing that could carry OCR text or an identifier
        Assert.DoesNotContain("name", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("corners", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Detection_without_quality_yields_an_incomplete_contract_not_invented_values()
    {
        var r = ImageQualityResultV1.From(new DocumentDetectionResponse { Status = "FAILED", IsMock = true, DocumentDetected = false }, Hash, "v", "c");
        Assert.False(r.IsComplete);
        Assert.Null(r.Brightness);
        Assert.Empty(r.Issues);
    }

    [Fact]
    public void Idempotency_key_is_stable_bounded_and_depends_on_evidence_and_versions()
    {
        var id = Guid.NewGuid();
        var k = ShadowQualitySubmitter.KeyFor(id, "quality-v1", "cfg-a");
        Assert.Equal(k, ShadowQualitySubmitter.KeyFor(id, "quality-v1", "cfg-a"));
        Assert.NotEqual(k, ShadowQualitySubmitter.KeyFor(id, "quality-v2", "cfg-a"));
        Assert.NotEqual(k, ShadowQualitySubmitter.KeyFor(id, "quality-v1", "cfg-b"));
        Assert.NotEqual(k, ShadowQualitySubmitter.KeyFor(Guid.NewGuid(), "quality-v1", "cfg-a"));
        Assert.True(k.Length <= 128);
        Assert.Matches(@"^shadowq:[0-9a-f]{32}:[0-9a-f]{16}$", k);
    }

    [Fact]
    public void Task_payload_reference_is_an_opaque_valid_reference()
    {
        Assert.True(TaskReference.IsValid($"shadowq:{Guid.NewGuid()}"));
    }

    [Fact]
    public void Options_are_conservative_by_default_and_validated()
    {
        var d = new ShadowImageQualityOptions();
        Assert.False(d.Enabled);
        Assert.Equal((1, 3, 30, 1), (d.MaxConcurrentTasks, d.MaxAttempts, d.TaskTimeoutSeconds, d.SubmissionRateLimit));
        var v = new ShadowImageQualityOptionsValidator();
        Assert.True(v.Validate(null, d).Succeeded);
        Assert.False(v.Validate(null, new() { MaxConcurrentTasks = 0 }).Succeeded);
        Assert.False(v.Validate(null, new() { MaxConcurrentTasks = 5 }).Succeeded); // never more than a few: it must not compete with OCR
        Assert.False(v.Validate(null, new() { MaxQueuedTasks = 0 }).Succeeded);
        Assert.False(v.Validate(null, new() { NumericTolerance = -1 }).Succeeded);
        Assert.False(v.Validate(null, new() { SubmissionRateLimit = 0 }).Succeeded);
    }

    [Fact]
    public void Capture_records_nothing_while_disabled_and_something_when_enabled()
    {
        var baseline = new BaselineQuality(Guid.NewGuid(), Guid.NewGuid(), Hash, new DocumentDetectionResponse { Status = "SUCCESS", IsMock = true, DocumentDetected = true },
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 5, "KYC-1");
        var off = new ShadowQualityCapture(Options.Create(new ShadowImageQualityOptions { Enabled = false }));
        off.Record(baseline);
        Assert.Empty(off.Drain());
        var on = new ShadowQualityCapture(Options.Create(new ShadowImageQualityOptions { Enabled = true }));
        on.Record(baseline);
        Assert.Single(on.Drain());
        Assert.Empty(on.Drain()); // drained once only
    }

    [Fact]
    public void Duration_statistics_use_nearest_rank_percentiles()
    {
        var s = ShadowQualityMonitoring.Stats(Enumerable.Range(1, 100).Select(i => (double)i).ToList());
        Assert.Equal((100, 50.5, 50d, 95d, 99d, 100d), (s.Samples, s.AverageMs!.Value, s.P50Ms!.Value, s.P95Ms!.Value, s.P99Ms!.Value, s.MaxMs!.Value));
        Assert.Equal(0, ShadowQualityMonitoring.Stats([]).Samples);
        Assert.Null(ShadowQualityMonitoring.Stats([]).AverageMs);
    }
}
