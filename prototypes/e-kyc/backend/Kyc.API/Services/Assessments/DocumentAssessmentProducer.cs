using Kyc.API.Contracts.V1;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Assurance;
using Kyc.API.Services.Ocr;
using Kyc.API.Services.Workflow;

namespace Kyc.API.Services.Assessments;

/// <summary>
/// Every layer of every page of every document the case holds or must hold, from what the product really measured. Layers the
/// product cannot assess say so (the draft assurance routes, decision D8).
/// </summary>
public sealed class DocumentAssessmentProducer : IAssessmentProducer
{
    public Task<IReadOnlyList<AssessmentDraft>> ProduceAsync(CaseFacts facts, string correlationId, CancellationToken ct)
    {
        var drafts = new List<AssessmentDraft>();
        foreach (var document in facts.Documents)
        {
            drafts.Add(Classification(document));
            if (document.Kind is not { } kind)
            {
                drafts.AddRange(document.RequiredSides.Select(side => new AssessmentDraft
                {
                    Type = AssessmentType.DOCUMENT_STRUCTURE, RequirementKey = document.Key, PageKey = AssessmentSubjects.Page(side),
                    Mandatory = document.Mandatory, Outcome = CheckOutcome.UNSUPPORTED, ReasonCode = "DOCUMENT_TYPE_NOT_ESTABLISHED",
                    ReasonCategory = ReasonCategory.UNSUPPORTED_CASE, Source = AssessmentSource.NONE,
                    Explanation = "The type of this document is not established, so no assurance route applies to it.",
                }));
                continue;
            }
            var route = AssuranceRoutes.For(kind);
            foreach (var side in document.RequiredSides.Union(document.Pages.Keys))
                drafts.AddRange(Page(facts, document, route, side));
        }
        return Task.FromResult<IReadOnlyList<AssessmentDraft>>(drafts);
    }

    private static IEnumerable<AssessmentDraft> Page(CaseFacts facts, CaseDocument document, AssuranceRoute route, string side)
    {
        var page = AssessmentSubjects.Page(side);
        var captured = document.Pages.TryGetValue(side, out var evidenceId);
        AssessmentDraft Draft(AssessmentType type, bool mandatory, CheckOutcome outcome, string code, string explanation,
            ReasonCategory? category = null) => new()
            {
                Type = type, RequirementKey = document.Key, DocumentKind = route.DocumentKind, PageKey = page,
                Mandatory = mandatory && document.Mandatory, Outcome = outcome, ReasonCode = code, Explanation = explanation,
                ReasonCategory = category, Evidence = captured ? [evidenceId] : [], MethodId = route.ApprovalId,
                ConfigurationVersion = route.Version,
            };

        if (!route.Pages.TryGetValue(page, out var layers))
        {
            yield return Draft(AssessmentType.DOCUMENT_STRUCTURE, true, CheckOutcome.UNSUPPORTED, "PAGE_NOT_IN_ROUTE",
                "The assurance route of this document does not know this page.", ReasonCategory.UNSUPPORTED_CASE);
            yield break;
        }

        foreach (var layer in layers)
        {
            if (!AssessmentSubjects.PageLayers.TryGetValue(layer.Layer, out var type)) continue;
            if (!layer.Applies)
                yield return Draft(type, false, CheckOutcome.NOT_APPLICABLE, "LAYER_NOT_APPLICABLE", layer.Explanation);
            else if (!captured)
                yield return Draft(type, layer.Mandatory, CheckOutcome.UNAVAILABLE, "PAGE_NOT_CAPTURED",
                    "This page was not captured, so it could not be assessed.", ReasonCategory.CAPTURE_QUALITY);
            else if (type == AssessmentType.CAPTURE_QUALITY)
                yield return Quality(document, Draft(type, layer.Mandatory, CheckOutcome.UNAVAILABLE, "", ""));
            else if (type == AssessmentType.OCR_EXTRACTION)
                yield return Extraction(document, Draft(type, layer.Mandatory, CheckOutcome.UNAVAILABLE, "", ""));
            else if (type == AssessmentType.DOCUMENT_CRYPTOGRAPHIC && layer.Mandatory
                     && facts.Results.Any(r => r.CheckType == CheckType.QR_BARCODE && r.IsMock))
                yield return Draft(type, layer.Mandatory, CheckOutcome.SIMULATED, "SIMULATED_CODE_READ",
                    "The code read on this case was simulated. Nothing was decoded or verified.");
            else
                yield return Draft(type, layer.Mandatory, layer.Today, type switch
                {
                    AssessmentType.DOCUMENT_STRUCTURE => "NO_STRUCTURE_CHECK",
                    AssessmentType.DOCUMENT_CRYPTOGRAPHIC => "SIGNATURE_VERIFICATION_NOT_SUPPORTED",
                    AssessmentType.DOCUMENT_ISSUER => "NO_ISSUER_VERIFICATION",
                    _ => "NO_APPROVED_EXAMINATION_PROCEDURE",
                }, layer.Explanation, layer.Reason) with { Source = AssessmentSource.NONE };
        }
    }

    private static ProviderRef Engine(DocumentOcrResult reading) => new()
    {
        Provider = reading.Engine, Version = reading.EngineVersion, Simulated = reading.IsMock,
    };

    private static AssessmentDraft Reading(DocumentOcrResult reading, AssessmentDraft draft, CheckOutcome outcome, string code,
        string explanation, ReasonCategory? category = null) => draft with
        {
            Outcome = outcome, ReasonCode = code, Explanation = explanation, ReasonCategory = category, Provider = Engine(reading),
            Source = AssessmentSource.PROCESSING_SERVICE, ProcessedAt = reading.CreatedAt,
        };

    private static AssessmentDraft Quality(CaseDocument document, AssessmentDraft draft)
    {
        if (document.Reading is not { } r)
            return draft with { ReasonCode = "QUALITY_NOT_MEASURED", Explanation = "No measurement of these images exists." };
        if (r.IsMock) return Reading(r, draft, CheckOutcome.SIMULATED, "SIMULATED_READING", "The image quality was simulated.");
        return !string.IsNullOrEmpty(r.RetryReasonsJson) && r.RetryReasonsJson != "[]"
            ? Reading(r, draft, CheckOutcome.INCONCLUSIVE, "QUALITY_ISSUE_REPORTED", "The reading reported a problem with the image.",
                ReasonCategory.CAPTURE_QUALITY)
            : Reading(r, draft, CheckOutcome.PASSED, "NO_QUALITY_ISSUE_REPORTED", "No image problem was reported.");
    }

    private static AssessmentDraft Extraction(CaseDocument document, AssessmentDraft draft)
    {
        if (document.Reading is not { } r)
            return draft with { ReasonCode = "DOCUMENT_NOT_READ", Explanation = "The document was not read." };
        if (r.IsMock) return Reading(r, draft, CheckOutcome.SIMULATED, "SIMULATED_READING", "The text reading was simulated.");
        if (r.ExpiryStatus == ExpiryStatuses.Expired)
            return Reading(r, draft, CheckOutcome.FAILED, "DOCUMENT_EXPIRED", "The document has expired.", ReasonCategory.EXPIRED_DOCUMENT);
        if (r.Fields.Any(f => f.Reconciliation == "MISMATCH"))
            return Reading(r, draft, CheckOutcome.FAILED, "SOURCE_VALUES_CONFLICT",
                "Two sources on the same document give different values.", ReasonCategory.DATA_CONFLICT);
        if (r.RecommendedAction == "REJECT")
            return Reading(r, draft, CheckOutcome.FAILED, "READING_REPORTS_A_FAILURE", "The reading reported a failed rule.",
                ReasonCategory.DOCUMENT_MISMATCH);
        if (DocumentAssurance.ReviewReasons(r).FirstOrDefault() is { } reason)
            return Reading(r, draft, CheckOutcome.INCONCLUSIVE, reason, "The reading needs a person to look at it.");
        return r.RecommendedAction == "PROCEED"
            ? Reading(r, draft, CheckOutcome.PASSED, "TEXT_READ", "The required fields were read. This does not show authenticity.")
            : Reading(r, draft, CheckOutcome.INCONCLUSIVE, "READING_NEEDS_REVIEW", "The reading needs a person to look at it.");
    }

    private static AssessmentDraft Classification(CaseDocument document)
    {
        var draft = new AssessmentDraft
        {
            Type = AssessmentType.DOCUMENT_CLASSIFICATION, RequirementKey = document.Key, DocumentKind = document.Kind,
            Mandatory = document.Mandatory, Outcome = CheckOutcome.UNAVAILABLE, ReasonCode = "DOCUMENT_NOT_CLASSIFIED",
            Explanation = "No classification of the images held now exists.", Evidence = document.Pages.Values.Order().ToList(),
            MethodId = document.Kind is { } k ? AssuranceRoutes.For(k).ApprovalId : null,
        };
        if (document.Reading is not { } r) return draft;
        if (r.IsMock) return Reading(r, draft, CheckOutcome.SIMULATED, "SIMULATED_READING", "The classification was simulated.");
        if (document.ExpectedType is { } expected && r.DocumentType != expected)
            return Reading(r, draft, CheckOutcome.FAILED, "DOCUMENT_TYPE_MISMATCH",
                "The document recognised is not the one this requirement asks for.", ReasonCategory.DOCUMENT_MISMATCH);
        return document.Kind is null
            ? Reading(r, draft, CheckOutcome.INCONCLUSIVE, "DOCUMENT_TYPE_NOT_ESTABLISHED", "The type of document was not established.")
            : Reading(r, draft, CheckOutcome.PASSED, "DOCUMENT_TYPE_RECOGNISED", "The expected type of document was recognised.");
    }
}
