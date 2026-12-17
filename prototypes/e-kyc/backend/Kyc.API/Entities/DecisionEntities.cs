using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Kyc.API.Contracts.V1;

namespace Kyc.API.Entities;

/// <summary>
/// One structured decision event (decision D5), stored in the shape of the <see cref="DecisionEvent"/> contract.
/// Append-only: updates and deletes are rejected by the DbContext and by a database trigger; a correction is a new event.
/// It holds codes, ids and the staff member's rationale, never applicant data or identifier values. It is part of the
/// record that outlives the deletion of raw evidence.
/// </summary>
public class DecisionEventRecord
{
    /// <summary>Database-assigned; the order in which events were written.</summary>
    public long Id { get; set; }
    public Guid EventId { get; set; }
    public Guid KycSessionId { get; set; }
    public KycSession KycSession { get; set; } = null!;
    public EventType EventType { get; set; }
    [MaxLength(64)] public string? CheckType { get; set; }
    [MaxLength(64)] public string? RequirementKey { get; set; }
    public PageKey? PageKey { get; set; }
    public CheckOutcome? Outcome { get; set; }
    public ReasonCategory? ReasonCategory { get; set; }
    [MaxLength(2000)] public required string Explanation { get; set; }
    public required string EvidenceRefsJson { get; set; }
    public ActorType ActorType { get; set; }
    /// <summary>Staff user id; null for the system.</summary>
    [MaxLength(64)] public string? ActorId { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    [MaxLength(32)] public required string PolicyVersion { get; set; }
    [MaxLength(32)] public required string WorkflowVersion { get; set; }
    [MaxLength(512)] public string? ProviderRefJson { get; set; }
    public CaseState? PreviousState { get; set; }
    public CaseState? ResultingState { get; set; }
    [MaxLength(2000)] public string? ReviewerComment { get; set; }
    [MaxLength(64)] public string? SecondApproverId { get; set; }
    public Guid? CorrectsEventId { get; set; }
    /// <summary>The exception a step belongs to: the event id of the request. Null outside an exception.</summary>
    public Guid? ExceptionId { get; set; }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public IReadOnlyList<string> EvidenceRefs() => JsonSerializer.Deserialize<List<string>>(EvidenceRefsJson, Json) ?? [];

    public DecisionEvent ToContract() => new()
    {
        EventId = EventId.ToString(), CaseId = KycSessionId.ToString(), EventType = EventType, CheckType = CheckType,
        RequirementKey = RequirementKey, PageKey = PageKey, Outcome = Outcome, ReasonCategory = ReasonCategory,
        Explanation = Explanation, EvidenceRefs = EvidenceRefs(), ActorType = ActorType, ActorId = ActorId, OccurredAt = OccurredAt,
        PolicyVersion = PolicyVersion, WorkflowVersion = WorkflowVersion,
        ProviderRef = ProviderRefJson is null ? null : JsonSerializer.Deserialize<ProviderRef>(ProviderRefJson, Json),
        PreviousState = PreviousState, ResultingState = ResultingState, ReviewerComment = ReviewerComment,
        SecondApproverId = SecondApproverId, CorrectsEventId = CorrectsEventId?.ToString(), ExceptionId = ExceptionId?.ToString(),
    };
}
