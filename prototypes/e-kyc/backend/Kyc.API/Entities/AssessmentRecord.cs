using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Kyc.API.Contracts.V1;

namespace Kyc.API.Entities;

/// <summary>
/// One assessment of one subject of a case, stored in the shape of the <see cref="AssessmentResult"/> contract. Append-only: a
/// changed result is a new revision of the same subject and the earlier one stays (the DbContext and a database trigger refuse
/// updates and deletes). It holds codes, ids and constant explanations, never applicant data, identifier values, images or
/// scores, so it outlives the deletion of raw evidence.
/// </summary>
public class AssessmentRecord
{
    public long Id { get; set; }
    public Guid AssessmentId { get; set; }
    public Guid KycSessionId { get; set; }
    public KycSession KycSession { get; set; } = null!;
    public AssessmentType Type { get; set; }
    /// <summary>The contract version this record was written under, not the one of the code reading it.</summary>
    [MaxLength(32)] public string ContractVersion { get; set; } = ContractInfo.Version;
    /// <summary>What was assessed: type, requirement, page and compared field.</summary>
    [MaxLength(200)] public required string SubjectKey { get; set; }
    public int Revision { get; set; }
    [MaxLength(64)] public string? RequirementKey { get; set; }
    public DocumentKind? DocumentKind { get; set; }
    public PageKey? PageKey { get; set; }
    public Guid? AttemptId { get; set; }
    [MaxLength(64)] public string? FieldKey { get; set; }
    public bool Mandatory { get; set; }
    public CheckOutcome Outcome { get; set; }
    public ReasonCategory? ReasonCategory { get; set; }
    [MaxLength(96)] public required string ReasonCode { get; set; }
    [MaxLength(1000)] public required string Explanation { get; set; }
    public required string EvidenceRefsJson { get; set; }
    public AssessmentSource Source { get; set; }
    [MaxLength(512)] public string? ProviderRefJson { get; set; }
    /// <summary>What an approval would have to name for a pass from this method to count.</summary>
    [MaxLength(128)] public string? MethodId { get; set; }
    [MaxLength(64)] public required string RuleVersion { get; set; }
    [MaxLength(32)] public required string PolicyVersion { get; set; }
    [MaxLength(64)] public string? ConfigurationVersion { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }
    public DateTimeOffset AssessedAt { get; set; }
    [MaxLength(96)] public string? CorrelationId { get; set; }
    /// <summary>
    /// For portrait and face assessments: which evidence was used for what. For a comparison between documents: the readings it
    /// was made from (<see cref="ComparisonInputs"/>). Ids and versions only.
    /// </summary>
    [MaxLength(1000)] public string? InputsJson { get; set; }
    /// <summary>Hash of what was found: an unchanged finding is not recorded twice.</summary>
    [MaxLength(64)] public required string IdempotencyKey { get; set; }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public IReadOnlyList<string> EvidenceRefs() => JsonSerializer.Deserialize<List<string>>(EvidenceRefsJson, Json) ?? [];

    public IReadOnlyList<Guid> ReadingRefs() => Type != AssessmentType.CROSS_DOCUMENT || InputsJson is null
        ? [] : JsonSerializer.Deserialize<ComparisonInputs>(InputsJson, Json)?.Readings ?? [];

    public ProviderRef? Provider() => ProviderRefJson is null ? null : JsonSerializer.Deserialize<ProviderRef>(ProviderRefJson, Json);

    public AssessmentResult ToContract() => new()
    {
        ContractVersion = ContractVersion, AssessmentId = AssessmentId.ToString(), CaseId = KycSessionId.ToString(),
        AssessmentType = Type, RequirementKey = RequirementKey, DocumentKind = DocumentKind, PageKey = PageKey,
        AttemptId = AttemptId?.ToString(), FieldKey = FieldKey, Mandatory = Mandatory, Outcome = Outcome,
        ReasonCategory = ReasonCategory, ReasonCode = ReasonCode, Explanation = Explanation, EvidenceRefs = EvidenceRefs(),
        Source = Source, ProviderRef = Provider(), MethodId = MethodId, RuleVersion = RuleVersion, PolicyVersion = PolicyVersion,
        ConfigurationVersion = ConfigurationVersion, ProcessedAt = ProcessedAt, AssessedAt = AssessedAt,
        CorrelationId = CorrelationId, IdempotencyKey = IdempotencyKey, Revision = Revision,
        PortraitInputs = InputsJson is null || Type == AssessmentType.CROSS_DOCUMENT ? null : JsonSerializer.Deserialize<PortraitInputs>(InputsJson, Json),
    };
}

/// <summary>What a comparison between documents was made from, beyond the images its evidence names.</summary>
public sealed record ComparisonInputs(IReadOnlyList<Guid> Readings);
