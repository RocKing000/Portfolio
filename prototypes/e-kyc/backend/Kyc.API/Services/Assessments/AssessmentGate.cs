using Kyc.API.Contracts.V1;
using Kyc.API.Entities;
using Kyc.API.Services.Assurance;
using Kyc.API.Services.Workflow;

namespace Kyc.API.Services.Assessments;

/// <summary>
/// What the recorded assessments of a case say against approving it. It is a part of the automated approval gate, not a second
/// one. Fail-closed: a subject the case must have is blocked unless its current record is a pass from an approved method over
/// images the case still holds, or a "not applicable" the workflow permits.
/// </summary>
public static class AssessmentGate
{
    public const string Prefix = "ASSESSMENT_";

    /// <summary>The subjects a case must have, apart from the page layers (those go through the document routes).</summary>
    public static IReadOnlyList<(AssessmentType Type, string SubjectKey)> Required(CaseFacts facts)
    {
        var mandatory = facts.Documents.Where(d => d.Mandatory).ToList();
        var required = mandatory.Select(d => (AssessmentType.DOCUMENT_CLASSIFICATION,
            AssessmentSubjects.Key(AssessmentType.DOCUMENT_CLASSIFICATION, d.Key))).ToList();
        if (mandatory.Count >= 2) required.Add((AssessmentType.CROSS_DOCUMENT, AssessmentSubjects.Key(AssessmentType.CROSS_DOCUMENT)));
        if (facts.Selfie is null) return required;
        foreach (var type in new[]
            { AssessmentType.ACTIVE_LIVENESS, AssessmentType.SPOKEN_RESPONSE, AssessmentType.PRESENTATION_ATTACK, AssessmentType.INJECTION_REPLAY })
            required.Add((type, AssessmentSubjects.Key(type)));
        required.AddRange(facts.Documents.Where(d => d.Supplied).Select(d => (AssessmentType.FACE_MATCH,
            AssessmentSubjects.Key(AssessmentType.FACE_MATCH, d.Key))));
        return required;
    }

    public static bool IsStale(AssessmentRecord record, IReadOnlySet<string> heldEvidence) =>
        record.EvidenceRefs().Any(r => !heldEvidence.Contains(r));

    /// <summary>A minor version adds; a major version changes meaning, and a record of another major version is not read.</summary>
    private static bool SameMajor(string version) => version.Split('.')[0] == ContractInfo.Version.Split('.')[0];

    /// <summary>
    /// A record about a document or page must rest on that document's or page's own images (and, for a face match, the selfie).
    /// </summary>
    public static bool IsMismatched(AssessmentRecord record, CaseFacts facts)
    {
        if (record.RequirementKey is null) return false;
        var document = facts.Documents.FirstOrDefault(d => d.Key == record.RequirementKey);
        if (document is null) return true;
        if (facts.Snapshot is { IsRouted: true } && record.Outcome == CheckOutcome.PASSED && record.EvidenceRefs().Count == 0) return true;
        var allowed = document.Pages
            .Where(p => record.PageKey is null || AssessmentSubjects.Page(p.Key) == record.PageKey)
            .Select(p => p.Value.ToString()).ToHashSet();
        if (record.Type == AssessmentType.FACE_MATCH && facts.Selfie is { } selfie) allowed.Add(selfie.Id.ToString());
        return record.EvidenceRefs().Any(x => !allowed.Contains(x));
    }

    /// <summary>The checks of the person in front of the camera. Each pass speaks for one attempt and the selfie it kept.</summary>
    private static bool IsAttemptBound(AssessmentType type) => type is AssessmentType.ACTIVE_LIVENESS or AssessmentType.SPOKEN_RESPONSE
        or AssessmentType.PRESENTATION_ATTACK or AssessmentType.INJECTION_REPLAY;

    /// <summary>
    /// A pass rests on the selfie only if the current attempt is finished and that selfie is the one it kept. An attempt-bound
    /// record must also name that attempt; a face match depends on the selfie and the document, not on the challenge itself.
    /// </summary>
    private static bool IsOfCurrentAttempt(AssessmentRecord record, CaseFacts facts) =>
        facts.Liveness is { } attempt && facts.Selfie is { } selfie && attempt.EvidenceId == selfie.Id
        && (facts.Session is null || record.KycSessionId == facts.Session.Id) && record.EvidenceRefs().Contains(selfie.Id.ToString())
        && (!IsAttemptBound(record.Type) || record.AttemptId == attempt.Id)
        // AD-3: without a sentence issued there is nothing the response could correspond to.
        && (record.Type != AssessmentType.SPOKEN_RESPONSE || attempt.SpokenSentence is { Length: > 0 });

    /// <summary>A pass that names no evidence, or belongs to another attempt, is bound to nothing this case holds.</summary>
    private static bool IsBound(AssessmentRecord record, CaseFacts facts) =>
        record.EvidenceRefs().Count > 0
        && (!(IsAttemptBound(record.Type) || record.Type == AssessmentType.FACE_MATCH) || IsOfCurrentAttempt(record, facts));

    /// <summary>
    /// A comparison between documents speaks for exactly the set it looked at: every page of every document the case holds now,
    /// read by the readings it holds now. "Nothing to compare" stands only while there is at most one document to hold.
    /// </summary>
    private static bool CoversTheCase(AssessmentRecord record, CaseFacts facts)
    {
        var supplied = facts.Documents.Where(d => d.Supplied).ToList();
        if (record.Outcome == CheckOutcome.NOT_APPLICABLE)
            return supplied.Count < 2 && facts.Documents.Count(d => d.Mandatory) < 2;
        if (record.Outcome != CheckOutcome.PASSED) return true; // it satisfies nothing in any case
        return supplied.All(d => d.Reading is not null)
            && supplied.SelectMany(d => d.Pages.Values).ToHashSet().SetEquals(record.EvidenceRefs().Select(Guid.Parse))
            && supplied.Select(d => d.Reading!.Id).ToHashSet().SetEquals(record.ReadingRefs());
    }

    /// <summary>
    /// The record describes an attempt, selfie, page or reading the case has moved on from. It is history: shown as such, and
    /// never as the state of the current attempt. Whether it satisfies anything is <see cref="Problem"/>'s question.
    /// </summary>
    public static bool IsSuperseded(AssessmentRecord record, CaseFacts facts)
    {
        if (IsStale(record, facts.HeldEvidence)) return true;
        if (record.Outcome == CheckOutcome.PASSED && !IsBound(record, facts)) return true;
        if (facts.Newest is { } newest)
        {
            if (IsAttemptBound(record.Type) && record.AttemptId is { } made && made != newest.Id) return true;
            if (record.Type == AssessmentType.FACE_MATCH && facts.Selfie is { } selfie && facts.Liveness?.EvidenceId != selfie.Id) return true;
        }
        if (record.Type != AssessmentType.CROSS_DOCUMENT) return false;
        if (record.Outcome is CheckOutcome.PASSED or CheckOutcome.NOT_APPLICABLE) return !CoversTheCase(record, facts);
        var held = facts.Documents.Where(d => d.Reading is not null).Select(d => d.Reading!.Id).ToHashSet();
        return record.ReadingRefs().Any(r => !held.Contains(r));
    }

    /// <summary>Why one recorded assessment does not satisfy its check; null when it does.</summary>
    public static string? Problem(AssessmentRecord record, CaseFacts facts, ApprovedVerificationModels models, ApprovedDocumentRoutes routes)
    {
        if (!SameMajor(record.ContractVersion)) return "CONTRACT_MISMATCH";
        if (IsStale(record, facts.HeldEvidence)) return "STALE";
        if (IsMismatched(record, facts)) return "MISMATCHED";
        if (record.Outcome == CheckOutcome.PASSED && !IsBound(record, facts)) return "MISMATCHED";
        if (record.Type == AssessmentType.CROSS_DOCUMENT && !CoversTheCase(record, facts)) return "MISMATCHED";
        if (record.Provider() is { Simulated: true }) return "SIMULATED";
        return record.Outcome switch
        {
            CheckOutcome.PASSED => record.Provider() is null || !AssessmentSubjects.IsApproved(record.Type, record.MethodId, models, routes)
                ? "NOT_APPROVED" : null,
            // Only where the workflow itself permits it: nothing to compare, or a document with no portrait.
            CheckOutcome.NOT_APPLICABLE => record.Type is AssessmentType.CROSS_DOCUMENT or AssessmentType.FACE_MATCH
                || AssessmentSubjects.PageLayers.Values.Contains(record.Type) ? null : "UNSUPPORTED",
            var other => other.ToString(),
        };
    }

    public static IReadOnlyList<string> Blockers(CaseFacts facts, IReadOnlyDictionary<string, AssessmentRecord> current,
        ApprovedVerificationModels models, ApprovedDocumentRoutes routes)
    {
        var held = facts.HeldEvidence;
        var blockers = new List<string>();
        foreach (var (type, key) in Required(facts))
        {
            if (!current.TryGetValue(key, out var record)) blockers.Add(Prefix + type + "_MISSING");
            else if (Problem(record, facts, models, routes) is { } problem) blockers.Add($"{Prefix}{type}_{problem}");
        }
        // A failed or simulated assessment counts against the case even where the check is not a mandatory one.
        blockers.AddRange(current.Values.Where(r => !IsStale(r, held) && r.Outcome is CheckOutcome.FAILED or CheckOutcome.SIMULATED)
            .Select(r => $"{Prefix}{r.Type}_{r.Outcome}"));
        return blockers.Distinct().ToList();
    }

    /// <summary>The recorded page layers, judged by the document routes exactly as the aggregation defines them.</summary>
    public static IReadOnlyList<DocumentAssessment> Documents(CaseFacts facts, IReadOnlyDictionary<string, AssessmentRecord> current,
        ApprovedDocumentRoutes routes)
    {
        var held = facts.HeldEvidence;
        var results = new List<DocumentAssessment>();
        foreach (var document in facts.Documents.Where(d => d.Mandatory))
        {
            if (document.Kind is not { } kind) continue;
            var route = AssuranceRoutes.For(kind);
            var pages = current.Values
                .Where(r => r.RequirementKey == document.Key && r.PageKey != null && r.DocumentKind == kind && !IsStale(r, held)
                    && (r.Outcome != CheckOutcome.PASSED || (IsBound(r, facts) && !IsMismatched(r, facts))))
                .Select(r => ToPage(route, r)).OfType<PageAssessment>().ToList();
            var recorded = pages.Select(p => p.PageKey).ToHashSet();
            // A page with no record at all is left out, so that it is reported as missing rather than as assessed.
            results.AddRange(AuthenticityAggregator.ForGate(document.Key, kind, pages, routes).Where(a =>
                Enum.TryParse<PageKey>(a.SideKey, out var page) && recorded.Contains(page)));
        }
        return results;
    }

    private static PageAssessment? ToPage(AssuranceRoute route, AssessmentRecord r)
    {
        var layer = AssessmentSubjects.PageLayers.Where(p => p.Value == r.Type).Select(p => (AssuranceLayer?)p.Key).FirstOrDefault();
        if (layer is null) return null;
        var method = (r.MethodId ?? "").Split('@');
        return new()
        {
            RequirementKey = r.RequirementKey!, DocumentKind = route.DocumentKind, PageKey = r.PageKey!.Value,
            RouteId = method[0], RouteVersion = method.Length > 1 ? method[1] : "", Layer = layer.Value, Outcome = r.Outcome,
            ReasonCategory = r.ReasonCategory, Explanation = r.Explanation, EvidenceRefs = r.EvidenceRefs(), ProviderRef = r.Provider(),
        };
    }

    /// <summary>Plain words for every code this part of the gate can raise.</summary>
    public static IEnumerable<(string Code, CheckOutcome Outcome, string Explanation)> Glossary()
    {
        foreach (var type in Enum.GetValues<AssessmentType>())
        {
            var name = Name(type);
            yield return ($"{Prefix}{type}_MISSING", CheckOutcome.UNAVAILABLE, $"{name}: no assessment is recorded.");
            yield return ($"{Prefix}{type}_STALE", CheckOutcome.INCONCLUSIVE, $"{name}: the assessment belongs to images the case no longer holds.");
            yield return ($"{Prefix}{type}_CONTRACT_MISMATCH", CheckOutcome.INCONCLUSIVE, $"{name}: the record was written under an incompatible contract.");
            yield return ($"{Prefix}{type}_MISMATCHED", CheckOutcome.INCONCLUSIVE, $"{name}: the assessment does not belong to the images or the attempt the case holds now.");
            yield return ($"{Prefix}{type}_FAILED", CheckOutcome.FAILED, $"{name}: the assessment failed.");
            yield return ($"{Prefix}{type}_INCONCLUSIVE", CheckOutcome.INCONCLUSIVE, $"{name}: the assessment could not establish an outcome.");
            yield return ($"{Prefix}{type}_UNAVAILABLE", CheckOutcome.UNAVAILABLE, $"{name}: the assessment could not be performed.");
            yield return ($"{Prefix}{type}_UNSUPPORTED", CheckOutcome.UNSUPPORTED, $"{name}: the product cannot perform this assessment.");
            yield return ($"{Prefix}{type}_SIMULATED", CheckOutcome.SIMULATED, $"{name}: the result was simulated and proves nothing.");
            yield return ($"{Prefix}{type}_NOT_APPROVED", CheckOutcome.UNSUPPORTED, $"{name}: the method that reported a pass is not approved.");
        }
    }

    public static string Name(AssessmentType type) => type switch
    {
        AssessmentType.CAPTURE_QUALITY => "Capture quality",
        AssessmentType.DOCUMENT_CLASSIFICATION => "Document type",
        AssessmentType.OCR_EXTRACTION => "Text reading",
        AssessmentType.DOCUMENT_STRUCTURE => "Layout and security features",
        AssessmentType.DOCUMENT_CRYPTOGRAPHIC => "Cryptographic verification",
        AssessmentType.DOCUMENT_ISSUER => "Issuer verification",
        AssessmentType.HUMAN_EXAMINATION => "Human examination",
        AssessmentType.CROSS_DOCUMENT => "Agreement between documents",
        AssessmentType.ACTIVE_LIVENESS => "Head-movement challenge",
        AssessmentType.PRESENTATION_ATTACK => "Presentation-attack detection",
        AssessmentType.INJECTION_REPLAY => "Replay and injection signals",
        AssessmentType.SPOKEN_RESPONSE => "Sentence read aloud",
        AssessmentType.AUDIO_VIDEO_SYNC => "Sound and picture agreement",
        AssessmentType.PORTRAIT_EXTRACTION => "Document photograph",
        _ => "Face match",
    };
}
