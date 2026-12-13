using Kyc.API.DTOs.Processing;
using Kyc.API.Models;
using Kyc.API.Services.Workflow;

namespace Kyc.Tests.Unit;

/// <summary>A real detector's doubts are recorded as doubts, never as a pass (D8).</summary>
public class Ws2DetectionDoubtTests
{
    [Theory]
    [InlineData("LOW_CONFIDENCE", true, false, CheckStatus.WARNING)]
    [InlineData("FAILED", false, false, CheckStatus.INCONCLUSIVE)]
    [InlineData("SUCCESS", true, false, null)]
    [InlineData("LOW_CONFIDENCE", true, true, null)] // a mock is handled where every mock is: recorded as SIMULATED
    public void Doubt_is_classified(string status, bool detected, bool mock, CheckStatus? expected)
    {
        var response = new DocumentDetectionResponse { Status = status, DocumentDetected = detected, IsMock = mock };
        Assert.Equal(expected, StationExecutionContext.DoubtStatus(response));
    }
}
