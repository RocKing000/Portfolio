using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Services.Decisions;
using Kyc.API.Services.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Services.Assessments;

/// <summary>
/// The one place assessments are recorded. It asks every producer about the case, applies the approval rule, and appends what is
/// new as an assessment revision plus a decision event. Nothing is saved here: the caller saves it with the change it belongs to.
/// </summary>
public sealed class AssessmentOrchestrator(
    KycDbContext db, IEnumerable<IAssessmentProducer> producers, ApprovedVerificationModels models, ApprovedDocumentRoutes routes,
    TimeProvider clock, ILogger<AssessmentOrchestrator> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Returns how many assessments were added.</summary>
    public async Task<int> RefreshAsync(Guid sessionId, string correlationId, CancellationToken ct)
    {
        var facts = await CaseFacts.LoadAsync(db, sessionId, ct);
        if (facts is null) return 0;

        var latest = await LatestAsync(db, sessionId, ct);
        DecisionLog? log = null;
        var now = clock.GetUtcNow();
        var added = 0;
        var found = new List<AssessmentDraft>();
        foreach (var producer in producers) found.AddRange(await producer.ProduceAsync(facts, correlationId, ct));
        {
            foreach (var draft in Reconcile(found.Select(Judge)))
            {
                var hash = Hash(draft);
                latest.TryGetValue(draft.SubjectKey, out var previous);
                if (previous?.IdempotencyKey == hash) continue;

                var record = new AssessmentRecord
                {
                    AssessmentId = Guid.NewGuid(), KycSessionId = sessionId, Type = draft.Type, SubjectKey = draft.SubjectKey,
                    Revision = (previous?.Revision ?? 0) + 1, RequirementKey = draft.RequirementKey, DocumentKind = draft.DocumentKind,
                    PageKey = draft.PageKey, AttemptId = draft.AttemptId, FieldKey = draft.FieldKey, Mandatory = draft.Mandatory,
                    Outcome = draft.Outcome, ReasonCategory = draft.ReasonCategory, ReasonCode = draft.ReasonCode,
                    Explanation = draft.Explanation,
                    EvidenceRefsJson = JsonSerializer.Serialize(draft.Evidence.Select(e => e.ToString()), Json), Source = draft.Source,
                    ProviderRefJson = draft.Provider is null ? null : JsonSerializer.Serialize(draft.Provider, Json),
                    // Where nothing implements the check, the record says that rather than naming no method at all.
                    MethodId = draft.MethodId ?? "not-implemented",
                    RuleVersion = AssessmentSubjects.RuleVersion, PolicyVersion = ReviewPolicy.Version,
                    ConfigurationVersion = draft.ConfigurationVersion, ProcessedAt = draft.ProcessedAt, AssessedAt = now,
                    InputsJson = draft.Readings is { } readings ? JsonSerializer.Serialize(new ComparisonInputs(readings), Json)
                        : draft.Inputs is null ? null : JsonSerializer.Serialize(draft.Inputs, Json),
                    CorrelationId = correlationId, IdempotencyKey = hash,
                };
                db.AssessmentRecords.Add(record);
                latest[draft.SubjectKey] = record;
                added++;

                log ??= await DecisionLog.LoadAsync(db, facts.Session, now, ct);
                log.Add(EventType.CHECK_RECORDED, ActorType.SYSTEM, null, $"{draft.ReasonCode}: {draft.Explanation}",
                    category: draft.ReasonCategory, checkType: draft.Type.ToString(), outcome: draft.Outcome, evidence: draft.Evidence,
                    requirementKey: draft.RequirementKey, pageKey: draft.PageKey, provider: draft.Provider);
            }
        }
        if (added > 0) logger.LogInformation("Recorded {Count} assessments ({CorrelationId})", added, correlationId);
        return added;
    }

    /// <summary>One answer per subject. Where two disagree, the one that counts least against approval never wins.</summary>
    public static IReadOnlyList<AssessmentDraft> Reconcile(IEnumerable<AssessmentDraft> drafts) =>
        drafts.GroupBy(d => d.SubjectKey).Select(g => g.OrderBy(d => Severity(d.Outcome)).First()).ToList();

    private static int Severity(CheckOutcome outcome) => outcome switch
    {
        CheckOutcome.FAILED => 0, CheckOutcome.SIMULATED => 1, CheckOutcome.INCONCLUSIVE => 2, CheckOutcome.UNAVAILABLE => 3,
        CheckOutcome.UNSUPPORTED => 4, CheckOutcome.NOT_APPLICABLE => 5, _ => 6,
    };

    /// <summary>
    /// A pass is a pass only with named provenance, from an approved method, and not simulated. Anything else keeps what the
    /// method reported in the reason code and counts for nothing.
    /// </summary>
    private AssessmentDraft Judge(AssessmentDraft d)
    {
        if (d.Provider is { Simulated: true } && d.Outcome != CheckOutcome.SIMULATED)
            return d with { Outcome = CheckOutcome.SIMULATED, Explanation = d.Explanation + " The result is simulated." };
        if (d.Outcome != CheckOutcome.PASSED) return d;
        if (d.Provider is null)
            return d with { Outcome = CheckOutcome.INCONCLUSIVE, ReasonCode = d.ReasonCode + "_NO_PROVENANCE", Explanation = d.Explanation + " It names no source, so it does not count." };
        return AssessmentSubjects.IsApproved(d.Type, d.MethodId, models, routes) ? d : d with
        {
            Outcome = CheckOutcome.INCONCLUSIVE, ReasonCode = d.ReasonCode + "_METHOD_NOT_APPROVED",
            Explanation = d.Explanation + " The method is not approved, so this does not count.",
        };
    }

    private static string Hash(AssessmentDraft d)
    {
        var content = string.Join('|', d.SubjectKey, d.Outcome, d.ReasonCode, d.Mandatory, d.MethodId, d.ConfigurationVersion,
            d.AttemptId, d.Provider?.Provider, d.Provider?.Version, d.Provider?.Simulated, string.Join(',', d.Evidence.Order()),
            d.Inputs?.PortraitRef, d.Inputs?.SelfieEvidenceRef);
        // A comparison made from other readings is another finding, even over the same images with the same answer.
        if (d.Readings is { } readings) content += "|" + string.Join(',', readings);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
    }

    /// <summary>The current assessment of every subject: its highest revision, including ones not yet saved.</summary>
    public static async Task<Dictionary<string, AssessmentRecord>> LatestAsync(KycDbContext db, Guid sessionId, CancellationToken ct)
    {
        await db.AssessmentRecords.Where(r => r.KycSessionId == sessionId).LoadAsync(ct);
        return db.AssessmentRecords.Local.Where(r => r.KycSessionId == sessionId)
            .GroupBy(r => r.SubjectKey).ToDictionary(g => g.Key, g => g.MaxBy(r => r.Revision)!);
    }
}
