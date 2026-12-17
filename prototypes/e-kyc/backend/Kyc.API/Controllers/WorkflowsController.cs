using Kyc.API.DTOs;
using Kyc.API.Models;
using Kyc.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Kyc.API.Controllers;

/// <summary>
/// Workflow configuration. The six stations are fixed (key and order); administrators edit
/// station parameters on a DRAFT version and publish it. Published versions are immutable.
/// </summary>
[Route("api/workflows")]
[Authorize(Roles = Roles.AdminOrOperator)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
public sealed class WorkflowsController(IWorkflowAdminService workflows) : ApiControllerBase
{
    /// <summary>Active published workflow. Anonymous callers get the applicant-facing view; staff get full configuration.</summary>
    [HttpGet("active")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(ActiveWorkflowDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(WorkflowVersionDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> Active(CancellationToken ct) =>
        User.IsInRole(Roles.Administrator) || User.IsInRole(Roles.KycOperator)
            ? Ok(await workflows.GetActiveAsync(ct))
            : Ok(await workflows.GetActivePublicAsync(ct));

    /// <summary>All versions, newest first.</summary>
    [HttpGet("versions")]
    public async Task<ActionResult<List<WorkflowVersionSummaryDto>>> Versions(CancellationToken ct) => Ok(await workflows.GetVersionsAsync(ct));

    /// <summary>A workflow version with its station configuration.</summary>
    [HttpGet("{id:guid}")]
    public async Task<ActionResult<WorkflowVersionDto>> Get(Guid id, CancellationToken ct) => Ok(await workflows.GetVersionAsync(id, ct));

    /// <summary>Create a draft copied from the active published version.</summary>
    [HttpPost("drafts")]
    [Authorize(Roles = Roles.Administrator)]
    [ProducesResponseType(typeof(WorkflowVersionDto), StatusCodes.Status201Created)]
    public async Task<ActionResult<WorkflowVersionDto>> CreateDraft([FromBody] CreateDraftRequest? request, CancellationToken ct)
    {
        var draft = await workflows.CreateDraftAsync(request ?? new CreateDraftRequest(null), Actor, ct);
        return CreatedAtAction(nameof(Get), new { id = draft.Id }, draft);
    }

    /// <summary>Update one station of a draft. <paramref name="stationId"/> is the fixed station key, e.g. DOCUMENT_CAPTURE.</summary>
    [HttpPut("{id:guid}/stations/{stationId}")]
    [Authorize(Roles = Roles.Administrator)]
    public async Task<ActionResult<StationConfigurationDto>> UpdateStation(Guid id, StationKey stationId, [FromBody] UpdateStationRequest request, CancellationToken ct) =>
        Ok(await workflows.UpdateStationAsync(id, stationId, request, Actor, ct));

    /// <summary>Validate and publish a draft. New sessions use it; existing sessions keep their snapshot.</summary>
    [HttpPost("{id:guid}/publish")]
    [Authorize(Roles = Roles.Administrator)]
    public async Task<ActionResult<WorkflowVersionDto>> Publish(Guid id, [FromBody] PublishRequest? request, CancellationToken ct) =>
        Ok(await workflows.PublishAsync(id, request ?? new PublishRequest(null), Actor, ct));

    /// <summary>All workflow definitions (name, code, default flag, published and draft version numbers).</summary>
    [HttpGet("definitions")]
    public async Task<ActionResult<List<WorkflowDefinitionDto>>> Definitions(CancellationToken ct) => Ok(await workflows.GetDefinitionsAsync(ct));

    /// <summary>Create a new workflow (a draft v1 with the six fixed stations and no requirements yet).</summary>
    [HttpPost]
    [Authorize(Roles = Roles.Administrator)]
    [ProducesResponseType(typeof(WorkflowVersionDto), StatusCodes.Status201Created)]
    public async Task<ActionResult<WorkflowVersionDto>> Create([FromBody] CreateWorkflowRequest request, CancellationToken ct)
    {
        var created = await workflows.CreateWorkflowAsync(request, Actor, ct);
        return CreatedAtAction(nameof(Get), new { id = created.Id }, created);
    }

    /// <summary>Edit a workflow's name and description (not versioned).</summary>
    [HttpPut("definitions/{definitionId:guid}")]
    [Authorize(Roles = Roles.Administrator)]
    public async Task<ActionResult<WorkflowDefinitionDto>> UpdateMetadata(Guid definitionId, [FromBody] UpdateWorkflowMetadataRequest request, CancellationToken ct) =>
        Ok(await workflows.UpdateMetadataAsync(definitionId, request, Actor, ct));

    /// <summary>Make a workflow the one new sessions use (it must have a published version).</summary>
    [HttpPost("definitions/{definitionId:guid}/default")]
    [Authorize(Roles = Roles.Administrator)]
    public async Task<ActionResult<WorkflowDefinitionDto>> SetDefault(Guid definitionId, CancellationToken ct) =>
        Ok(await workflows.SetDefaultAsync(definitionId, Actor, ct));

    /// <summary>Replace the document requirements of a draft. Incomplete drafts are accepted; validate and publish enforce the rules.</summary>
    [HttpPut("{id:guid}/requirements")]
    [Authorize(Roles = Roles.Administrator)]
    public async Task<ActionResult<WorkflowVersionDto>> SetRequirements(Guid id, [FromBody] SetRequirementsRequest request, CancellationToken ct) =>
        Ok(await workflows.SetRequirementsAsync(id, request, Actor, ct));

    /// <summary>Set the routing metadata of a draft (audited). Published versions are immutable and cannot be changed.</summary>
    [HttpPut("{id:guid}/routing")]
    [Authorize(Roles = Roles.Administrator)]
    public async Task<ActionResult<WorkflowVersionDto>> SetRouting(Guid id, [FromBody] SetRoutingRequest request, CancellationToken ct) =>
        Ok(await workflows.SetRoutingAsync(id, request, Actor, ct));

    /// <summary>Check a version against every publish rule without publishing it.</summary>
    [HttpPost("{id:guid}/validate")]
    public async Task<ActionResult<WorkflowValidationReportDto>> Validate(Guid id, CancellationToken ct) => Ok(await workflows.ValidateAsync(id, ct));

    /// <summary>Copy any version into a new draft of the same workflow, or (with newCode) into a new workflow.</summary>
    [HttpPost("{id:guid}/clone")]
    [Authorize(Roles = Roles.Administrator)]
    public async Task<ActionResult<WorkflowVersionDto>> Clone(Guid id, [FromBody] CloneWorkflowRequest? request, CancellationToken ct)
    {
        var clone = await workflows.CloneAsync(id, request ?? new CloneWorkflowRequest(null, null, null), Actor, ct);
        return CreatedAtAction(nameof(Get), new { id = clone.Id }, clone);
    }

    /// <summary>Retire a published version. Sessions already started keep their snapshot.</summary>
    [HttpPost("{id:guid}/retire")]
    [Authorize(Roles = Roles.Administrator)]
    public async Task<ActionResult<WorkflowVersionDto>> Retire(Guid id, CancellationToken ct) => Ok(await workflows.RetireAsync(id, Actor, ct));

    /// <summary>Discard a draft version.</summary>
    [HttpDelete("{id:guid}")]
    [Authorize(Roles = Roles.Administrator)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Discard(Guid id, CancellationToken ct)
    {
        await workflows.DiscardDraftAsync(id, Actor, ct);
        return NoContent();
    }
}
