using System.Text.RegularExpressions;
using Kyc.API.Contracts.V1;
using Kyc.API.DTOs.Processing;
using Kyc.API.Interfaces;

namespace Kyc.API.Services.Assessments;

/// <summary>
/// Asks the processing service whether the documents of one case agree with each other. Only outcomes and reason codes are kept:
/// the values stay with the reading they came from, and the explanation is written here so that none can travel into the record.
/// Agreement is consistency only and never shows that a document is genuine.
/// </summary>
public sealed partial class CrossDocumentAssessmentProducer(IProcessingClient processing, ILogger<CrossDocumentAssessmentProducer> logger)
    : IAssessmentProducer
{
    public const string RouteId = "cross-document-field-consistency", RouteVersion = "1", MethodId = RouteId + "@" + RouteVersion;
    /// <summary>
    /// The versioned comparison matrix (decision D17). Every compared field is material: no tolerance has been approved, so a
    /// contradiction in any of them needs a person, who may accept a minor difference only with a written rationale.
    /// </summary>
    public const string MatrixVersion = "cross-document-matrix/1";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private const int Attempts = 2;

    /// <summary>The fields that say who the holder is. Nothing else is sent: no identification numbers.</summary>
    public static readonly IReadOnlyDictionary<string, string> Compared = new Dictionary<string, string>
    {
        ["person.full_name"] = "name", ["person.date_of_birth"] = "date of birth", ["person.year_of_birth"] = "year of birth",
        ["person.gender"] = "gender", ["person.relative_name"] = "parent or guardian name", ["person.address"] = "address",
    };

    public async Task<IReadOnlyList<AssessmentDraft>> ProduceAsync(CaseFacts facts, string correlationId, CancellationToken ct)
    {
        var supplied = facts.Documents.Where(d => d.Supplied).ToList();
        // Comparing is mandatory when the workflow asks for two or more documents.
        var mandatory = facts.Documents.Count(d => d.Mandatory) >= 2;
        if (supplied.Count < 2 && !mandatory)
            return [Overall(CheckOutcome.NOT_APPLICABLE, "ONE_DOCUMENT", "There is one document, so there is nothing to compare it with.", false, [])];

        var read = supplied.Where(d => d.Reading is not null).ToList();
        var evidence = read.SelectMany(d => d.Pages.Values).Order().ToList();
        if (read.Count < 2)
            return [Overall(CheckOutcome.UNAVAILABLE, "TOO_FEW_DOCUMENTS_READ", "Fewer than two documents were read, so they could not be compared.",
                mandatory, evidence)];

        var request = new CrossCheckRequest(correlationId, read.Select(d => new CrossCheckDocument(d.Key, d.Reading!.DocumentType ?? "UNKNOWN",
            d.Reading.IsMock, d.Reading.Fields.Where(f => f.CanonicalKey is { } k && Compared.ContainsKey(k))
                .OrderBy(f => f.SortOrder)
                .Select(f => new CrossCheckField(f.FieldName, f.DisplayValue,
                    f.DisplayValue is null ? "UNAVAILABLE" : f.FieldStatus ?? "AMBIGUOUS"))
                .ToList())).ToList());

        CrossCheckResponse response;
        try { response = await CallAsync(request, ct); }
        catch (ProcessingUnavailableException)
        {
            return [Overall(CheckOutcome.UNAVAILABLE, "SERVICE_UNAVAILABLE", "The comparison service could not answer.", mandatory, evidence,
                ReasonCategory.SERVICE_FAILURE)];
        }
        catch (ProcessingRejectedException)
        {
            return [Overall(CheckOutcome.INCONCLUSIVE, "REQUEST_REFUSED", "The comparison service refused the values it was given.", mandatory,
                evidence, ReasonCategory.SERVICE_FAILURE)];
        }

        if (!Valid(response, read.Select(d => d.Key).ToHashSet(), out var outcome, out var fields))
        {
            logger.LogError("A cross-document answer did not match the request ({CorrelationId})", correlationId);
            return [Overall(CheckOutcome.INCONCLUSIVE, "INVALID_RESPONSE", "The comparison service gave an answer that cannot be used.",
                mandatory, evidence, ReasonCategory.SERVICE_FAILURE)];
        }
        // A simulated input or service makes the whole answer simulated, whatever it says.
        var simulated = response.IsMock || read.Any(d => d.Reading!.IsMock);
        var provider = new ProviderRef { Provider = response.Provider, Version = response.RouteVersion, Simulated = simulated };
        if (simulated) outcome = CheckOutcome.SIMULATED;

        var drafts = new List<AssessmentDraft>
        {
            Overall(outcome, $"DOCUMENTS_{outcome}", outcome switch
            {
                CheckOutcome.PASSED => "Name and date of birth agree across the documents. Agreement does not show that a document is genuine.",
                CheckOutcome.FAILED => "The documents contradict each other. A person should examine the values.",
                CheckOutcome.SIMULATED => "At least one input was simulated, so the comparison counts for nothing.",
                CheckOutcome.UNSUPPORTED => "A document type cannot be compared.",
                _ => "Agreement between the documents could not be established.",
            }, mandatory, evidence, outcome == CheckOutcome.FAILED ? ReasonCategory.DATA_CONFLICT : null) with
            {
                Provider = provider, Source = AssessmentSource.PROCESSING_SERVICE,
                Readings = read.Select(d => d.Reading!.Id).Order().ToList(),
            },
        };
        foreach (var (field, fieldOutcome) in fields)
        {
            var label = Compared[field.CanonicalKey];
            var documents = read.Where(d => field.ComparedDocumentRefs.Contains(d.Key)).ToList();
            var compared = documents.SelectMany(d => d.Pages.Values).Order().ToList();
            drafts.Add(new AssessmentDraft
            {
                Type = AssessmentType.CROSS_DOCUMENT, FieldKey = field.CanonicalKey, Mandatory = false,
                Outcome = simulated ? CheckOutcome.SIMULATED : fieldOutcome,
                ReasonCode = field.Reasons.FirstOrDefault(r => Code().IsMatch(r)) ?? "NO_REASON_GIVEN",
                Explanation = $"{char.ToUpperInvariant(label[0])}{label[1..]}: {Say(fieldOutcome)} " +
                    (field.ComparedDocumentRefs.Count > 0 ? $"Compared: {string.Join(", ", field.ComparedDocumentRefs)}." : "Nothing could be compared."),
                ReasonCategory = fieldOutcome == CheckOutcome.FAILED ? ReasonCategory.DATA_CONFLICT : null,
                Evidence = compared, Source = AssessmentSource.PROCESSING_SERVICE, Provider = provider, MethodId = MethodId,
                ConfigurationVersion = MatrixVersion, Readings = documents.Select(d => d.Reading!.Id).Order().ToList(),
            });
        }
        return drafts;
    }

    private static string Say(CheckOutcome o) => o switch
    {
        CheckOutcome.PASSED => "the documents agree.",
        CheckOutcome.FAILED => "the documents contradict each other.",
        _ => "agreement could not be established.",
    };

    private static AssessmentDraft Overall(CheckOutcome outcome, string code, string explanation, bool mandatory, IReadOnlyList<Guid> evidence,
        ReasonCategory? category = null) => new()
        {
            Type = AssessmentType.CROSS_DOCUMENT, Outcome = outcome, ReasonCode = code, Explanation = explanation, Mandatory = mandatory,
            Evidence = evidence, ReasonCategory = category, MethodId = MethodId, ConfigurationVersion = MatrixVersion,
        };

    /// <summary>One retry when the service cannot be reached; a slow answer counts as not reached.</summary>
    private async Task<CrossCheckResponse> CallAsync(CrossCheckRequest request, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(Timeout);
                return await processing.CrossCheckDocumentsAsync(request, budget.Token);
            }
            catch (Exception ex) when (ex is ProcessingUnavailableException or OperationCanceledException or HttpRequestException
                                       && !ct.IsCancellationRequested)
            {
                if (attempt >= Attempts) throw new ProcessingUnavailableException("The comparison service is unavailable.", ex);
            }
        }
    }

    private static bool Valid(CrossCheckResponse r, HashSet<string> sent, out CheckOutcome outcome,
        out List<(CrossCheckFieldResult Field, CheckOutcome Outcome)> fields)
    {
        fields = [];
        if (!TryOutcome(r.Outcome, out outcome) || r.Layer != nameof(AssuranceLayer.CROSS_DOCUMENT)
            || r.RouteId != RouteId || r.RouteVersion != RouteVersion) return false;
        foreach (var field in r.Fields)
        {
            if (!TryOutcome(field.Outcome, out var o) || !Compared.ContainsKey(field.CanonicalKey)
                || field.ComparedDocumentRefs.Concat(field.UncomparedDocumentRefs).Any(x => !sent.Contains(x))
                || fields.Any(f => f.Field.CanonicalKey == field.CanonicalKey)) return false;
            fields.Add((field, o));
        }
        // An overall pass over a field that did not pass for a required value is not an answer this product accepts.
        return outcome != CheckOutcome.PASSED || fields.All(f => f.Outcome != CheckOutcome.FAILED);
    }

    /// <summary>Exact names only: a number or another spelling is not an outcome.</summary>
    private static bool TryOutcome(string? name, out CheckOutcome outcome)
    {
        outcome = CheckOutcome.UNAVAILABLE;
        return name is not null && Enum.GetNames<CheckOutcome>().Contains(name) && Enum.TryParse(name, out outcome);
    }

    [GeneratedRegex("^[A-Z][A-Z_]{1,60}$")]
    private static partial Regex Code();
}
