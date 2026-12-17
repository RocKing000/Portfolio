using System.Text.Json;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Workflow;
using Kyc.API.Validators;

namespace Kyc.API.Services;

public sealed record AdminActor(Guid? UserId, string UserName, string? IpAddress);

public interface IAuditService
{
    void Record(AdminActor actor, string action, string entityType, string? entityId, object? previous, object? current);
}

public sealed class AuditService(IAuditLogRepository audit, TimeProvider clock) : IAuditService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public void Record(AdminActor actor, string action, string entityType, string? entityId, object? previous, object? current) =>
        audit.Add(new AdminAuditLog
        {
            UserId = actor.UserId,
            UserName = actor.UserName,
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            PreviousValue = previous is null ? null : JsonSerializer.Serialize(previous, Json),
            NewValue = current is null ? null : JsonSerializer.Serialize(current, Json),
            IpAddress = actor.IpAddress,
            Timestamp = clock.GetUtcNow(),
        });
}

public interface IWorkflowAdminService
{
    Task<ActiveWorkflowDto> GetActivePublicAsync(CancellationToken ct);
    Task<WorkflowVersionDto> GetActiveAsync(CancellationToken ct);
    Task<List<WorkflowVersionSummaryDto>> GetVersionsAsync(CancellationToken ct);
    Task<List<WorkflowDefinitionDto>> GetDefinitionsAsync(CancellationToken ct);
    Task<WorkflowVersionDto> CreateWorkflowAsync(CreateWorkflowRequest request, AdminActor actor, CancellationToken ct);
    Task<WorkflowDefinitionDto> UpdateMetadataAsync(Guid definitionId, UpdateWorkflowMetadataRequest request, AdminActor actor, CancellationToken ct);
    Task<WorkflowVersionDto> SetRequirementsAsync(Guid versionId, SetRequirementsRequest request, AdminActor actor, CancellationToken ct);
    Task<WorkflowVersionDto> SetRoutingAsync(Guid versionId, SetRoutingRequest request, AdminActor actor, CancellationToken ct);
    Task<WorkflowValidationReportDto> ValidateAsync(Guid versionId, CancellationToken ct);
    Task<WorkflowVersionDto> CloneAsync(Guid versionId, CloneWorkflowRequest request, AdminActor actor, CancellationToken ct);
    Task<WorkflowVersionDto> RetireAsync(Guid versionId, AdminActor actor, CancellationToken ct);
    Task<WorkflowDefinitionDto> SetDefaultAsync(Guid definitionId, AdminActor actor, CancellationToken ct);
    Task<WorkflowVersionDto> GetVersionAsync(Guid id, CancellationToken ct);
    Task<WorkflowVersionDto> CreateDraftAsync(CreateDraftRequest request, AdminActor actor, CancellationToken ct);
    Task<StationConfigurationDto> UpdateStationAsync(Guid versionId, StationKey key, UpdateStationRequest request, AdminActor actor, CancellationToken ct);
    Task<WorkflowVersionDto> PublishAsync(Guid versionId, PublishRequest request, AdminActor actor, CancellationToken ct);
    Task DiscardDraftAsync(Guid versionId, AdminActor actor, CancellationToken ct);
}

public sealed class WorkflowAdminService(IWorkflowRepository workflows, IAuditService audit, TimeProvider clock,
    ILogger<WorkflowAdminService> logger) : IWorkflowAdminService
{
    public async Task<ActiveWorkflowDto> GetActivePublicAsync(CancellationToken ct)
    {
        var v = await RequireActiveAsync(ct);
        return new ActiveWorkflowDto(v.Id, v.VersionNumber, v.WorkflowDefinition.Name,
            v.Stations.OrderBy(s => s.Sequence).Select(s => new PublicStationDto(
                s.StationKey, s.Sequence, s.Configuration.Title, s.Configuration.Instructions,
                s.Configuration.IsEnabled, s.Configuration.CaptureType)).ToList());
    }

    public async Task<WorkflowVersionDto> GetActiveAsync(CancellationToken ct) => ToDto(await RequireActiveAsync(ct));

    public async Task<List<WorkflowVersionSummaryDto>> GetVersionsAsync(CancellationToken ct)
    {
        var versions = await workflows.GetVersionsAsync(null, ct);
        var result = new List<WorkflowVersionSummaryDto>();
        foreach (var v in versions)
            result.Add(new(v.Id, v.WorkflowDefinition.Code, v.WorkflowDefinition.Name, v.VersionNumber, v.Status, v.Notes,
                v.CreatedAt, v.PublishedAt, await workflows.CountSessionsAsync(v.Id, ct)));
        return result;
    }

    public async Task<WorkflowVersionDto> GetVersionAsync(Guid id, CancellationToken ct) =>
        ToDto(await workflows.GetVersionAsync(id, ct) ?? throw new KeyNotFoundException("Workflow version not found."));

    public async Task<WorkflowVersionDto> CreateDraftAsync(CreateDraftRequest request, AdminActor actor, CancellationToken ct)
    {
        var active = request.WorkflowDefinitionId is { } defId
            ? await workflows.GetLatestVersionAsync(defId, ct) ?? throw new KeyNotFoundException("Workflow not found.")
            : await RequireActiveAsync(ct);
        var existing = await workflows.GetDraftAsync(active.WorkflowDefinitionId, ct);
        if (existing is not null)
            throw new WorkflowViolationException("DRAFT_EXISTS", $"Draft version {existing.VersionNumber} already exists. Edit or discard it first.");

        var draft = NewDraft(active.WorkflowDefinition, await workflows.GetMaxVersionNumberAsync(active.WorkflowDefinitionId, ct) + 1, actor, active.Id,
            // Copy the six fixed stations (and any document requirements) with their current configuration.
            active.Stations.OrderBy(x => x.Sequence).Select(x => DefaultWorkflow.ToEntity(DefaultWorkflow.ToSnapshot(x))).ToList(),
            active.Requirements.OrderBy(x => x.DisplayOrder).Select(x => DefaultWorkflow.ToEntity(DefaultWorkflow.ToSnapshot(x))).ToList(),
            active.UsesRequirements, request.Notes);
        draft.RoutingMode = active.RoutingMode;
        draft.CompatibilityContract = active.CompatibilityContract;
        workflows.AddVersion(draft);
        audit.Record(actor, "WORKFLOW_DRAFT_CREATED", "WorkflowVersion", draft.Id.ToString(),
            new { basedOnVersion = active.VersionNumber }, new { versionNumber = draft.VersionNumber, draft.Notes });
        await workflows.SaveChangesAsync(ct);

        logger.LogInformation("Workflow draft v{Version} created by {User}", draft.VersionNumber, actor.UserName);
        return ToDto(draft);
    }

    public async Task<StationConfigurationDto> UpdateStationAsync(Guid versionId, StationKey key, UpdateStationRequest r,
        AdminActor actor, CancellationToken ct)
    {
        var version = await workflows.GetVersionAsync(versionId, ct) ?? throw new KeyNotFoundException("Workflow version not found.");
        if (version.Status != WorkflowVersionStatus.DRAFT)
            throw new WorkflowViolationException("VERSION_IMMUTABLE", "Published and retired versions cannot be edited. Create a draft first.");
        var station = version.Stations.SingleOrDefault(s => s.StationKey == key)
            ?? throw new KeyNotFoundException($"Station {key} not found.");

        var before = DefaultWorkflow.ToSnapshot(station);
        var after = before with
        {
            Title = r.Title.Trim(), Instructions = r.Instructions.Trim(), IsEnabled = r.IsEnabled, CaptureType = r.CaptureType,
            RequireBackSide = r.RequireBackSide, OcrEnabled = r.OcrEnabled, FraudCheckEnabled = r.FraudCheckEnabled,
            FaceMatchEnabled = r.FaceMatchEnabled, LivenessEnabled = r.LivenessEnabled, MinConfidence = r.MinConfidence,
            LivenessThreshold = r.LivenessThreshold, MaxRetries = r.MaxRetries, TimeoutSeconds = r.TimeoutSeconds,
            FailureAction = r.FailureAction, AlwaysRequireManualReview = r.AlwaysRequireManualReview,
        };
        var issues = WorkflowConfigurationValidator.ValidateStation(after);
        if (issues.Count > 0) throw new RequestValidationException(issues);

        DefaultWorkflow.ApplyTo(station.Configuration, after);
        audit.Record(actor, "STATION_UPDATED", "StationConfiguration", $"{version.VersionNumber}:{key}", Diff(before, after).Old, Diff(before, after).New);
        await workflows.SaveChangesAsync(ct);
        return ToDto(station);
    }

    public async Task<WorkflowVersionDto> PublishAsync(Guid versionId, PublishRequest request, AdminActor actor, CancellationToken ct)
    {
        var version = await workflows.GetVersionAsync(versionId, ct) ?? throw new KeyNotFoundException("Workflow version not found.");
        if (version.Status != WorkflowVersionStatus.DRAFT)
            throw new WorkflowViolationException("NOT_A_DRAFT", "Only draft versions can be published.");

        var (issues, _) = Evaluate(version);
        if (issues.Count > 0) throw new RequestValidationException(issues);

        var previous = await workflows.GetActivePublishedAsync(version.WorkflowDefinition.Code, ct);
        if (previous is not null) previous.Status = WorkflowVersionStatus.RETIRED;

        version.Status = WorkflowVersionStatus.PUBLISHED;
        version.PublishedAt = clock.GetUtcNow();
        version.PublishedByUserId = actor.UserId;
        if (!string.IsNullOrWhiteSpace(request.Notes)) version.Notes = request.Notes.Trim();

        audit.Record(actor, "WORKFLOW_PUBLISHED", "WorkflowVersion", version.Id.ToString(),
            previous is null ? null : new { activeVersion = previous.VersionNumber },
            new { activeVersion = version.VersionNumber, version.Notes });
        await workflows.SaveChangesAsync(ct);
        logger.LogInformation("Workflow v{Version} published by {User}", version.VersionNumber, actor.UserName);
        return ToDto(version);
    }

    public async Task DiscardDraftAsync(Guid versionId, AdminActor actor, CancellationToken ct)
    {
        var version = await workflows.GetVersionAsync(versionId, ct) ?? throw new KeyNotFoundException("Workflow version not found.");
        if (version.Status != WorkflowVersionStatus.DRAFT)
            throw new WorkflowViolationException("NOT_A_DRAFT", "Only draft versions can be discarded.");
        workflows.RemoveVersion(version);
        audit.Record(actor, "WORKFLOW_DRAFT_DISCARDED", "WorkflowVersion", version.Id.ToString(),
            new { versionNumber = version.VersionNumber }, null);
        await workflows.SaveChangesAsync(ct);
    }

    // Phase 5: definitions and requirements

    public async Task<List<WorkflowDefinitionDto>> GetDefinitionsAsync(CancellationToken ct) =>
        (await workflows.GetDefinitionsAsync(ct)).Select(ToDto).ToList();

    public async Task<WorkflowVersionDto> CreateWorkflowAsync(CreateWorkflowRequest request, AdminActor actor, CancellationToken ct)
    {
        var code = request.Code.Trim().ToUpperInvariant();
        if (await workflows.GetDefinitionAsync(code, ct) is not null)
            throw new WorkflowViolationException("WORKFLOW_CODE_EXISTS", $"A workflow with code {code} already exists.");
        var definition = new WorkflowDefinition
        {
            Id = Guid.NewGuid(), Code = code, Name = request.Name.Trim(), Description = request.Description?.Trim(), IsDefault = false,
        };
        var draft = NewDraft(definition, 1, actor, null, DefaultWorkflow.Stations.Select(DefaultWorkflow.ToEntity).ToList(), [], uses: true);
        definition.Versions.Add(draft);
        workflows.AddDefinition(definition);
        audit.Record(actor, "WORKFLOW_CREATED", "WorkflowDefinition", definition.Id.ToString(), null, new { definition.Code, definition.Name });
        await workflows.SaveChangesAsync(ct);
        logger.LogInformation("Workflow {Code} created by {User}", code, actor.UserName);
        return ToDto(draft);
    }

    public async Task<WorkflowDefinitionDto> UpdateMetadataAsync(Guid definitionId, UpdateWorkflowMetadataRequest request, AdminActor actor, CancellationToken ct)
    {
        var def = await workflows.GetDefinitionByIdAsync(definitionId, ct) ?? throw new KeyNotFoundException("Workflow not found.");
        var before = new { def.Name, def.Description };
        def.Name = request.Name.Trim();
        def.Description = request.Description?.Trim();
        audit.Record(actor, "WORKFLOW_METADATA_UPDATED", "WorkflowDefinition", def.Id.ToString(), before, new { def.Name, def.Description });
        await workflows.SaveChangesAsync(ct);
        return ToDto(def);
    }

    public async Task<WorkflowVersionDto> SetRequirementsAsync(Guid versionId, SetRequirementsRequest request, AdminActor actor, CancellationToken ct)
    {
        var version = await workflows.GetVersionAsync(versionId, ct) ?? throw new KeyNotFoundException("Workflow version not found.");
        if (version.Status != WorkflowVersionStatus.DRAFT)
            throw new WorkflowViolationException("VERSION_IMMUTABLE", "Published and retired versions cannot be edited. Create a draft first.");

        var incoming = request.Requirements.Select(ToSnapshot).ToList();
        var storage = StorageGuard(incoming);
        if (storage.Count > 0) throw new RequestValidationException(storage);

        var before = version.Requirements.Select(r => new { r.Key, DocumentType = r.DocumentType.ToString() }).ToList();
        workflows.ReplaceRequirements(version, incoming.Select(DefaultWorkflow.ToEntity).ToList());
        version.UsesRequirements = true;
        audit.Record(actor, "WORKFLOW_REQUIREMENTS_UPDATED", "WorkflowVersion", version.Id.ToString(),
            new { version.VersionNumber, requirements = before },
            new { version.VersionNumber, requirements = incoming.Select(r => new { r.Key, DocumentType = r.DocumentType.ToString(), r.IsRequired, r.AlternativeGroup }).ToList() });
        await workflows.SaveChangesAsync(ct);
        return ToDto(version);
    }

    /// <summary>
    /// Sets the routing metadata of a draft, audited like every other draft change. Published versions are immutable, so this can never
    /// reinterpret one. Setting IDENTIFY_AND_ROUTE also installs the single neutral identity requirement, because that is the only
    /// requirement set a routed version may have.
    /// </summary>
    public async Task<WorkflowVersionDto> SetRoutingAsync(Guid versionId, SetRoutingRequest request, AdminActor actor, CancellationToken ct)
    {
        var version = await workflows.GetVersionAsync(versionId, ct) ?? throw new KeyNotFoundException("Workflow version not found.");
        if (version.Status != WorkflowVersionStatus.DRAFT)
            throw new WorkflowViolationException("VERSION_IMMUTABLE", "Published and retired versions cannot be edited. Create a draft first.");
        var mode = string.IsNullOrWhiteSpace(request.RoutingMode) || request.RoutingMode == RoutingModes.None ? null : request.RoutingMode.Trim();
        var contract = string.IsNullOrWhiteSpace(request.CompatibilityContract) ? null : request.CompatibilityContract.Trim();
        var issues = new List<ValidationIssue>();
        if (mode is not null && !RoutingModes.Supported.Contains(mode)) issues.Add(new("routingMode", $"Unsupported routing mode '{mode}'."));
        if (contract is not null && !RoutingModes.SupportedContracts.Contains(contract)) issues.Add(new("compatibilityContract", $"Unsupported compatibility contract '{contract}'."));
        if (issues.Count > 0) throw new RequestValidationException(issues);

        var before = new { version.RoutingMode, version.CompatibilityContract, requirements = version.Requirements.Select(r => r.Key).ToList() };
        version.RoutingMode = mode;
        version.CompatibilityContract = contract;
        if (mode == RoutingModes.IdentifyAndRoute)
        {
            workflows.ReplaceRequirements(version, [DefaultWorkflow.ToEntity(DefaultWorkflow.IdentityRequirement)]);
            version.UsesRequirements = true;
        }
        audit.Record(actor, "WORKFLOW_ROUTING_UPDATED", "WorkflowVersion", version.Id.ToString(), before,
            new { version.RoutingMode, version.CompatibilityContract, requirements = version.Requirements.Select(r => r.Key).ToList() });
        await workflows.SaveChangesAsync(ct);
        return ToDto(version);
    }

    public async Task<WorkflowValidationReportDto> ValidateAsync(Guid versionId, CancellationToken ct)
    {
        var version = await workflows.GetVersionAsync(versionId, ct) ?? throw new KeyNotFoundException("Workflow version not found.");
        var (errors, warnings) = Evaluate(version);
        return new(errors.Count == 0, errors, warnings);
    }

    public async Task<WorkflowVersionDto> CloneAsync(Guid versionId, CloneWorkflowRequest request, AdminActor actor, CancellationToken ct)
    {
        var source = await workflows.GetVersionAsync(versionId, ct) ?? throw new KeyNotFoundException("Workflow version not found.");
        var stations = source.Stations.OrderBy(s => s.Sequence).Select(s => DefaultWorkflow.ToEntity(DefaultWorkflow.ToSnapshot(s))).ToList();
        var reqs = source.Requirements.OrderBy(r => r.DisplayOrder).Select(r => DefaultWorkflow.ToEntity(DefaultWorkflow.ToSnapshot(r))).ToList();

        WorkflowVersion draft;
        if (!string.IsNullOrWhiteSpace(request.NewCode))
        {
            var code = request.NewCode.Trim().ToUpperInvariant();
            if (await workflows.GetDefinitionAsync(code, ct) is not null)
                throw new WorkflowViolationException("WORKFLOW_CODE_EXISTS", $"A workflow with code {code} already exists.");
            var definition = new WorkflowDefinition
            {
                Id = Guid.NewGuid(), Code = code, Name = (request.NewName ?? $"{source.WorkflowDefinition.Name} (copy)").Trim(),
                Description = source.WorkflowDefinition.Description, IsDefault = false,
            };
            draft = NewDraft(definition, 1, actor, source.Id, stations, reqs, source.UsesRequirements, request.Notes);
            draft.RoutingMode = source.RoutingMode;
            draft.CompatibilityContract = source.CompatibilityContract;
            definition.Versions.Add(draft);
            workflows.AddDefinition(definition);
        }
        else
        {
            var existing = await workflows.GetDraftAsync(source.WorkflowDefinitionId, ct);
            if (existing is not null)
                throw new WorkflowViolationException("DRAFT_EXISTS", $"Draft version {existing.VersionNumber} already exists. Edit or discard it first.");
            draft = NewDraft(source.WorkflowDefinition, await workflows.GetMaxVersionNumberAsync(source.WorkflowDefinitionId, ct) + 1,
                actor, source.Id, stations, reqs, source.UsesRequirements, request.Notes);
            draft.RoutingMode = source.RoutingMode;
            draft.CompatibilityContract = source.CompatibilityContract;
            draft.WorkflowDefinitionId = source.WorkflowDefinitionId;
            workflows.AddVersion(draft);
        }
        audit.Record(actor, "WORKFLOW_CLONED", "WorkflowVersion", draft.Id.ToString(),
            new { source = $"{source.WorkflowDefinition.Code} v{source.VersionNumber}" },
            new { target = $"{draft.WorkflowDefinition.Code} v{draft.VersionNumber}" });
        await workflows.SaveChangesAsync(ct);
        return ToDto(draft);
    }

    public async Task<WorkflowVersionDto> RetireAsync(Guid versionId, AdminActor actor, CancellationToken ct)
    {
        var version = await workflows.GetVersionAsync(versionId, ct) ?? throw new KeyNotFoundException("Workflow version not found.");
        if (version.Status != WorkflowVersionStatus.PUBLISHED)
            throw new WorkflowViolationException("NOT_PUBLISHED", "Only a published version can be retired.");
        version.Status = WorkflowVersionStatus.RETIRED;
        // Sessions already started keep their snapshot and can finish. If this was the default workflow's only published
        // version, new sessions are refused (NO_PUBLISHED_WORKFLOW) until another version is published.
        audit.Record(actor, "WORKFLOW_RETIRED", "WorkflowVersion", version.Id.ToString(),
            new { version.VersionNumber, status = "PUBLISHED" }, new { status = "RETIRED", isDefault = version.WorkflowDefinition.IsDefault });
        await workflows.SaveChangesAsync(ct);
        return ToDto(version);
    }

    public async Task<WorkflowDefinitionDto> SetDefaultAsync(Guid definitionId, AdminActor actor, CancellationToken ct)
    {
        var def = await workflows.GetDefinitionByIdAsync(definitionId, ct) ?? throw new KeyNotFoundException("Workflow not found.");
        if (!await workflows.HasPublishedAsync(def.Id, ct))
            throw new WorkflowViolationException("NO_PUBLISHED_VERSION", "Publish a version before making the workflow the default.");
        foreach (var other in await workflows.GetDefinitionsAsync(ct)) other.IsDefault = other.Id == def.Id;
        audit.Record(actor, "WORKFLOW_DEFAULT_CHANGED", "WorkflowDefinition", def.Id.ToString(), null, new { def.Code });
        await workflows.SaveChangesAsync(ct);
        return ToDto(def);
    }

    // Phase 5 helpers

    private static WorkflowVersion NewDraft(WorkflowDefinition definition, int number, AdminActor actor, Guid? basedOn,
        List<WorkflowStation> stations, List<WorkflowDocumentRequirement> requirements, bool uses, string? notes = null) => new()
    {
        Id = Guid.NewGuid(), WorkflowDefinition = definition, WorkflowDefinitionId = definition.Id, VersionNumber = number,
        Status = WorkflowVersionStatus.DRAFT, Notes = notes?.Trim(), CreatedByUserId = actor.UserId, BasedOnVersionId = basedOn,
        UsesRequirements = uses, Stations = stations, Requirements = requirements,
    };

    private static (List<ValidationIssue> Errors, List<ValidationIssue> Warnings) Evaluate(WorkflowVersion version)
    {
        var stations = version.Stations.Select(DefaultWorkflow.ToSnapshot).ToList();
        var errors = WorkflowConfigurationValidator.ValidateWorkflow(stations);
        var warnings = new List<ValidationIssue>();
        if (version.UsesRequirements)
        {
            var result = WorkflowRequirementValidator.Validate(version.Requirements.Select(DefaultWorkflow.ToSnapshot).ToList(), stations,
                allowAnySupported: version.WorkflowDefinition.Code == DefaultWorkflow.Code, version.RoutingMode, version.CompatibilityContract);
            errors.AddRange(result.Errors);
            warnings.AddRange(result.Warnings);
        }
        else
            warnings.Add(new("requirements", "This version uses legacy single-document capture (no document requirements)."));
        return (errors, warnings);
    }

    private static RequirementSnapshot ToSnapshot(RequirementInput i)
    {
        static string? T(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        return new((i.Key ?? "").Trim().ToUpperInvariant(), (i.Name ?? "").Trim(), i.DocumentType, i.IsRequired, i.DisplayOrder, T(i.Instructions),
            T(i.AlternativeGroup)?.ToUpperInvariant(), i.MinOcrConfidence, i.MinImageQuality, i.RecaptureAllowed, i.MaxAttempts,
            T(i.OcrProfile) ?? i.DocumentType.ToString(), (i.RequiredFields ?? []).Select(f => f.Trim()).ToList(), T(i.ValidationPolicy) ?? "STANDARD",
            (i.Sides ?? []).Select(s => new RequirementSideSnapshot((s.SideKey ?? "").Trim().ToUpperInvariant(), (s.Label ?? "").Trim(), T(s.Instruction), s.Sequence, s.IsRequired)).ToList());
    }

    /// <summary>Drafts may be incomplete, but they must fit the database: reject only what could not be stored.</summary>
    private static List<ValidationIssue> StorageGuard(IReadOnlyList<RequirementSnapshot> reqs)
    {
        var issues = new List<ValidationIssue>();
        if (reqs.Count > WorkflowRequirementValidator.MaxRequirements) issues.Add(new("requirements", "Too many requirements."));
        foreach (var d in reqs.GroupBy(r => r.Key).Where(g => g.Count() > 1)) issues.Add(new("requirements.key", $"Key '{d.Key}' is used more than once."));
        foreach (var r in reqs)
        {
            if (r.Key.Length is < 1 or > 64 || r.Name.Length > 120 || r.OcrProfile.Length > 32 || r.ValidationPolicy.Length > 32 || r.AlternativeGroup?.Length > 64 ||
                r.Instructions?.Length > 500 || System.Text.Json.JsonSerializer.Serialize(r.RequiredFields).Length > 1024)
                issues.Add(new($"requirements.{r.Key}", "A value is too long or empty."));
            if (r.Sides.Count > WorkflowRequirementValidator.MaxSides || r.Sides.GroupBy(s => s.SideKey).Any(g => g.Count() > 1) ||
                r.Sides.GroupBy(s => s.Sequence).Any(g => g.Count() > 1) || r.Sides.Any(s => s.SideKey.Length is < 1 or > 32 || s.Label.Length > 80 || s.Instruction?.Length > 300))
                issues.Add(new($"requirements.{r.Key}.sides", "Sides must have unique keys and sequence numbers and fit their limits."));
        }
        return issues;
    }

    private static WorkflowDefinitionDto ToDto(WorkflowDefinition d) => new(d.Id, d.Code, d.Name, d.Description, d.IsDefault,
        d.Versions.Where(v => v.Status == WorkflowVersionStatus.PUBLISHED).Select(v => (int?)v.VersionNumber).Max(),
        d.Versions.Where(v => v.Status == WorkflowVersionStatus.DRAFT).Select(v => (int?)v.VersionNumber).Max(), d.Versions.Count);

    // helpers

    private async Task<WorkflowVersion> RequireActiveAsync(CancellationToken ct) =>
        await workflows.GetDefaultPublishedAsync(ct)
        ?? throw new WorkflowViolationException("NO_PUBLISHED_WORKFLOW", "No published workflow is available.");

    /// <summary>Only the changed properties are written to the audit log.</summary>
    private static (Dictionary<string, object?> Old, Dictionary<string, object?> New) Diff(StationSnapshot a, StationSnapshot b)
    {
        var oldValues = new Dictionary<string, object?>();
        var newValues = new Dictionary<string, object?>();
        foreach (var prop in typeof(StationSnapshot).GetProperties())
        {
            var x = prop.GetValue(a);
            var y = prop.GetValue(b);
            if (Equals(x, y)) continue;
            var name = char.ToLowerInvariant(prop.Name[0]) + prop.Name[1..];
            oldValues[name] = x is Enum ? x.ToString() : x;
            newValues[name] = y is Enum ? y.ToString() : y;
        }
        return (oldValues, newValues);
    }

    public static StationConfigurationDto ToDto(WorkflowStation s)
    {
        var c = s.Configuration;
        return new(s.Id, s.StationKey, s.Sequence, c.Title, c.Instructions, c.IsEnabled, c.CaptureType, c.RequireBackSide,
            c.OcrEnabled, c.FraudCheckEnabled, c.FaceMatchEnabled, c.LivenessEnabled, c.MinConfidence, c.LivenessThreshold,
            c.MaxRetries, c.TimeoutSeconds, c.FailureAction, c.AlwaysRequireManualReview, c.UpdatedAt);
    }

    public static WorkflowVersionDto ToDto(WorkflowVersion v) => new(
        v.Id, v.WorkflowDefinitionId, v.WorkflowDefinition.Code, v.WorkflowDefinition.Name, v.VersionNumber, v.Status, v.Notes,
        v.CreatedAt, v.PublishedAt, v.BasedOnVersionId, v.Status == WorkflowVersionStatus.DRAFT,
        v.Stations.OrderBy(s => s.Sequence).Select(ToDto).ToList(),
        v.UsesRequirements, v.WorkflowDefinition.IsDefault,
        v.Requirements.OrderBy(r => r.DisplayOrder).Select(DefaultWorkflow.ToSnapshot).ToList(), v.RoutingMode, v.CompatibilityContract);
}
