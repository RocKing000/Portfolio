using System.ComponentModel.DataAnnotations;
using Kyc.API.DTOs;
using Kyc.API.Middleware;
using Kyc.API.Models;
using Kyc.API.Services;
using Kyc.API.Services.Liveness;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Kyc.API.Controllers;

public sealed class CaptureCheckForm
{
    /// <summary>One camera frame (JPEG or PNG). It is checked and discarded.</summary>
    [Required] public IFormFile? File { get; set; }
    /// <summary>A selfie frame rather than a document page.</summary>
    public bool Selfie { get; set; }
    public string? RequirementKey { get; set; }
    public string? SideKey { get; set; }
}

public sealed class RequirementCaptureForm
{
    /// <summary>JPEG or PNG camera frame.</summary>
    [Required] public IFormFile? File { get; set; }
    /// <summary>The attempt count the client last saw for this side (from the requirements overview). A stale value is rejected, which stops replays, double submits and two-tab overwrites.</summary>
    [Required] public int? ExpectedAttempt { get; set; }
    /// <summary>MANUAL_FALLBACK when the applicant pressed the manual shutter; omitted for automatic capture.</summary>
    public string? CaptureMethod { get; set; }
}

public sealed class CaptureForm
{
    /// <summary>DOCUMENT_FRONT, DOCUMENT_BACK or SELFIE.</summary>
    [Required] public EvidenceType? CaptureType { get; set; }
    /// <summary>JPEG or PNG camera frame (max 5 MB).</summary>
    [Required] public IFormFile? File { get; set; }
    /// <summary>MANUAL_FALLBACK when the applicant pressed the manual shutter; omitted for automatic capture.</summary>
    public string? CaptureMethod { get; set; }
}

/// <summary>
/// Applicant KYC session API. The backend is authoritative for workflow progression: every call
/// returns the full session state, which the client renders. Session endpoints require the
/// <c>X-KYC-Session-Token</c> header returned when the session is created.
/// </summary>
[Route("api/kyc/sessions")]
[AllowAnonymous]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
public sealed class KycSessionsController(IKycSessionService sessions) : ApiControllerBase
{
    /// <summary>Create a session; the active published workflow configuration is snapshotted onto it.</summary>
    [HttpPost]
    [EnableRateLimiting("session-create")]
    [ProducesResponseType(typeof(CreateSessionResponse), StatusCodes.Status201Created)]
    public async Task<ActionResult<CreateSessionResponse>> Create(CancellationToken ct)
    {
        var created = await sessions.CreateAsync(ClientIp, ct);
        return CreatedAtAction(nameof(Get), new { id = created.Session.Id }, created);
    }

    /// <summary>Current session state (also applies station timeouts).</summary>
    [HttpGet("{id:guid}")]
    [SessionAccess]
    public async Task<ActionResult<SessionStateDto>> Get(Guid id, CancellationToken ct) => Ok(await sessions.GetStateAsync(id, ct));

    /// <summary>Alias of GET /{id} for polling clients.</summary>
    [HttpGet("{id:guid}/status")]
    [SessionAccess]
    public async Task<ActionResult<SessionStateDto>> Status(Guid id, CancellationToken ct) => Ok(await sessions.GetStateAsync(id, ct));

    /// <summary>Report that the camera is ready and begin the journey.</summary>
    [HttpPost("{id:guid}/start")]
    [SessionAccess]
    public async Task<ActionResult<SessionStateDto>> Start(Guid id, [FromBody] StartSessionRequest? request, CancellationToken ct) =>
        Ok(await sessions.StartAsync(id, request ?? new StartSessionRequest(null, null, null, null, null), ct));

    /// <summary>Upload a confirmed camera capture. Verification stations run automatically afterwards.</summary>
    [HttpPost("{id:guid}/capture")]
    [SessionAccess]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(6 * 1024 * 1024)]
    [ProducesResponseType(typeof(SessionStateDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<SessionStateDto>> Capture(Guid id, [FromForm] CaptureForm form, CancellationToken ct) =>
        Ok(await sessions.CaptureAsync(id, form.CaptureType!.Value, form.File, ct, form.CaptureMethod));

    /// <summary>Automatic capture: is this frame good enough to upload? Nothing is stored, recorded or verified.</summary>
    [HttpPost("{id:guid}/capture-check")]
    [SessionAccess]
    [EnableRateLimiting("capture-check")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(6 * 1024 * 1024)]
    public async Task<ActionResult<CaptureCheckDto>> CaptureCheck(Guid id, [FromForm] CaptureCheckForm form, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store, private";
        return Ok(await sessions.CheckCaptureAsync(id, form.Selfie, form.RequirementKey, form.SideKey, form.File, ct));
    }

    /// <summary>Requirements overview for the session (from its snapshot; usesRequirements=false for legacy sessions).</summary>
    [HttpGet("{id:guid}/requirements")]
    [SessionAccess]
    [ProducesResponseType(typeof(RequirementsOverviewDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<RequirementsOverviewDto>> Requirements(Guid id, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store, private";
        return Ok(await sessions.GetRequirementsAsync(id, ct));
    }

    /// <summary>Capture one side of one requirement. The server validates requirement, side, order, alternatives, recapture and attempt limits against the session snapshot.</summary>
    [HttpPost("{id:guid}/requirements/{requirementKey}/sides/{sideKey}/capture")]
    [SessionAccess]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(6 * 1024 * 1024)]
    [ProducesResponseType(typeof(RequirementCaptureResultDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<RequirementCaptureResultDto>> CaptureRequirement(
        Guid id, string requirementKey, string sideKey, [FromForm] RequirementCaptureForm form, CancellationToken ct) =>
        Ok(await sessions.CaptureRequirementAsync(id, requirementKey, sideKey, form.ExpectedAttempt, form.File, ct, form.CaptureMethod));

    /// <summary>Skip an optional requirement (or optional alternative group). Mandatory requirements, completed and not-needed ones are refused with 409.</summary>
    [HttpPost("{id:guid}/requirements/{requirementKey}/skip")]
    [SessionAccess]
    [ProducesResponseType(typeof(RequirementCaptureResultDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<RequirementCaptureResultDto>> SkipRequirement(Guid id, string requirementKey, CancellationToken ct) =>
        Ok(await sessions.SkipRequirementAsync(id, requirementKey, ct));

    /// <summary>Issue a server-generated liveness challenge (randomised head-position steps). Only when Liveness:Enabled.</summary>
    [HttpPost("{id:guid}/liveness/challenge")]
    [SessionAccess]
    [ProducesResponseType(typeof(LivenessChallengeDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<LivenessChallengeDto>> LivenessChallenge(Guid id, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store, private";
        return Ok(await sessions.IssueLivenessChallengeAsync(id, ct));
    }

    /// <summary>Submit the sampled frames (3-8, unmirrored JPEG/PNG, in capture order) for one challenge. The server decides; the response is the applicant-safe status.</summary>
    [HttpPost("{id:guid}/liveness/challenge/{challengeId:guid}/frames")]
    [SessionAccess]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    [ProducesResponseType(typeof(LivenessSubmissionResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<LivenessSubmissionResult>> LivenessFrames(Guid id, Guid challengeId, [FromForm] List<IFormFile> frames, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store, private";
        return Ok(await sessions.SubmitLivenessAsync(id, challengeId, frames, ct));
    }

    /// <summary>Lets the server measure the document portraits while the selfie step is under way. Returns nothing about them.</summary>
    [HttpPost("{id:guid}/face-match/prepare")]
    [SessionAccess]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> PrepareFaceMatch(Guid id, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store, private";
        await sessions.PrepareFaceMatchAsync(id, ct);
        return NoContent();
    }

    /// <summary>Start (or resume) the automated challenge. The response carries only the current instruction.</summary>
    [HttpPost("{id:guid}/liveness/stream")]
    [SessionAccess]
    [ProducesResponseType(typeof(LivenessStreamResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<LivenessStreamResult>> LivenessStreamStart(Guid id, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store, private";
        return Ok(await sessions.StartLivenessStreamAsync(id, ct));
    }

    /// <summary>One unmirrored camera frame with a strictly increasing sequence number. The server captures the selfie itself.</summary>
    [HttpPost("{id:guid}/liveness/stream/{challengeId:guid}/frames")]
    [SessionAccess]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(5 * 1024 * 1024)]
    [ProducesResponseType(typeof(LivenessStreamResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<LivenessStreamResult>> LivenessStreamFrame(Guid id, Guid challengeId, [FromForm] int sequence, [FromForm] IFormFile? frame, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store, private";
        return Ok(await sessions.SubmitLivenessFrameAsync(id, challengeId, sequence, frame, ct));
    }

    /// <summary>For an applicant who cannot do the actions: one photograph, sent to manual review. It never passes automatically.</summary>
    [HttpPost("{id:guid}/liveness/assist")]
    [SessionAccess]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(5 * 1024 * 1024)]
    [ProducesResponseType(typeof(LivenessStreamResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<LivenessStreamResult>> LivenessAssist(Guid id, [FromForm] IFormFile? frame, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store, private";
        return Ok(await sessions.RequestAssistedReviewAsync(id, frame, ct));
    }

    /// <summary>Applicant-safe liveness status (outcome code, reason codes, fixed message). Never contains scores or frames.</summary>
    [HttpGet("{id:guid}/liveness/status")]
    [SessionAccess]
    [ProducesResponseType(typeof(LivenessStatusDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<LivenessStatusDto>> LivenessStatus(Guid id, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store, private";
        return Ok(await sessions.GetLivenessStatusAsync(id, ct));
    }

    /// <summary>Retry pending server-side processing (e.g. after the processing service was unavailable).</summary>
    [HttpPost("{id:guid}/process")]
    [SessionAccess]
    public async Task<ActionResult<SessionStateDto>> Process(Guid id, CancellationToken ct) => Ok(await sessions.ProcessAsync(id, ct));

    /// <summary>Cancel the session.</summary>
    [HttpPost("{id:guid}/cancel")]
    [SessionAccess]
    public async Task<ActionResult<SessionStateDto>> Cancel(Guid id, [FromBody] CancelSessionRequest? request, CancellationToken ct) =>
        Ok(await sessions.CancelAsync(id, request?.Reason, ct));

    /// <summary>Chronological workflow events (metadata only).</summary>
    [HttpGet("{id:guid}/events")]
    [SessionAccess]
    public async Task<ActionResult<List<SessionEventDto>>> Events(Guid id, CancellationToken ct) => Ok(await sessions.GetEventsAsync(id, ct));

    /// <summary>Text read from the document by OCR (not verified with the issuer); the identification number is masked.</summary>
    [HttpGet("{id:guid}/ocr")]
    [SessionAccess]
    [ProducesResponseType(typeof(OcrResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<ActionResult<OcrResultDto>> Ocr(Guid id, CancellationToken ct)
    {
        var result = await sessions.GetOcrAsync(id, ct);
        Response.Headers.CacheControl = "no-store, private";
        return result is null ? NoContent() : Ok(result);
    }

    /// <summary>Demo verification result. Biometric and fraud checks are simulated; OCR text is not verified.</summary>
    [HttpGet("{id:guid}/result")]
    [SessionAccess]
    public async Task<ActionResult<KycResultDto>> Result(Guid id, CancellationToken ct) => Ok(await sessions.GetResultAsync(id, ct));
}
