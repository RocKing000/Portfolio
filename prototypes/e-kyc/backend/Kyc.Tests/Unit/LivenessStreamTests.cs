using Kyc.API.Configuration;
using Kyc.API.DTOs.Processing;
using Kyc.API.Services.Liveness;

namespace Kyc.Tests.Unit;

/// <summary>
/// The automated challenge's transition rules on scripted measurements. This proves the logic, not that blinks or head turns of
/// real people are measured correctly.
/// </summary>
public class LivenessStreamTests
{
    private static readonly LivenessOptions O = new() { BlinkExperimental = true };

    private sealed class Run
    {
        public DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public readonly StreamProgress P;
        public StreamStep Last = null!;
        public Run(params string[] actions) => P = new StreamProgress { Actions = [.. actions], StartedAt = Now, StepStartedAt = Now };

        public Run Send(LivenessFrameObservation f, int times = 1, int everyMs = 125)
        {
            for (var i = 0; i < times; i++)
            {
                Now += TimeSpan.FromMilliseconds(everyMs);
                Last = LivenessStreamMachine.Advance(P, f, true, Now, O);
                if (Last.Capture || Last.Failure is not null) break;
            }
            return this;
        }
    }

    private static LivenessFrameObservation Frame(double yaw = 0, double? eyes = 0.22, int faces = 1, double x = 0, double sharp = 100,
        params string[] issues) => new(0, faces, 0.9, 0.2, x, 0, yaw, 0, 120, 0, sharp, [.. issues], null, eyes);

    private static readonly LivenessFrameObservation Open = Frame(), Shut = Frame(eyes: 0.04), Left = Frame(0.35, null),
        Right = Frame(-0.35, null), Gone = Frame(faces: 0, issues: "NO_FACE"), Two = Frame(faces: 2, issues: "MULTIPLE_FACES"),
        Dark = Frame(issues: "POOR_LIGHT");

    private static Run Neutral(params string[] actions) => new Run(actions).Send(Open, 3);

    [Fact]
    public void All_actions_in_the_issued_order_then_a_still_frame_is_captured()
    {
        var r = Neutral("BLINK", "TURN_LEFT", "TURN_RIGHT");
        Assert.Equal(StreamPhase.ACTION, r.P.Phase);
        r.Send(Open).Send(Shut, 2).Send(Open);
        Assert.Equal(1, r.P.Index);
        r.Send(Left, 2);
        Assert.Equal(StreamPhase.RETURN, r.P.Phase); // not counted until the head is back
        Assert.Equal(1, r.P.Index);
        r.Send(Open, 2).Send(Right, 2).Send(Open, 2);
        Assert.Equal(StreamPhase.CAPTURE, r.P.Phase);
        Assert.False(r.Last.Capture);
        r.Send(Open, 4);
        Assert.True(r.Last.Capture);
        Assert.Equal(["BLINK", "TURN_LEFT", "TURN_RIGHT"], r.P.Observed.Select(a => a.Action));
    }

    [Fact]
    public void No_blink_means_no_progress()
    {
        var r = Neutral("BLINK").Send(Open, 20);
        Assert.Equal((0, StreamPhase.ACTION), (r.P.Index, r.P.Phase));
    }

    [Fact]
    public void An_incomplete_or_uncertain_blink_is_not_counted()
    {
        Assert.Equal(0, Neutral("BLINK").Send(Open).Send(Shut).Send(Open, 3).P.Index);                  // one closed frame
        Assert.Equal(0, Neutral("BLINK").Send(Open).Send(Shut, 8).P.Index);                              // eyes never reopen
        Assert.Equal(0, Neutral("BLINK").Send(Open).Send(Frame(eyes: null), 4).Send(Open).P.Index);      // cannot tell
        Assert.Equal(0, Neutral("BLINK").Send(Open).Send(Shut).Send(Dark).Send(Shut).Send(Open).P.Index); // bad frame between
        Assert.Equal(0, Neutral("BLINK").Send(Open).Send(Shut).Send(Frame(eyes: 0.15)).Send(Shut).Send(Open).P.Index);
        Assert.Equal(1, Neutral("BLINK").Send(Open).Send(Frame(eyes: 0.15)).Send(Shut, 2).Send(Frame(eyes: 0.15)).Send(Open).P.Index);
    }

    [Fact]
    public void The_wrong_action_or_order_does_not_count()
    {
        var r = Neutral("TURN_LEFT", "TURN_RIGHT").Send(Right, 5);
        Assert.Equal((0, StreamPhase.ACTION), (r.P.Index, r.P.Phase));
        Assert.Equal("OTHER_WAY", r.Last.Hint);
        r.Send(Left, 2).Send(Open, 2);
        Assert.Equal(1, r.P.Index);
        r.Send(Left, 5);
        Assert.Equal(1, r.P.Index);
    }

    [Fact]
    public void A_turn_that_never_returns_to_the_centre_is_not_counted()
    {
        var r = Neutral("TURN_LEFT").Send(Left, 10);
        Assert.Equal((0, StreamPhase.RETURN), (r.P.Index, r.P.Phase));
    }

    [Fact]
    public void An_instruction_not_followed_in_time_fails_the_attempt()
    {
        var r = Neutral("TURN_LEFT").Send(Open, 200);
        Assert.Equal("STEP_TIMEOUT", r.Last.Failure);
        Assert.False(r.Last.Capture);
    }

    [Fact]
    public void A_face_gone_briefly_keeps_progress_but_a_longer_absence_or_a_second_person_voids_it()
    {
        var r = Neutral("TURN_LEFT", "TURN_RIGHT").Send(Left, 2).Send(Open, 2);
        r.Send(Gone, 4);
        Assert.Equal("FACE_NOT_DETECTED", r.Last.State);
        Assert.Equal(1, r.P.Index);
        r.Send(Gone, 12);
        Assert.Equal((0, StreamPhase.NEUTRAL), (r.P.Index, r.P.Phase));
        Assert.Empty(r.P.Observed);

        var two = Neutral("TURN_LEFT", "TURN_RIGHT").Send(Left, 2).Send(Open, 2).Send(Two);
        Assert.Equal((0, StreamPhase.NEUTRAL), (two.P.Index, two.P.Phase));
        Assert.Equal("MULTIPLE_FACES", two.Last.Hint);
    }

    [Fact]
    public void An_interrupted_camera_starts_the_actions_again()
    {
        var r = Neutral("TURN_LEFT", "TURN_RIGHT").Send(Left, 2).Send(Open, 2);
        r.Send(Open, 1, everyMs: 5000);
        Assert.Equal(0, r.P.Index);
        Assert.Equal(1, r.P.Resets);
    }

    [Fact]
    public void Poor_light_or_a_face_outside_the_frame_never_advances_or_captures()
    {
        var r = new Run("TURN_LEFT").Send(Dark, 10);
        Assert.Equal("IMAGE_QUALITY_INSUFFICIENT", r.Last.State);
        r.Send(Frame(x: 0.4, issues: "OFF_CENTRE"), 5);
        Assert.Equal("FACE_POSITION_INVALID", r.Last.State);
        Assert.Equal(StreamPhase.NEUTRAL, r.P.Phase);

        var capture = Neutral("TURN_LEFT").Send(Left, 2).Send(Open, 2);
        capture.Send(Dark, 3).Send(Frame(x: 0.4, issues: "OFF_CENTRE"), 3).Send(Left, 3).Send(Shut, 5);
        Assert.False(capture.Last.Capture);
        Assert.Equal(StreamPhase.CAPTURE, capture.P.Phase);
    }

    [Fact]
    public void A_moving_face_is_not_captured_and_a_soft_frame_waits_for_a_sharper_one()
    {
        var r = Neutral("TURN_LEFT").Send(Left, 2).Send(Open, 2);
        for (var i = 0; i < 10; i++) r.Send(Frame(x: i % 2 == 0 ? 0.1 : -0.1));
        Assert.False(r.Last.Capture);
        r.Send(Frame(sharp: 200), 2).Send(Frame(sharp: 90), 1);
        Assert.False(r.Last.Capture);
        r.Send(Frame(sharp: 195));
        Assert.True(r.Last.Capture);
    }

    [Fact]
    public void The_order_is_random_complete_and_never_the_previous_one()
    {
        var seen = new HashSet<string>();
        List<string>? previous = null;
        for (var i = 0; i < 300; i++)
        {
            var next = StreamActions.Generate(true, previous);
            Assert.Equal(["BLINK", "TURN_LEFT", "TURN_RIGHT"], next.Order());
            if (previous is not null) Assert.NotEqual(previous, next);
            seen.Add(string.Join(',', next));
            previous = next;
        }
        Assert.Equal(6, seen.Count);
        Assert.DoesNotContain("BLINK", StreamActions.Generate(false, null));
    }
}
