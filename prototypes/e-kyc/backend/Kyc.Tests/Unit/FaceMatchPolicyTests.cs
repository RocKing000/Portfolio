using Kyc.API.Configuration;
using Kyc.API.DTOs.Processing;
using Kyc.API.Services.FaceMatch;

namespace Kyc.Tests.Unit;

public class FaceMatchPolicyTests
{
    private static PortraitObservation Page(int i, bool found = true, params string[] issues) =>
        new(i, true, true, 0, 1250, 880, found ? 1 : 0, found ? 1 : 0, found, found ? 0.9 : null, found ? 190 : null, found ? 0.28 : null, 100, 120, 0, 0, [.. issues]);

    private static FaceMatchAssessResponse Resp(double? similarity = 0.9, bool embedder = true, string model = "m", int faces = 1, string? selfieIssue = null,
        bool selfie = true, params PortraitObservation[] pages) =>
        new()
        {
            Status = "SUCCESS", Provider = "yunet", SchemaVersion = "face-match-observation/1.0",
            Embedder = embedder ? new(true, null, model, "1") : new(false, "MODEL_NOT_INSTALLED", null, null),
            Pages = pages.Length == 0 ? [Page(0)] : [.. pages],
            Selfie = selfie ? new(0, faces, 0.9, 0.2, 0, 0, 0, 0, 120, 0, 80, selfieIssue is null ? [] : [selfieIssue], null) : null,
            Similarity = similarity,
        };

    private static FaceMatchOptions Opts(string? model = "m", double? threshold = 0.4, string? evaluation = "EVAL-TEST-ONLY") =>
        new() { ApprovedModelId = model, CalibratedThreshold = threshold, ThresholdEvaluationId = evaluation };

    [Theory]
    [InlineData(0.4, ComparisonOutcome.PASSED)]
    [InlineData(0.99, ComparisonOutcome.PASSED)]
    [InlineData(0.3999, ComparisonOutcome.BELOW_THRESHOLD)]
    [InlineData(-1, ComparisonOutcome.BELOW_THRESHOLD)]
    public void The_minimum_itself_passes(double similarity, ComparisonOutcome expected)
    {
        var d = FaceMatchPolicy.Compare(Resp(similarity), Opts());
        Assert.Equal(expected, d.Outcome);
        Assert.Equal(similarity, d.Score);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(1.0001)]
    [InlineData(-1.0001)]
    public void A_missing_or_impossible_score_is_never_a_pass(double? similarity)
    {
        var d = FaceMatchPolicy.Compare(Resp(similarity), Opts());
        Assert.Equal((ComparisonOutcome.UNAVAILABLE, "SCORE_UNAVAILABLE"), (d.Outcome, d.Reason));
        Assert.Null(d.Score);
    }

    [Fact]
    public void Every_gate_must_be_open_before_a_score_counts()
    {
        void Closed(ComparisonDecision d, string reason)
        {
            Assert.Equal((ComparisonOutcome.UNAVAILABLE, reason), (d.Outcome, d.Reason));
            Assert.Null(d.Score);
        }
        Closed(FaceMatchPolicy.Compare(Resp(embedder: false), Opts()), "MODEL_UNAVAILABLE");
        Closed(FaceMatchPolicy.Compare(Resp(), Opts(model: null)), "MODEL_NOT_APPROVED");
        Closed(FaceMatchPolicy.Compare(Resp(model: "other"), Opts()), "MODEL_NOT_APPROVED");
        Closed(FaceMatchPolicy.Compare(Resp(), Opts(threshold: null)), "THRESHOLD_NOT_CALIBRATED");
        Closed(FaceMatchPolicy.Compare(Resp(), Opts(evaluation: null)), "THRESHOLD_NOT_CALIBRATED");
        Closed(FaceMatchPolicy.Compare(Resp(), new FaceMatchOptions()), "MODEL_NOT_APPROVED");
    }

    [Theory]
    [InlineData(0, null, "FACE_NOT_FOUND")]
    [InlineData(2, null, "MULTIPLE_SELFIE_FACES")]
    [InlineData(1, "BLURRY", "SELFIE_QUALITY_LOW")]
    public void A_selfie_that_cannot_be_used_is_inconclusive_whatever_the_number_says(int faces, string? issue, string reason)
    {
        var d = FaceMatchPolicy.Compare(Resp(0.99, faces: faces, selfieIssue: issue), Opts());
        Assert.Equal((ComparisonOutcome.INCONCLUSIVE, reason), (d.Outcome, d.Reason));
        Assert.Null(d.Score);
        Assert.Equal(ComparisonOutcome.INCONCLUSIVE, FaceMatchPolicy.Compare(Resp(selfie: false), Opts()).Outcome);
    }

    [Fact]
    public void The_portrait_comes_from_the_page_that_has_one_and_its_absence_is_explicit()
    {
        var second = FaceMatchPolicy.Portrait(Resp(pages: [Page(0, false, "PORTRAIT_NOT_FOUND"), Page(1)]));
        Assert.Equal((PortraitStatus.FOUND, 1), (second.Status, second.PageIndex));
        Assert.Equal(PortraitStatus.NOT_FOUND, FaceMatchPolicy.Portrait(Resp(pages: [Page(0, false, "PORTRAIT_NOT_FOUND")])).Status);
        Assert.Equal(PortraitStatus.MULTIPLE_FACES, FaceMatchPolicy.Portrait(Resp(pages: [Page(0, false, "MULTIPLE_FACES")])).Status);
        Assert.Equal(PortraitStatus.POOR_QUALITY, FaceMatchPolicy.Portrait(Resp(pages: [Page(0, true, "BLURRY")])).Status);
    }

    [Theory]
    [InlineData(ComparisonOutcome.BELOW_THRESHOLD)]
    [InlineData(ComparisonOutcome.INCONCLUSIVE)]
    [InlineData(ComparisonOutcome.UNAVAILABLE)]
    [InlineData(ComparisonOutcome.NO_PORTRAIT)]
    public void One_comparison_that_did_not_pass_stops_the_case_from_matching(ComparisonOutcome other)
    {
        var outcome = FaceMatchPolicy.Combine([(ComparisonOutcome.PASSED, "AT_OR_ABOVE_THRESHOLD"), (other, "X"), (ComparisonOutcome.PASSED, "AT_OR_ABOVE_THRESHOLD")]);
        Assert.NotEqual(FaceMatchOutcome.MATCH, outcome);
    }

    [Fact]
    public void A_case_matches_only_when_there_is_something_to_match_and_all_of_it_passed()
    {
        Assert.Equal(FaceMatchOutcome.INCONCLUSIVE, FaceMatchPolicy.Combine([]));
        Assert.Equal(FaceMatchOutcome.INCONCLUSIVE, FaceMatchPolicy.Combine([(ComparisonOutcome.NOT_APPLICABLE, "PORTRAIT_NOT_FOUND")]));
        Assert.Equal(FaceMatchOutcome.MATCH, FaceMatchPolicy.Combine([(ComparisonOutcome.PASSED, "x"), (ComparisonOutcome.NOT_APPLICABLE, "y")]));
        Assert.Equal(FaceMatchOutcome.PORTRAIT_NOT_FOUND, FaceMatchPolicy.Combine([(ComparisonOutcome.PASSED, "x"), (ComparisonOutcome.NO_PORTRAIT, "y")]));
        Assert.Equal(FaceMatchOutcome.PROCESSING_ERROR, FaceMatchPolicy.Combine([(ComparisonOutcome.UNAVAILABLE, "SERVICE_UNAVAILABLE")]));
    }

    [Theory]
    [InlineData("MODEL_UNAVAILABLE")]
    [InlineData("MODEL_NOT_APPROVED")]
    [InlineData("THRESHOLD_NOT_CALIBRATED")]
    [InlineData("SCORE_UNAVAILABLE")]
    public void A_case_nothing_could_compare_is_unavailable(string reason)
    {
        var c = (ComparisonOutcome.UNAVAILABLE, reason);
        Assert.Equal(FaceMatchOutcome.UNAVAILABLE, FaceMatchPolicy.Combine([c, c]));
        Assert.Equal(FaceMatchOutcome.UNAVAILABLE, FaceMatchPolicy.Combine([c, (ComparisonOutcome.NO_PORTRAIT, "y")]));
        // One document's pass does not carry the other, and a result that was actually inconclusive stays so.
        Assert.Equal(FaceMatchOutcome.INCONCLUSIVE, FaceMatchPolicy.Combine([c, (ComparisonOutcome.PASSED, "x")]));
        Assert.Equal(FaceMatchOutcome.INCONCLUSIVE, FaceMatchPolicy.Combine([c, (ComparisonOutcome.INCONCLUSIVE, "z")]));
    }

    [Theory]
    [InlineData(0.4, null, false)]
    [InlineData(0.0, "E", false)]
    [InlineData(1.0, "E", false)]
    [InlineData(0.4, "E", true)]
    [InlineData(null, null, true)]
    public void A_threshold_needs_an_evaluation_record_and_a_sensible_value(double? threshold, string? evaluation, bool valid) =>
        Assert.Equal(valid, new FaceMatchOptionsValidator().Validate(null, Opts(threshold: threshold, evaluation: evaluation)).Succeeded);
}
