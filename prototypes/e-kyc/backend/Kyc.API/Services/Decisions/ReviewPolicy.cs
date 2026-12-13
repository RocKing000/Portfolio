using System.Text.RegularExpressions;
using Kyc.API.Contracts.V1;
using Kyc.API.Models;
using Kyc.API.Services.Workflow;

namespace Kyc.API.Services.Decisions;

/// <summary>
/// The rules a staff decision must meet (decisions D4 and D7). Code, not configuration: there is no setting that relaxes them.
/// Role mapping: there is no separate reviewer role, so an Administrator is the reviewer (and can be the second approver of
/// another Administrator's request); a KycOperator may only comment and recommend.
/// </summary>
public static partial class ReviewPolicy
{
    public const string Version = "review-policy/1";
    public const int MaxEvidenceRefs = 50;

    /// <summary>A rationale for a recommendation or a decision.</summary>
    public const int DecisionChars = 20, DecisionWords = 4;
    /// <summary>The explanation of a departure from the failed or unavailable checks.</summary>
    public const int ExceptionChars = 40, ExceptionWords = 6;

    public static bool IsOperatorAction(ReviewAction a) =>
        a is ReviewAction.COMMENT or ReviewAction.RECOMMEND_APPROVAL or ReviewAction.RECOMMEND_REJECTION;

    public static string? RationaleError(ReviewAction action, string text)
    {
        if (ContainsIdentifier(text))
            return "Do not write identification numbers here. This text is kept after the images are deleted.";
        var (chars, words) = action switch
        {
            // A note, and the applicant-facing request, decide nothing.
            ReviewAction.COMMENT or ReviewAction.REQUEST_INFO => (3, 1),
            ReviewAction.REQUEST_EXCEPTION => (ExceptionChars, ExceptionWords),
            _ => (DecisionChars, DecisionWords),
        };
        if (chars == 3) return text.Length >= chars ? null : "A reviewer comment of at least 3 characters is required.";
        var distinct = Words().Matches(text).Select(m => m.Value.ToUpperInvariant()).Distinct().Count();
        return text.Length >= chars && distinct >= words ? null
            : $"Explain what you examined and why: at least {chars} characters and {words} different words.";
    }

    /// <summary>Shapes of Indian identity numbers. A backstop for staff text; it cannot recognise names or addresses.</summary>
    public static bool ContainsIdentifier(string text) => Identifier().IsMatch(text);

    [GeneratedRegex(@"\b(\d{4}[ -]?\d{4}[ -]?\d{4}|[A-Z]{5}\d{4}[A-Z]|[A-Z]\d{7}|[A-Z]{3}\d{7}|[A-Z]{2}[ -]?\d{2}[ -]?\d{11})\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex Identifier();

    [GeneratedRegex(@"\p{L}{2,}")]
    private static partial Regex Words();
}

/// <summary>What one approval-gate blocker means, in plain words, and which outcome it records. Never PASSED.</summary>
public sealed record GateBlocker(string Code, CheckOutcome Outcome, string Explanation);

public static class GateBlockers
{
    private static readonly IReadOnlyDictionary<string, GateBlocker> Known = new GateBlocker[]
    {
        new(AutomatedApprovalGate.Simulated, CheckOutcome.SIMULATED, "At least one check was SIMULATED. A simulated result proves nothing."),
        new(AutomatedApprovalGate.NotPassed, CheckOutcome.INCONCLUSIVE, "At least one check did not pass: it failed, was skipped or could not decide."),
        new(AutomatedApprovalGate.NoDocumentReading, CheckOutcome.INCONCLUSIVE, "A mandatory document was not read and verified."),
        new(AutomatedApprovalGate.PageMissing, CheckOutcome.INCONCLUSIVE, "A mandatory page of a document is missing."),
        new(AutomatedApprovalGate.NoSelfie, CheckOutcome.UNAVAILABLE, "No selfie was captured."),
        new(AutomatedApprovalGate.NoPad, CheckOutcome.UNAVAILABLE, "Presentation-attack detection has not passed: it is not established that a live person was present."),
        new(AutomatedApprovalGate.NoFaceMatch, CheckOutcome.UNAVAILABLE, "Face matching has not passed: the selfie is not confirmed to match the document photograph."),
        new(DocumentAssurance.NoApprovedRoute, CheckOutcome.UNSUPPORTED, "No approved method exists to check that the document is authentic."),
        new(DocumentAssurance.NoMandatoryDocuments, CheckOutcome.UNSUPPORTED, "This workflow defines no mandatory document, so nothing can be shown to have passed."),
        new(DocumentAssurance.AssessmentMissing, CheckOutcome.UNAVAILABLE, "A mandatory page has no authenticity assessment."),
        new(DocumentAssurance.RouteNotApproved, CheckOutcome.UNSUPPORTED, "A page was assessed by a method that is not approved."),
    }.Concat(Enum.GetValues<AssessmentStatus>().Where(s => s != AssessmentStatus.PASS).Select(s => new GateBlocker(
        DocumentAssurance.AssessmentPrefix + s,
        s switch
        {
            AssessmentStatus.FAIL => CheckOutcome.FAILED,
            AssessmentStatus.UNAVAILABLE => CheckOutcome.UNAVAILABLE,
            AssessmentStatus.UNSUPPORTED => CheckOutcome.UNSUPPORTED,
            AssessmentStatus.SIMULATED => CheckOutcome.SIMULATED,
            _ => CheckOutcome.INCONCLUSIVE,
        },
        $"A document authenticity assessment reported {s}.")))
    .ToDictionary(b => b.Code);

    /// <summary>A code added to the gate without a text here still blocks and is shown by its name.</summary>
    public static GateBlocker Describe(string code) =>
        Known.GetValueOrDefault(code) ?? new GateBlocker(code, CheckOutcome.INCONCLUSIVE, $"A mandatory check has not passed ({code}).");

    public static IReadOnlyDictionary<string, string> Glossary { get; } = Known.ToDictionary(k => k.Key, k => k.Value.Explanation);
}
