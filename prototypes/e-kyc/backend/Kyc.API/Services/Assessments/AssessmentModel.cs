using Kyc.API.Contracts.V1;
using Kyc.API.Services.Workflow;

namespace Kyc.API.Services.Assessments;

/// <summary>What a producer found about one subject. The orchestrator decides what it may count for and records it.</summary>
public sealed record AssessmentDraft
{
    public required AssessmentType Type { get; init; }
    public required CheckOutcome Outcome { get; init; }
    public required string ReasonCode { get; init; }
    public required string Explanation { get; init; }
    public bool Mandatory { get; init; } = true;
    public string? RequirementKey { get; init; }
    public DocumentKind? DocumentKind { get; init; }
    public PageKey? PageKey { get; init; }
    public string? FieldKey { get; init; }
    public Guid? AttemptId { get; init; }
    public ReasonCategory? ReasonCategory { get; init; }
    public IReadOnlyList<Guid> Evidence { get; init; } = [];
    public AssessmentSource Source { get; init; } = AssessmentSource.BACKEND_RULES;
    public ProviderRef? Provider { get; init; }
    public string? MethodId { get; init; }
    public string? ConfigurationVersion { get; init; }
    public DateTimeOffset? ProcessedAt { get; init; }
    public PortraitInputs? Inputs { get; init; }
    /// <summary>The readings whose values a comparison between documents was made from.</summary>
    public IReadOnlyList<Guid>? Readings { get; init; }

    public string SubjectKey => AssessmentSubjects.Key(Type, RequirementKey, PageKey, FieldKey);
}

public static class AssessmentSubjects
{
    public const string RuleVersion = "assessment-rules/1";

    public static string Key(AssessmentType type, string? requirementKey = null, PageKey? page = null, string? fieldKey = null) =>
        $"{type}/{requirementKey}/{page}/{fieldKey}";

    /// <summary>A side name a workflow invented has no page key of its own.</summary>
    public static PageKey Page(string side) => Enum.TryParse<PageKey>(side, out var page) ? page : PageKey.SINGLE;

    /// <summary>The layers that belong to one page of one document, and the assurance layer each stands for.</summary>
    public static readonly IReadOnlyDictionary<AssuranceLayer, AssessmentType> PageLayers = new Dictionary<AssuranceLayer, AssessmentType>
    {
        [AssuranceLayer.CAPTURE_QUALITY] = AssessmentType.CAPTURE_QUALITY,
        [AssuranceLayer.OCR_EXTRACTION] = AssessmentType.OCR_EXTRACTION,
        [AssuranceLayer.STRUCTURE_SECURITY_FEATURES] = AssessmentType.DOCUMENT_STRUCTURE,
        [AssuranceLayer.CRYPTOGRAPHIC] = AssessmentType.DOCUMENT_CRYPTOGRAPHIC,
        [AssuranceLayer.ISSUER_OFFLINE] = AssessmentType.DOCUMENT_ISSUER,
        [AssuranceLayer.HUMAN_EXAMINATION] = AssessmentType.HUMAN_EXAMINATION,
    };

    /// <summary>A pass counts only from a method a person approved in the code. Every list is empty in the product.</summary>
    public static bool IsApproved(AssessmentType type, string? methodId, ApprovedVerificationModels models, ApprovedDocumentRoutes routes)
    {
        if (methodId is null) return false;
        return type switch
        {
            AssessmentType.PRESENTATION_ATTACK => models.Pad.Contains(methodId),
            AssessmentType.FACE_MATCH => models.FaceMatch.Contains(methodId),
            AssessmentType.ACTIVE_LIVENESS => models.Liveness.Contains(methodId),
            AssessmentType.INJECTION_REPLAY => models.Injection.Contains(methodId),
            AssessmentType.SPOKEN_RESPONSE => models.SpokenResponse.Contains(methodId),
            _ => routes.Ids.Contains(methodId),
        };
    }
}

/// <summary>One source of assessments. It reads the case, may call the processing service, and never writes.</summary>
public interface IAssessmentProducer
{
    Task<IReadOnlyList<AssessmentDraft>> ProduceAsync(CaseFacts facts, string correlationId, CancellationToken ct);
}
