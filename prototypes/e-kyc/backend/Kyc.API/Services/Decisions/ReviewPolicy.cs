using System.Globalization;
using System.Text.RegularExpressions;
using Kyc.API.Contracts.V1;
using Kyc.API.Models;
using Kyc.API.Services.Assessments;
using Kyc.API.Services.Validation;
using Kyc.API.Services.Workflow;

namespace Kyc.API.Services.Decisions;

/// <summary>
/// The rules a staff decision must meet (decisions D4 and D7). Code, not configuration: there is no setting that relaxes them.
/// Role mapping: there is no separate reviewer role, so an Administrator is the reviewer; a KycOperator may only comment and
/// recommend. The second approval of an exception needs the IndependentApprover role, which Administrator does not imply
/// (<see cref="Auth.ApproverAuthority"/>).
/// </summary>
public static partial class ReviewPolicy
{
    public const string Version = "review-policy/3";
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

    public const string CaseValueError =
        "Do not write the holder's name, date of birth or address here. This text is kept after the case values are deleted.";

    /// <summary>
    /// Whether staff text repeats a value read from this case (decision D19). The text is append-only, so it is refused when
    /// it is written. A heuristic: it cannot recognise another spelling, a single lower-case name or a person it was not told of.
    /// </summary>
    public static bool RepeatsCaseValue(string text, IEnumerable<(string Field, string Value)> values)
    {
        var written = Tokens().Matches(text).Select(m => m.Value).ToList();
        var folded = string.Join(' ', written).ToUpperInvariant();
        foreach (var (field, value) in values)
        {
            var parts = Tokens().Matches(value).Select(m => m.Value).Where(w => w.Length >= 3).Select(w => w.ToUpperInvariant())
                .Distinct().ToList();
            if (field.Contains("name", StringComparison.OrdinalIgnoreCase))
            {
                var hits = written.Where(w => parts.Contains(w.ToUpperInvariant())).ToList();
                if (hits.Any(w => char.IsUpper(w[0])) || hits.Select(w => w.ToUpperInvariant()).Distinct().Count() >= 2) return true;
            }
            else if (field.Contains("address", StringComparison.OrdinalIgnoreCase))
            {
                var words = Tokens().Matches(value).Select(m => m.Value.ToUpperInvariant()).ToList();
                if (words.Zip(words.Skip(1), (a, b) => $" {a} {b} ").Any($" {folded} ".Contains)) return true;
                if (words.Any(w => w.Length == 6 && w.All(char.IsDigit) && $" {folded} ".Contains($" {w} "))) return true;
            }
            else if (field.Contains("birth", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Length >= 8 && text.Contains(value, StringComparison.OrdinalIgnoreCase)) return true;
                if (DateOnly.TryParseExact(value, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    && DateFormats.Any(f => text.Contains(date.ToString(f, CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
        }
        return false;
    }

    [GeneratedRegex(@"[\p{L}\p{Nd}]+")]
    private static partial Regex Tokens();

    private static readonly string[] DateFormats = ["yyyy-MM-dd", "dd/MM/yyyy", "dd-MM-yyyy", "dd.MM.yyyy", "d MMM yyyy", "d MMMM yyyy"];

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
        new(DetailValidation.FieldPrefix + DetailOutcome.INVALID, CheckOutcome.FAILED, "A required detail read from the document is not valid."),
        new(DetailValidation.FieldPrefix + DetailOutcome.MISSING, CheckOutcome.INCONCLUSIVE, "A required detail was not read from the document."),
        new(DetailValidation.FieldPrefix + DetailOutcome.UNCERTAIN, CheckOutcome.INCONCLUSIVE, "A required detail could not be established, or has no defined rule."),
        new(DetailValidation.CheckPrefix + DetailOutcome.INVALID, CheckOutcome.FAILED, "Details of the document contradict each other or fail a check."),
        new(DetailValidation.CheckPrefix + DetailOutcome.MISSING, CheckOutcome.INCONCLUSIVE, "A check between details could not be made because a value is missing."),
        new(DetailValidation.CheckPrefix + DetailOutcome.UNCERTAIN, CheckOutcome.INCONCLUSIVE, "A check between details could not be established."),
        new(DetailValidation.RulesetUnavailable, CheckOutcome.UNSUPPORTED, "No rules exist to validate the details of this document."),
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
    .Concat(AssessmentGate.Glossary().Select(a => new GateBlocker(a.Code, a.Outcome, a.Explanation)))
    .ToDictionary(b => b.Code);

    /// <summary>A code added to the gate without a text here still blocks and is shown by its name.</summary>
    public static GateBlocker Describe(string code) =>
        Known.GetValueOrDefault(code) ?? new GateBlocker(code, CheckOutcome.INCONCLUSIVE, $"A mandatory check has not passed ({code}).");

    public static IReadOnlyDictionary<string, string> Glossary { get; } = Known.ToDictionary(k => k.Key, k => k.Value.Explanation);
}
