using InterpolatIt.Core.Capture;
using InterpolatIt.Core.Pipeline;

namespace InterpolatIt.Core.Tests;

public class ShortfallTests
{
    private static ShortfallInput Input(double target = 144, double actual = 144, long late = 0, bool preparing = false,
        double inferenceMs = 1.4, double generated = 120, uint? load = 20, double measured = 144, int display = 144, double presented = 130)
        => new(target, actual, late, 5, preparing, inferenceMs, generated, load, measured, display, presented);

    [Fact]
    public void Nothing_is_said_while_the_target_is_met() => Assert.Null(Shortfall.Explain(Input()));

    [Fact]
    public void A_few_late_frames_are_not_worth_a_line() => Assert.Null(Shortfall.Explain(Input(late: 5)));

    [Fact]
    public void TensorRT_being_prepared_comes_first()
        => Assert.Contains("TensorRT", Shortfall.Explain(Input(actual: 120, preparing: true, inferenceMs: 9)));

    [Fact]
    public void A_variable_refresh_display_is_named()
        => Assert.Contains("G-Sync", Shortfall.Explain(Input(actual: 130, measured: 231, display: 240, target: 231)));

    [Fact]
    public void A_card_at_its_limit_is_named()
        => Assert.Contains("at its limit", Shortfall.Explain(Input(actual: 100, inferenceMs: 7, generated: 120)));

    [Fact]
    public void Another_application_on_the_card_is_named()
        => Assert.Contains("Another application", Shortfall.Explain(Input(actual: 120, load: 97)));

    [Fact]
    public void Frames_presented_in_time_but_not_shown_are_put_on_windows()
        => Assert.Contains("Windows shows 180 of the 200", Shortfall.Explain(Input(target: 200, actual: 180, presented: 200, measured: 200, display: 200)));

    [Fact]
    public void Otherwise_the_late_frames_are_counted()
        => Assert.Contains("60 frames late", Shortfall.Explain(Input(late: 60)));

    [Theory]
    [InlineData(false, 250, 1.0)]
    [InlineData(true, 80, 1.0)]
    [InlineData(true, 250, 0.32)]
    [InlineData(true, 200, 0.4)]
    public void An_hdr_capture_is_scaled_by_the_sdr_white_level(bool hdr, double white, double scale)
        => Assert.Equal(scale, new DisplayColor(hdr, white).CaptureScale, 5);
}
