using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Shadow;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Kyc.API.Controllers;

/// <summary>
/// Read-only operator view of the shadow image-quality measurement (Phase 2.6). A mismatch here is a measurement, not a KYC
/// failure. Responses carry structured quality numbers and hashes only. There is deliberately no write endpoint.
/// </summary>
[Route("api/admin/shadow-quality")]
[Authorize(Roles = Roles.AdminOrOperator)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
public sealed class ShadowQualityController(IShadowQualityMonitoring monitoring) : ApiControllerBase
{
    [HttpGet("summary")]
    public async Task<ActionResult<ShadowQualitySummaryDto>> Summary(CancellationToken ct) => Ok(await monitoring.GetSummaryAsync(ct));

    [HttpGet("comparisons")]
    public async Task<ActionResult<PagedResult<ImageQualityComparisonDto>>> List([FromQuery] ComparisonStatus? status, [FromQuery] Guid? sessionId,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) =>
        Ok(await monitoring.ListAsync(status, sessionId, page, pageSize, ct));

    [HttpGet("comparisons/{id:guid}")]
    public async Task<ActionResult<ImageQualityComparisonDto>> Get(Guid id, CancellationToken ct) => Ok(await monitoring.GetAsync(id, ct));
}
