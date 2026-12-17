using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Assurance;
using Kyc.API.Services.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Services.Assessments;

/// <summary>The assessment picture of one case as staff see it. What satisfies a check is decided by the gate's own rule.</summary>
public sealed class AssessmentViewService(
    KycDbContext db, AssessmentOrchestrator orchestrator, ApprovedVerificationModels models, ApprovedDocumentRoutes routes,
    IAuditService audit)
{
    public async Task<CaseAssessmentsDto> GetAsync(Guid sessionId, CancellationToken ct)
    {
        var facts = await CaseFacts.LoadAsync(db, sessionId, ct) ?? throw new KeyNotFoundException("Session not found.");
        var current = await AssessmentOrchestrator.LatestAsync(db, sessionId, ct);

        var items = current.Values.OrderBy(r => r.RequirementKey, StringComparer.Ordinal).ThenBy(r => r.PageKey).ThenBy(r => r.Type)
            .ThenBy(r => r.FieldKey, StringComparer.Ordinal)
            .Select(r => new AssessmentItemDto(r.ToContract(), AssessmentGate.Name(r.Type),
                AssessmentGate.Problem(r, facts, models, routes), AssessmentGate.IsSuperseded(r, facts)))
            .ToList();

        var missing = Expected(facts).Where(e => !current.ContainsKey(e.SubjectKey))
            .Select(e => new MissingAssessmentDto(e.Type, AssessmentGate.Name(e.Type), e.RequirementKey, e.PageKey)).ToList();

        var values = facts.Documents.Where(d => d.Reading is not null).SelectMany(d => d.Reading!.Fields
            .Where(f => f.CanonicalKey is { } k && CrossDocumentAssessmentProducer.Compared.ContainsKey(k))
            .OrderBy(f => f.CanonicalKey, StringComparer.Ordinal)
            .Select(f => new SourceValueDto(f.CanonicalKey!, f.Label, d.Key, d.Reading!.DocumentType, f.Side, f.DisplayValue,
                f.FieldStatus))).ToList();

        // Satisfied only when nothing mandatory is missing or open, and nothing anywhere failed or was simulated.
        var satisfied = current.Count > 0 && missing.Count == 0
            && items.All(i => i.Problem is null || (!i.Assessment.Mandatory
                && i.Assessment.Outcome is not (CheckOutcome.FAILED or CheckOutcome.SIMULATED)));
        return new(satisfied, items, missing, values);
    }

    /// <summary>Records what is new. Only while the case awaits a decision: a decided case keeps the record it was decided on.</summary>
    public async Task<CaseAssessmentsDto> RefreshAsync(Guid sessionId, AdminActor actor, CancellationToken ct)
    {
        var session = await db.KycSessions.SingleOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new KeyNotFoundException("Session not found.");
        if (session.ReviewStatus != ReviewStatus.PENDING)
            throw new WorkflowViolationException("NOT_AWAITING_REVIEW", "Assessments are run again only while the case awaits a decision.");
        var added = await orchestrator.RefreshAsync(sessionId, $"{session.Reference}-REFRESH", ct);
        audit.Record(actor, "ASSESSMENTS_REFRESHED", "KycSession", sessionId.ToString(), null, new { added });
        await db.SaveChangesAsync(ct);
        return await GetAsync(sessionId, ct);
    }

    private static IEnumerable<(AssessmentType Type, string SubjectKey, string? RequirementKey, PageKey? PageKey)> Expected(CaseFacts facts)
    {
        var required = AssessmentGate.Required(facts).Select(r =>
        {
            var requirement = r.SubjectKey.Split('/')[1];
            return (r.Type, r.SubjectKey, requirement.Length == 0 ? null : requirement, (PageKey?)null);
        });
        var pages = facts.Documents.Where(d => d.Mandatory && d.Kind is not null).SelectMany(d =>
        {
            var route = AssuranceRoutes.For(d.Kind!.Value);
            return d.RequiredSides.SelectMany(side =>
            {
                var page = AssessmentSubjects.Page(side);
                return (route.Pages.GetValueOrDefault(page) ?? []).Where(l => l.Mandatory && AssessmentSubjects.PageLayers.ContainsKey(l.Layer))
                    .Select(l => AssessmentSubjects.PageLayers[l.Layer])
                    .Select(type => (type, AssessmentSubjects.Key(type, d.Key, page), (string?)d.Key, (PageKey?)page));
            });
        });
        return required.Concat(pages);
    }
}
