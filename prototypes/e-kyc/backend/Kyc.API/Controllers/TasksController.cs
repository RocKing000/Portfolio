using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services;
using Kyc.API.Services.Tasks;
using Kyc.API.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Controllers;

/// <summary>
/// Operational view of background tasks plus the one proof-of-concept task. Read endpoints are open to administrators and
/// operators; submitting and cancelling are administrator-only and audited. Responses carry no images, OCR text or identifiers.
/// </summary>
[Route("api/admin/tasks")]
[Authorize(Roles = Roles.AdminOrOperator)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
public sealed class TasksController(ITaskMonitoringService monitoring, ITaskStore store, IAuditService audit, KycDbContext db) : ApiControllerBase
{
    [HttpGet("summary")]
    public async Task<ActionResult<TaskSummaryDto>> Summary(CancellationToken ct) => Ok(await monitoring.GetSummaryAsync(ct));

    [HttpGet]
    public async Task<ActionResult<PagedResult<TaskDto>>> List([FromQuery] WorkTaskStatus? status, [FromQuery] string? type, [FromQuery] Guid? sessionId,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) =>
        Ok(await monitoring.ListAsync(status, type, sessionId, page, pageSize, ct));

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<TaskDto>> Get(Guid id, CancellationToken ct) => Ok(await monitoring.GetAsync(id, ct));

    [HttpGet("{id:guid}/attempts")]
    public async Task<ActionResult<IReadOnlyList<TaskAttemptDto>>> Attempts(Guid id, CancellationToken ct) => Ok(await monitoring.GetAttemptsAsync(id, ct));

    [HttpGet("{id:guid}/events")]
    public async Task<ActionResult<IReadOnlyList<TaskEventDto>>> Events(Guid id, CancellationToken ct) => Ok(await monitoring.GetEventsAsync(id, ct));

    [HttpGet("session/{sessionId:guid}")]
    public async Task<ActionResult<IReadOnlyList<TaskDto>>> ForSession(Guid sessionId, CancellationToken ct) => Ok(await monitoring.GetForSessionAsync(sessionId, ct));

    [HttpGet("operations/{id:guid}")]
    public async Task<ActionResult<TaskOperationDto>> Operation(Guid id, CancellationToken ct) => Ok(await monitoring.GetOperationAsync(id, ct));

    /// <summary>
    /// Proof-of-concept task: verifies that a stored image is still intact (decrypts it and compares its SHA-256 with the value
    /// recorded at capture). Read-only and repeatable. One task per evidence record: repeating the request returns the same task.
    /// </summary>
    [HttpPost("evidence-integrity")]
    [Authorize(Roles = Roles.Administrator)]
    public async Task<ActionResult<SubmitTaskResponse>> SubmitEvidenceIntegrity([FromBody] SubmitEvidenceIntegrityRequest request, CancellationToken ct)
    {
        var evidence = await db.CapturedEvidence.AsNoTracking().FirstOrDefaultAsync(e => e.Id == request.EvidenceId, ct)
            ?? throw new KeyNotFoundException("Evidence not found.");
        var result = await store.SubmitAsync(new SubmitTaskRequest(TaskTypes.EvidenceIntegrityCheck, $"evidence-integrity:{evidence.Id}",
            evidence.KycSessionId, TaskReference.Evidence(evidence.Id)), ct);
        if (result.Created)
            audit.Record(Actor, "TASK_SUBMITTED", "WorkTask", result.TaskId.ToString(), null, new { taskType = TaskTypes.EvidenceIntegrityCheck, sessionId = evidence.KycSessionId });
        await db.SaveChangesAsync(ct);
        return result.Created ? Accepted(new SubmitTaskResponse(result.TaskId, true)) : Ok(new SubmitTaskResponse(result.TaskId, false));
    }

    [HttpPost("{id:guid}/cancel")]
    [Authorize(Roles = Roles.Administrator)]
    public async Task<ActionResult> Cancel(Guid id, [FromBody] CancelTaskRequest request, CancellationToken ct)
    {
        _ = await monitoring.GetAsync(id, ct); // 404 for unknown tasks
        var cancelled = await store.CancelAsync(id, "CANCELLED_BY_ADMIN", ct);
        if (!cancelled) return Conflict(new ProblemDetails { Status = 409, Title = "The task has already finished and cannot be cancelled." });
        audit.Record(Actor, "TASK_CANCELLED", "WorkTask", id.ToString(), null, new { reasonGiven = !string.IsNullOrWhiteSpace(request.Reason) });
        await db.SaveChangesAsync(ct);
        return NoContent();
    }
}
