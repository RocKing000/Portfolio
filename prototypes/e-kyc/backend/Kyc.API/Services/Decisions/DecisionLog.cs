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
            or EventType.EXCEPTION_REFUSED or EventType.DECISION) is { EventType: EventType.EXCEPTION_REQUESTED } open ? open : null;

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
        string? checkType = null, CheckOutcome? outcome = null)
    {
        var record = new DecisionEventRecord
        {
            EventId = Guid.NewGuid(), KycSessionId = session.Id, EventType = type, ActorType = actorType, ActorId = actorId?.ToString(),
            Explanation = explanation.Length > 2000 ? explanation[..2000] : explanation, ReviewerComment = comment,
            PreviousState = previous, ResultingState = resulting, ReasonCategory = category,
            EvidenceRefsJson = JsonSerializer.Serialize((evidence ?? []).Select(x => x.ToString()), Json),
            SecondApproverId = secondApproverId?.ToString(), CorrectsEventId = corrects, CheckType = checkType, Outcome = outcome,
            OccurredAt = now, PolicyVersion = ReviewPolicy.Version, WorkflowVersion = session.WorkflowVersionNumber.ToString(),
        };
        db.DecisionEvents.Add(record);
        events.Add(record);
    }

    /// <summary>The approval-gate blockers as they stood when a person acted on them.</summary>
    public void AddBlockers(IEnumerable<string> codes)
    {
        foreach (var blocker in codes.Select(GateBlockers.Describe))
            Add(EventType.CHECK_RECORDED, ActorType.SYSTEM, null, blocker.Explanation, checkType: blocker.Code, outcome: blocker.Outcome);
    }
}
