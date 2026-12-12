using InterpolatIt.Timing;

namespace InterpolatIt.Timing.Tests;

public class PacingPolicyTests
{
    [Fact]
    public void The_fixed_choices_are_inside_the_allowed_range_and_sorted()
    {
        Assert.NotEmpty(PacingPolicy.ManualTargetFpsOptions);
        Assert.Equal(PacingPolicy.ManualTargetFpsOptions.Distinct().Order(), PacingPolicy.ManualTargetFpsOptions);
        Assert.All(PacingPolicy.ManualTargetFpsOptions,
            fps => Assert.InRange(fps, PacingPolicy.MinManualTargetFps, PacingPolicy.MaxManualTargetFps));
    }

    [Theory]
    [InlineData(120, 144, false)]       // 120 fps still fits 144 refreshes
    [InlineData(144, 144, false)]       // exactly the display's rate
    [InlineData(200, 144, true)]        // more frames than the display can show
    [InlineData(60, 60, false)]
    public void A_target_above_the_refresh_rate_is_limited(int target, double hz, bool limited)
        => Assert.Equal(limited, PacingPolicy.IsManualTargetLimited(target, 1.0 / hz));

    [Theory]
    [InlineData(0, 144, 24, 1.4, false)]       // RTX 5080 at 144 Hz: plenty of room
    [InlineData(4, 144, 24, 1.4, false)]       // a few late frames are not a reason
    [InlineData(29, 144, 24, 1.4, true)]       // one in twenty missed over four seconds
    [InlineData(0, 240, 24, 4.0, true)]        // 216 inferences of 4 ms each second: 86%
    [InlineData(0, 200, 60, 3.0, false)]       // 140 of 3 ms: 42%
    public void The_card_is_judged_by_misses_and_by_inference_time(long missed, double target, double source, double inferenceMs, bool strained)
        => Assert.Equal(strained, PacingPolicy.DisplayRateStrained(missed, 4, target, source, inferenceMs));
}
