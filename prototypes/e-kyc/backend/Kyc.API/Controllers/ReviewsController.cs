using Kyc.API.DTOs;
using Kyc.API.Models;
using Kyc.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Kyc.API.Controllers;

/// <summary>Manual review of flagged sessions. Administrators and KYC operators act as reviewers.</summary>
[Route("api/reviews")]
[Authorize(Roles = Roles.AdminOrOperator)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
public sealed class ReviewsController(IReviewService reviews) : ApiControllerBase
{
    /// <summary>Review queue. PENDING (default) is oldest first; other statuses list recent decisions.</summary>
    [HttpGet("queue")]
    public async Task<ActionResult<PagedResult<ReviewQueueItemDto>>> Queue(
        [FromQuery] ReviewStatus status = ReviewStatus.PENDING, [FromQuery] int page = 1, [FromQuery] int pageSize = 20,
        CancellationToken ct = default) =>
        Ok(await reviews.GetQueueAsync(status, page, pageSize, ct));

    /// <summary>How long cases have been waiting, against the configured thresholds (null when the owner has not set them).</summary>
    [HttpGet("ageing")]
    public async Task<ActionResult<ReviewAgeingDto>> Ageing(CancellationToken ct) => Ok(await reviews.GetAgeingAsync(ct));

    /// <summary>Immutable review history of a session.</summary>
    [HttpGet("{sessionId:guid}")]
    public async Task<ActionResult<List<ReviewRecordDto>>> History(Guid sessionId, CancellationToken ct) =>
        Ok(await reviews.GetHistoryAsync(sessionId, ct));

    /// <summary>
    /// Records a reviewer action: COMMENT (any time), or APPROVE / REJECT / REQUEST_INFO while the session is awaiting
    /// review. REQUEST_INFO needs <c>recaptureTarget</c> and <c>applicantMessage</c>; it reopens that capture station.
    /// </summary>
    [HttpPost("{sessionId:guid}/actions")]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ReviewRecordDto>> Act(Guid sessionId, [FromBody] ReviewActionRequest request, CancellationToken ct) =>
        Ok(await reviews.SubmitAsync(sessionId, request, Actor, ct));
}
