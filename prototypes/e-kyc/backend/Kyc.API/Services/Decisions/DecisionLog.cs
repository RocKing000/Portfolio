using System.Text.Json;
using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Models;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Services.Decisions;

/// <summary>
/// The decision events of one case, for one request: reads them and stages new ones. Nothing is saved here, so an event is
/// written in the same transaction as the change it records.
/// </summary>
public sealed class DecisionLog(KycDbContext db, KycSession session, List<DecisionEventRecord> events, DateTimeOffset now)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<DecisionLog> LoadAsync(KycDbContext db, KycSession session, DateTimeOffset now, CancellationToken ct) =>
        new(db, session, await db.DecisionEvents.AsNoTracking().Where(e => e.KycSessionId == session.Id).OrderBy(e => e.Id).ToListAsync(ct), now);

    public IReadOnlyList<DecisionEventRecord> Events => events;

    /// <summary>The exception request that still awaits its second approver, if any.</summary>
    public DecisionEventRecord? PendingException => PendingIn(events);

    public static DecisionEventRecord? PendingIn(IEnumerable<DecisionEventRecord> ordered) =>
        ordered.LastOrDefault(e => e.EventType is EventType.EXCEPTION_REQUESTED or EventType.EXCEPTION_APPROVED
            or EventType.EXCEPTION_REFUSED or EventType.EXCEPTION_CANCELLED or EventType.DECISION) is { EventType: EventType.EXCEPTION_REQUESTED } open ? open : null;

    public CaseState State => session.ReviewStatus switch
    {
        ReviewStatus.APPROVED => CaseState.APPROVED,
        ReviewStatus.REJECTED => CaseState.REJECTED,
        ReviewStatus.PENDING => PendingException is null ? CaseState.AWAITING_REVIEW : CaseState.AWAITING_SECOND_APPROVAL,
        _ => session.Status == SessionStatus.EXPIRED ? CaseState.EXPIRED : CaseState.IN_PROGRESS,
    };

    public void Add(EventType type, ActorType actorType, Guid? actorId, string explanation,
        CaseState? previous = null, CaseState? resulting = null, string? comment = null, ReasonCategory? category = null,
        IReadOnlyCollection<Guid>? evidence = null, Guid? secondApproverId = null, Guid? corrects = null,
        string? checkType = null, CheckOutcome? outcome = null, Guid? exceptionId = null, bool opensException = false,
        string? requirementKey = null, PageKey? pageKey = null, ProviderRef? provider = null, Guid? eventId0 = null)
    {
        var eventId = eventId0 ?? Guid.NewGuid();
        var record = new DecisionEventRecord
        {
            ExceptionId = opensException ? eventId : exceptionId,
            EventId = eventId, KycSessionId = session.Id, EventType = type, ActorType = actorType, ActorId = actorId?.ToString(),
            Explanation = explanation.Length > 2000 ? explanation[..2000] : explanation, ReviewerComment = comment,
            PreviousState = previous, ResultingState = resulting, ReasonCategory = category,
            EvidenceRefsJson = JsonSerializer.Serialize((evidence ?? []).Select(x => x.ToString()), Json),
            SecondApproverId = secondApproverId?.ToString(), CorrectsEventId = corrects, CheckType = checkType, Outcome = outcome,
            RequirementKey = requirementKey, PageKey = pageKey,
            ProviderRefJson = provider is null ? null : JsonSerializer.Serialize(provider, Json),
            OccurredAt = now, PolicyVersion = ReviewPolicy.Version, WorkflowVersion = session.WorkflowVersionNumber.ToString(),
        };
        db.DecisionEvents.Add(record);
        events.Add(record);
    }

    /// <summary>
    /// The approval-gate blockers as they stood when a person acted on them. For an exception request they carry its id and the
    /// images held then: that is the scope of the exception.
    /// </summary>
    public void AddBlockers(IEnumerable<DTOs.ReviewBlockerDto> blockers, Guid? exceptionId = null, IReadOnlyCollection<Guid>? held = null)
    {
        foreach (var b in blockers)
            Add(EventType.CHECK_RECORDED, ActorType.SYSTEM, null, ExplanationOf(b), checkType: b.Code, outcome: b.Outcome,
                exceptionId: exceptionId, evidence: held);
    }

    public static string ExplanationOf(DTOs.ReviewBlockerDto b) => b.Detail is null ? b.Explanation : $"{b.Explanation} [{b.Detail}]";
}
