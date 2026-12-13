using Kyc.API.Configuration;
using Kyc.API.DTOs.Processing;
using Kyc.API.Services.Liveness;
using Xunit.Abstractions;

namespace Kyc.Tests.Unit;

/// <summary>
/// Synthetic evaluation of the ACTIVE CHALLENGE LOGIC only (<see cref="LivenessStreamMachine"/>): scripted pose and eye
/// measurements, no images. The false accept and false reject counts describe how the rules treat these scripts. They say
/// NOTHING about real people, cameras, detectors or presentation and injection attacks, and are not PAD evidence.
/// "Accepted" means the logic would take the selfie; with no approved PAD model that case still goes to a person.
/// To print the report: dotnet test --filter Ws5LivenessChallengeEvaluation --logger "console;verbosity=detailed"
/// </summary>
public class Ws5LivenessChallengeEvaluation(ITestOutputHelper output)
{
    private static readonly LivenessOptions O = new() { BlinkExperimental = true };

    private static LivenessFrameObservation Frame(double yaw = 0, double? eyes = 0.22, int faces = 1) =>
        new(0, faces, 0.9, 0.2, 0, 0, yaw, 0, 120, 0, 100, faces == 0 ? ["NO_FACE"] : faces > 1 ? ["MULTIPLE_FACES"] : [], null, eyes);

    private sealed record Sent(LivenessFrameObservation Frame, int AfterMs = 130);

    private static IEnumerable<Sent> Hold(LivenessFrameObservation f, int times, int everyMs = 130) =>
        Enumerable.Repeat(new Sent(f, everyMs), times);

    private static IEnumerable<Sent> Neutral => Hold(Frame(), 3);
    private static IEnumerable<Sent> Still => Hold(Frame(), 5);

    private static Sent[] Act(string action, int held = 2) => action == StreamActions.Blink
        ? [.. Hold(Frame(), 1), .. Hold(Frame(eyes: 0.04), held), .. Hold(Frame(), 1)]
        : [.. Hold(Frame(action == StreamActions.TurnLeft ? 0.4 : -0.4, null), held), .. Hold(Frame(), 2)];

    private static IEnumerable<Sent> Acts(IEnumerable<string> order, int held = 2) => order.SelectMany(a => Act(a, held));

    private static bool Accepted(string[] order, IEnumerable<Sent> script, int everyMsOverride = 0)
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var p = new StreamProgress { Actions = [.. order], StartedAt = now, StepStartedAt = now };
        foreach (var s in script)
        {
            now += TimeSpan.FromMilliseconds(everyMsOverride > 0 ? everyMsOverride : s.AfterMs);
            var step = LivenessStreamMachine.Advance(p, s.Frame, true, now, O);
            if (step.Capture) return true;
            if (step.Failure is not null) return false;
        }
        return false;
    }

    private sealed record Scenario(string Name, bool ShouldAccept, Func<string[], IEnumerable<Sent>> Script, int EveryMs = 0);

    private static readonly Scenario[] Scenarios =
    [
        new("correct actions", true, o => [.. Neutral, .. Acts(o), .. Still]),
        new("correct, eight seconds to react to each instruction", true,
            o => [.. Neutral, .. o.SelectMany(a => Hold(Frame(), 8, 1000).Concat(Act(a))), .. Still]),
        new("correct, one wrong turn first", true,
            o => [.. Neutral, .. Act(o[0] == StreamActions.TurnLeft ? StreamActions.TurnRight : StreamActions.TurnLeft), .. Acts(o), .. Still]),
        new("correct, face briefly lost", true, o => [.. Neutral, .. Act(o[0]), .. Hold(Frame(faces: 0), 3), .. Acts(o.Skip(1)), .. Still]),
        new("wrong order", false, o => [.. Neutral, .. Acts(o.Reverse()), .. Still]),
        new("too fast: each action shown in a single frame", false, o => [.. Neutral, .. Acts(o, held: 1), .. Still]),
        new("static picture", false, _ => Hold(Frame(), 200)),
        new("missing face", false, _ => Hold(Frame(faces: 0), 200)),
        new("face leaves and someone returns without acting", false,
            o => [.. Neutral, .. Acts(o.SkipLast(1)), .. Hold(Frame(faces: 0), 20), .. Act(o[^1]), .. Still]),
        new("two faces throughout", false, o => Neutral.Concat(Acts(o)).Concat(Still)
            .Select(s => s with { Frame = s.Frame with { FaceCount = 2, Issues = ["MULTIPLE_FACES"] } })),
        new("second face after the actions", false, o => [.. Neutral, .. Acts(o), .. Hold(Frame(faces: 2), 1), .. Still]),
        // Known limits of an active challenge: the rules cannot tell these from a cooperating person.
        new("recording that cycles through every action", false,
            o => [.. Neutral, .. Enumerable.Range(0, 3).SelectMany(_ => Acts([StreamActions.Blink, StreamActions.TurnLeft, StreamActions.TurnRight])), .. Still]),
        new("scripted frames with no human reaction time", false, o => [.. Neutral, .. Acts(o), .. Still], EveryMs: 1),
    ];

    private static readonly string[][] Orders =
    [
        ["BLINK", "TURN_LEFT", "TURN_RIGHT"], ["BLINK", "TURN_RIGHT", "TURN_LEFT"], ["TURN_LEFT", "BLINK", "TURN_RIGHT"],
        ["TURN_LEFT", "TURN_RIGHT", "BLINK"], ["TURN_RIGHT", "BLINK", "TURN_LEFT"], ["TURN_RIGHT", "TURN_LEFT", "BLINK"],
    ];

    [Fact]
    public void Challenge_logic_false_accepts_and_false_rejects_on_scripted_sequences()
    {
        var results = Scenarios.Select(s => (s.Name, s.ShouldAccept, Accepted: Orders.Count(o => Accepted(o, s.Script(o), s.EveryMs)))).ToList();
        var falseAccepts = results.Where(r => !r.ShouldAccept).Sum(r => r.Accepted);
        var falseRejects = results.Where(r => r.ShouldAccept).Sum(r => Orders.Length - r.Accepted);

        output.WriteLine("SYNTHETIC challenge-logic evaluation. Says nothing about real people or attacks.");
        foreach (var r in results) output.WriteLine($"{(r.ShouldAccept ? "accept" : "refuse")}  accepted {r.Accepted}/{Orders.Length}  {r.Name}");
        output.WriteLine($"False accepts: {falseAccepts}/{results.Count(r => !r.ShouldAccept) * Orders.Length}. " +
            $"False rejects: {falseRejects}/{results.Count(r => r.ShouldAccept) * Orders.Length}.");

        Assert.Equal(0, falseRejects);
        // Exactly the two known limits are accepted, for every order. Any other false accept is a regression.
        Assert.Equal(["recording that cycles through every action", "scripted frames with no human reaction time"],
            results.Where(r => !r.ShouldAccept && r.Accepted > 0).Select(r => r.Name));
        Assert.Equal(2 * Orders.Length, falseAccepts);
    }

    [Fact]
    public void A_second_face_in_any_frame_voids_the_batch_challenge_even_when_the_rest_is_good()
    {
        var frames = Enumerable.Range(0, 6).Select(i => Frame(faces: i == 3 ? 2 : 1) with { Index = i, PadScore = i == 3 ? null : 0.99 }).ToList();
        var response = new LivenessAssessResponse
        {
            Status = "SUCCESS", Provider = "yunet", Pad = new(true, null, "pad-x", "1"), Frames = frames,
            ChallengeSteps = [new("TURN_LEFT", true, 2)],
        };
        var d = LivenessPolicy.Decide(response, ["TURN_LEFT"], O, frames.Count);
        Assert.Equal((LivenessOutcome.RETRY_REQUIRED, LivenessReasons.MultipleFaces), (d.Outcome, d.PrimaryReason));
    }

    [Fact]
    public void The_pad_scores_judged_include_the_latest_frames()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var p = new StreamProgress { Actions = ["TURN_LEFT"], StartedAt = now, StepStartedAt = now };
        foreach (var score in Enumerable.Repeat(0.99, 30).Concat(Enumerable.Repeat(0.01, 20)))
            LivenessStreamMachine.Advance(p, Frame(0.2) with { PadScore = score }, false, now = now.AddMilliseconds(10), O);
        Assert.Equal(Enumerable.Repeat(0.01, 20), p.PadScores);
    }
}
