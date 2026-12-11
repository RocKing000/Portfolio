using Kyc.API.Models;
using Kyc.API.Services.Workflow;
using Kyc.API.Validators;

namespace Kyc.Tests.Unit;

public class ConfigurationValidatorTests
{
    private static List<StationSnapshot> With(StationKey key, Func<StationSnapshot, StationSnapshot> change) =>
        DefaultWorkflow.Stations.Select(s => s.Key == key ? change(s) : s).ToList();

    [Fact]
    public void Default_workflow_is_valid() =>
        Assert.Empty(WorkflowConfigurationValidator.ValidateWorkflow(DefaultWorkflow.Stations));

    [Theory]
    [InlineData(StationKey.SESSION_INITIALIZATION)]
    [InlineData(StationKey.VERIFICATION_RESULT)]
    public void Mandatory_stations_cannot_be_disabled(StationKey key)
    {
        var issues = WorkflowConfigurationValidator.ValidateWorkflow(With(key, s => s with { IsEnabled = false }));
        Assert.Contains(issues, i => i.Field == $"{key}.isEnabled");
    }

    [Fact]
    public void Biometrics_require_selfie_capture()
    {
        var issues = WorkflowConfigurationValidator.ValidateWorkflow(With(StationKey.SELFIE_CAPTURE, s => s with { IsEnabled = false }));
        Assert.Contains(issues, i => i.Field == "BIOMETRIC_VERIFICATION.isEnabled");
    }

    [Fact]
    public void Document_verification_requires_document_capture()
    {
        // Face matching is off in the default workflow (Phase 3); the rule still applies to a workflow that turns it on.
        var stations = With(StationKey.DOCUMENT_CAPTURE, s => s with { IsEnabled = false })
            .Select(s => s.Key == StationKey.BIOMETRIC_VERIFICATION ? s with { FaceMatchEnabled = true } : s).ToList();
        var issues = WorkflowConfigurationValidator.ValidateWorkflow(stations);
        Assert.Contains(issues, i => i.Field == "DOCUMENT_VERIFICATION.isEnabled");
        Assert.Contains(issues, i => i.Field == "BIOMETRIC_VERIFICATION.faceMatchEnabled");
    }

    [Fact]
    public void Biometric_station_needs_at_least_one_check()
    {
        var issues = WorkflowConfigurationValidator.ValidateStation(
            DefaultWorkflow.Stations[4] with { FaceMatchEnabled = false, LivenessEnabled = false });
        Assert.Single(issues);
    }

    [Theory]
    [InlineData(-1, 300, 0.8)]
    [InlineData(6, 300, 0.8)]
    [InlineData(1, 10, 0.8)]
    [InlineData(1, 4000, 0.8)]
    [InlineData(1, 300, 0.2)]
    [InlineData(1, 300, 1.0)]
    public void Numeric_ranges_are_enforced(int retries, int timeout, double confidence)
    {
        var issues = WorkflowConfigurationValidator.ValidateStation(DefaultWorkflow.Stations[2] with
        {
            MaxRetries = retries, TimeoutSeconds = timeout, MinConfidence = (decimal)confidence,
        });
        Assert.NotEmpty(issues);
    }

    [Fact]
    public void Capture_type_is_fixed_per_station()
    {
        var issues = WorkflowConfigurationValidator.ValidateStation(DefaultWorkflow.Stations[1] with { CaptureType = CaptureType.SELFIE });
        Assert.Contains(issues, i => i.Field == "DOCUMENT_CAPTURE.captureType");
    }

    [Fact]
    public void Station_order_cannot_change()
    {
        var stations = DefaultWorkflow.Stations.Select(s => s.Key == StationKey.SELFIE_CAPTURE ? s with { Sequence = 2 } : s).ToList();
        Assert.Contains(WorkflowConfigurationValidator.ValidateWorkflow(stations), i => i.Field == "SELFIE_CAPTURE.sequence");
    }

    [Fact]
    public void Missing_station_is_rejected() =>
        Assert.Contains(WorkflowConfigurationValidator.ValidateWorkflow(DefaultWorkflow.Stations.Take(5).ToList()), i => i.Field == "stations");

    [Fact]
    public void File_validator_accepts_jpeg_and_png_only()
    {
        Assert.Equal("image/jpeg", CaptureFileValidator.Validate([0xFF, 0xD8, 0xFF, 0xE0]).ContentType);
        Assert.Equal("image/png", CaptureFileValidator.Validate([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0]).ContentType);
        Assert.Throws<RequestValidationException>(() => CaptureFileValidator.Validate("GIF89a"u8.ToArray()));
        Assert.Throws<RequestValidationException>(() => CaptureFileValidator.Validate("%PDF-1.7"u8.ToArray()));
    }
}
