using Kyc.API.DTOs;
using Kyc.API.Middleware;
using Kyc.API.Models;
using Kyc.API.Services;
using Kyc.API.Services.Ocr;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Kyc.API.Controllers;

/// <summary>Monitoring and audit endpoints for administrators and KYC operators.</summary>
[Route("api/admin")]
[Authorize(Roles = Roles.AnyStaff)]
[ApproverScoped]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
public sealed class AdminController(IAdminService admin, IDocumentOcrService ocr, ExpiredEvidenceService expiredEvidence,
    PendingOriginalsService pendingOriginals) : ApiControllerBase
{
    /// <summary>Pending cases still holding original images, with their deletion date and an approaching-expiry flag.</summary>
    [HttpGet("retention/pending-originals")]
    public async Task<ActionResult<PendingOriginalsListDto>> PendingOriginals([FromQuery] bool approachingOnly, CancellationToken ct) =>
        Ok(await pendingOriginals.ListAsync(approachingOnly, ct));

    /// <summary>Extends the retention of a pending case's originals. Administrator only, justification required, audited.</summary>
    [HttpPost("sessions/{id:guid}/originals-extension")]
    [Authorize(Roles = Roles.Administrator)]
    public async Task<ActionResult<PendingOriginalsDto>> ExtendOriginals(Guid id, [FromBody] ExtendOriginalsRequest request, CancellationToken ct) =>
        Ok(await pendingOriginals.ExtendAsync(id, request.Justification, request.Days, Actor, ct));

    /// <summary>Expired sessions whose image deletion did not complete.</summary>
    [HttpGet("retention/exceptions")]
    [Authorize(Roles = Roles.Administrator)]
    public async Task<ActionResult<IReadOnlyList<RetentionExceptionDto>>> RetentionExceptions(CancellationToken ct) =>
        Ok(await expiredEvidence.ExceptionsAsync(ct));

    /// <summary>Suspends deletion of an expired session's images. Administrator only, reason required, audited.</summary>
    [HttpPost("sessions/{id:guid}/retention-hold")]
    [Authorize(Roles = Roles.Administrator)]
    public async Task<ActionResult<ExpiredPurgeDto>> PlaceHold(Guid id, [FromBody] RetentionHoldRequest request, CancellationToken ct) =>
        Ok(await expiredEvidence.PlaceHoldAsync(id, request.Reason, Actor, ct));

    [HttpDelete("sessions/{id:guid}/retention-hold")]
    [Authorize(Roles = Roles.Administrator)]
    public async Task<ActionResult<ExpiredPurgeDto>> LiftHold(Guid id, CancellationToken ct) =>
        Ok(await expiredEvidence.LiftHoldAsync(id, Actor, ct));

    [HttpGet("dashboard")]
    public async Task<ActionResult<DashboardDto>> Dashboard(CancellationToken ct) => Ok(await admin.GetDashboardAsync(ct));

    [HttpGet("sessions")]
    public async Task<ActionResult<PagedResult<AdminSessionSummaryDto>>> Sessions(
        [FromQuery] SessionStatus? status, [FromQuery] string? search, [FromQuery] int page = 1, [FromQuery] int pageSize = 20,
        CancellationToken ct = default) =>
        Ok(await admin.GetSessionsAsync(status, search, page, pageSize, ct));

    [HttpGet("sessions/{id:guid}")]
    [ApproverAccess]
    public async Task<ActionResult<AdminSessionDetailDto>> Session(Guid id, CancellationToken ct) =>
        Ok(await admin.GetSessionAsync(id, User.IsInRole(Roles.Administrator), ct));

    /// <summary>All OCR results of a session (every attempt), primary identifiers masked.</summary>
    [HttpGet("sessions/{id:guid}/ocr")]
    [ApproverAccess]
    public async Task<ActionResult<List<OcrResultDto>>> Ocr(Guid id, CancellationToken ct)
    {
        _ = await admin.GetSessionAsync(id, false, ct); // 404 for unknown sessions
        return Ok(await ocr.GetAllAsync(id, User.IsInRole(Roles.Administrator), ct));
    }

    /// <summary>
    /// Reveals the full primary identifier of one OCR result (PAN, passport, driving licence, voter ID - never Aadhaar).
    /// Administrator only, reason required (10-256 characters), every call - allowed or denied - is audited. The value
    /// is returned once with Cache-Control: no-store and is never written to logs or the audit trail.
    /// </summary>
    [HttpPost("sessions/{id:guid}/ocr/{resultId:guid}/unmask")]
    [EnableRateLimiting("unmask")]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status410Gone)]
    public async Task<ActionResult<UnmaskIdentifierResponse>> Unmask(Guid id, Guid resultId, [FromBody] UnmaskIdentifierRequest request,
        CancellationToken ct)
    {
        var result = await ocr.UnmaskAsync(id, resultId, request, Actor, User.IsInRole(Roles.Administrator), ct);
        Response.Headers.CacheControl = "no-store, private";
        Response.Headers.Pragma = "no-cache";
        return Ok(result);
    }

    /// <summary>Recognised text of one analysis with identification numbers masked. Audited; never cached.</summary>
    [HttpGet("sessions/{id:guid}/ocr/{resultId:guid}/text")]
    [ApproverAccess]
    public async Task<ActionResult<OcrTextDto>> Text(Guid id, Guid resultId, CancellationToken ct)
    {
        var text = await ocr.GetTextAsync(id, resultId, Actor, ct);
        Response.Headers.CacheControl = "no-store, private";
        return Ok(text);
    }

    /// <summary>
    /// Unmasked recognised text, available only while the case is pending. Administrator only, reason required, audited.
    /// A full Aadhaar number is never part of it.
    /// </summary>
    [HttpPost("sessions/{id:guid}/ocr/{resultId:guid}/text/unmask")]
    [EnableRateLimiting("unmask")]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status410Gone)]
    public async Task<ActionResult<OcrTextDto>> UnmaskText(Guid id, Guid resultId, [FromBody] UnmaskTextRequest request, CancellationToken ct)
    {
        var text = await ocr.UnmaskTextAsync(id, resultId, request.Reason, Actor, User.IsInRole(Roles.Administrator), ct);
        Response.Headers.CacheControl = "no-store, private";
        Response.Headers.Pragma = "no-cache";
        return Ok(text);
    }

    /// <summary>Supported document types, their fields and masking formats (read-only; the catalogue is versioned code).</summary>
    [HttpGet("document-types")]
    public async Task<ActionResult<DocumentTypesDto>> DocumentTypes(CancellationToken ct) => Ok(await ocr.GetDocumentTypesAsync(ct));

    /// <summary>Active OCR engine, catalogue and masking policy versions (read-only).</summary>
    [HttpGet("ocr-configuration")]
    public async Task<ActionResult<OcrConfigurationDto>> OcrConfiguration(CancellationToken ct) => Ok(await ocr.GetConfigurationAsync(ct));

    /// <summary>
    /// Returns a captured image, decrypted on the fly after an integrity check. Storage paths are never exposed;
    /// every access (and every refused access) is audited. Deleted images return 410.
    /// </summary>
    [HttpGet("sessions/{id:guid}/evidence/{evidenceId:guid}")]
    [ApproverAccess]
    [Produces("image/jpeg", "image/png")]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status410Gone)]
    public async Task<IActionResult> Evidence(Guid id, Guid evidenceId, CancellationToken ct)
    {
        var (content, contentType) = await admin.OpenEvidenceAsync(id, evidenceId, Actor, ct);
        Response.Headers.CacheControl = "no-store, private";
        Response.Headers.Pragma = "no-cache";
        Response.Headers.ContentDisposition = "inline";
        return File(content, contentType);
    }

    /// <summary>
    /// Controlled deletion of a session's images (all, or one with <c>evidenceId</c>). Administrator only; a reason is
    /// required; refused while the session is in progress or awaiting review. Metadata is kept and each deletion is audited.
    /// </summary>
    [HttpPost("sessions/{id:guid}/evidence/deletions")]
    [Authorize(Roles = Roles.Administrator)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<DeleteEvidenceResponse>> DeleteEvidence(Guid id, [FromBody] DeleteEvidenceRequest request, CancellationToken ct) =>
        Ok(await admin.DeleteEvidenceAsync(id, request, Actor, ct));

    [HttpGet("audit-logs")]
    [Authorize(Roles = Roles.Administrator)]
    public async Task<ActionResult<PagedResult<AuditLogDto>>> AuditLogs(
        [FromQuery] string? entityType, [FromQuery] int page = 1, [FromQuery] int pageSize = 50, CancellationToken ct = default) =>
        Ok(await admin.GetAuditLogsAsync(entityType, page, pageSize, ct));
}
