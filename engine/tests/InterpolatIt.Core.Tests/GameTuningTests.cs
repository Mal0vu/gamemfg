using InterpolatIt.Core.Capture;
using InterpolatIt.Core.Gpu;
using InterpolatIt.Core.Inference;
using InterpolatIt.Core.Native;
using InterpolatIt.Core.Pipeline;

namespace InterpolatIt.Core.Tests;

/// <summary>
/// The user-facing tuning of a game session: the optical-flow scale, the GPU scheduling priority default, the
/// card selector for dual-GPU offload, and what the diagnostics line says about them.
/// </summary>
public class GameTuningTests
{
    // ---- flow scale: sizes ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(1920, 1080, 50, 960, 512)]
    [InlineData(1920, 1080, 100, 1920, 1024)]   // 1080 is not a multiple of 64: the height steps back
    [InlineData(2560, 1440, 75, 1920, 1088)]
    [InlineData(3840, 2160, 25, 960, 512)]
    public void ForScale_sizes_the_flow_from_the_window(int w, int h, int percent, int expectedWidth, int expectedHeight)
        => Assert.Equal((expectedWidth, expectedHeight), InferenceSizing.ForScale(w, h, percent));

    [Fact]
    public void ForScale_clamps_the_percent_to_the_supported_range()
    {
        Assert.Equal(InferenceSizing.ForScale(1920, 1080, 25), InferenceSizing.ForScale(1920, 1080, 1));
        Assert.Equal(InferenceSizing.ForScale(1920, 1080, 25), InferenceSizing.ForScale(1920, 1080, -50));
        Assert.Equal(InferenceSizing.ForScale(1920, 1080, 100), InferenceSizing.ForScale(1920, 1080, 400));
        Assert.Equal((InferenceSizing.MinFlowScalePercent, InferenceSizing.MaxFlowScalePercent), (25, 100));
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1366, 768)]
    [InlineData(3440, 1440)]
    [InlineData(2560, 1440)]
    public void ForScale_aligns_both_axes_to_the_model_multiple(int w, int h)
    {
        foreach (int percent in new[] { 25, 50, 65, 75, 85, 100 })
        {
            var (width, height) = InferenceSizing.ForScale(w, h, percent, multiple: 64);
            Assert.True(width % 64 == 0, $"{width} is not a multiple of 64");
            Assert.True(height % 64 == 0, $"{height} is not a multiple of 64");
            // It never runs the flow larger than the picture it estimates motion on.
            Assert.True(width <= w, $"{width} exceeds {w}");
            Assert.True(height <= h, $"{height} exceeds {h}");
        }
    }

    [Fact]
    public void ForScale_keeps_the_two_times_multiple_floor_for_tiny_windows()
        => Assert.Equal((128, 128), InferenceSizing.ForScale(100, 100, 25));

    [Fact]
    public void ForScale_rejects_a_window_without_an_area()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => InferenceSizing.ForScale(0, 1080, 50));
        Assert.Throws<ArgumentOutOfRangeException>(() => InferenceSizing.ForScale(1920, 0, 50));
        Assert.Throws<ArgumentOutOfRangeException>(() => InferenceSizing.ForScale(-1920, 1080, 50));
        Assert.Throws<ArgumentOutOfRangeException>(() => InferenceSizing.ForScale(1920, -1080, 50));
    }

    [Fact]
    public void ForScale_rejects_a_broken_multiple()
        => Assert.Throws<ArgumentOutOfRangeException>(() => InferenceSizing.ForScale(1920, 1080, 50, multiple: 0));

    [Fact]
    public void The_flow_scale_presets_are_inside_the_range()
    {
        Assert.Equal(new[] { 50, 65, 75, 85, 100 }, InferenceSizing.FlowScalePresets);
        Assert.All(InferenceSizing.FlowScalePresets,
            p => Assert.InRange(p, InferenceSizing.MinFlowScalePercent, InferenceSizing.MaxFlowScalePercent));
    }

    // ---- flow scale: what a size actually means ------------------------------------------------------------

    [Fact]
    public void EffectiveScalePercent_reports_the_pixel_ratio()
    {
        Assert.Equal(100, InferenceSizing.EffectiveScalePercent(1920, 1080, 1920, 1080));
        Assert.Equal(50, InferenceSizing.EffectiveScalePercent(1920, 1080, 960, 540));
        // The geometric mean hides the aspect difference between the two.
        Assert.Equal(50, InferenceSizing.EffectiveScalePercent(1920, 1080, 960, 544));
    }

    [Fact]
    public void EffectiveScalePercent_is_zero_when_a_size_is_unknown()
    {
        Assert.Equal(0, InferenceSizing.EffectiveScalePercent(0, 1080, 960, 540));
        Assert.Equal(0, InferenceSizing.EffectiveScalePercent(1920, 0, 960, 540));
        Assert.Equal(0, InferenceSizing.EffectiveScalePercent(1920, 1080, 0, 540));
        Assert.Equal(0, InferenceSizing.EffectiveScalePercent(1920, 1080, 960, -1));
    }

    [Fact]
    public void EffectiveScalePercent_stays_within_one_and_a_hundred()
    {
        Assert.Equal(100, InferenceSizing.EffectiveScalePercent(960, 540, 1920, 1080));
        Assert.Equal(1, InferenceSizing.EffectiveScalePercent(20000, 20000, 64, 64));
    }

    // ---- engine defaults -----------------------------------------------------------------------------------

    [Fact]
    public void A_session_raises_the_gpu_priority_and_lets_the_profile_choose_the_flow_scale()
    {
        var options = new EngineOptions { TargetWindow = 0 };
        Assert.True(options.RaiseGpuPriority);
        Assert.Null(options.FlowScalePercent);
        Assert.Equal(SyncMode.Vrr, options.Sync);
        Assert.Equal("rife-v4.6", options.ModelId);
        Assert.Equal(1280 * 704, options.MaxInferencePixels);
    }

    // ---- option validation ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData(25)]
    [InlineData(50)]
    [InlineData(75)]
    [InlineData(100)]
    public void ValidateOptions_accepts_automatic_and_in_range_flow_scales(int? percent)
        => InterpolationSession.ValidateOptions(new EngineOptions { TargetWindow = 0, FlowScalePercent = percent });

    [Theory]
    [InlineData(0)]
    [InlineData(24)]
    [InlineData(101)]
    [InlineData(-10)]
    public void ValidateOptions_rejects_a_flow_scale_outside_the_range(int percent)
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => InterpolationSession.ValidateOptions(new EngineOptions { TargetWindow = 0, FlowScalePercent = percent }));

    [Fact]
    public void ValidateOptions_keeps_the_manual_frame_rate_rule()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => InterpolationSession.ValidateOptions(
            new EngineOptions { TargetWindow = 0, ManualTargetFps = 1 }));
        // Following the display ignores the manual rate, so a stray value is not an error there.
        InterpolationSession.ValidateOptions(new EngineOptions { TargetWindow = 0, ManualTargetFps = 1, FollowDisplay = true });
    }

    // ---- card selection ------------------------------------------------------------------------------------

    /// <summary>Two of the same model, as a dual-GPU machine with identical cards reports them.</summary>
    private static GpuInfo[] TwoIdenticalCards() =>
    [
        new(0x0000_0001_0000_0001, "NVIDIA GeForce RTX 2080 SUPER", 0x10DE, 0x1E81),
        new(0x0000_0002_0000_0002, "NVIDIA GeForce RTX 2080 SUPER", 0x10DE, 0x1E81),
    ];

    private static GpuInfo[] OneCard() =>
    [
        new(0x0000_0001_0000_0001, "NVIDIA GeForce RTX 2080 SUPER", 0x10DE, 0x1E81),
    ];

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("auto")]
    [InlineData("AUTO")]
    public void An_automatic_selector_means_the_primary_card(string? selector)
        => Assert.Null(GpuDevice.ResolveAdapter(TwoIdenticalCards(), selector));

    [Theory]
    [InlineData("secondary")]
    [InlineData("Secondary")]
    [InlineData("offload")]
    [InlineData("OFFLOAD")]
    public void The_second_selector_names_the_second_card(string selector)
    {
        var cards = TwoIdenticalCards();
        Assert.Same(cards[1], GpuDevice.ResolveAdapter(cards, selector));
        // With one card there is nothing to offload to: the automatic choice stands.
        Assert.Null(GpuDevice.ResolveAdapter(OneCard(), selector));
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("1", 1)]
    public void A_small_number_is_an_index(string selector, int expected)
    {
        var cards = TwoIdenticalCards();
        Assert.Same(cards[expected], GpuDevice.ResolveAdapter(cards, selector));
    }

    [Theory]
    [InlineData("7")]
    [InlineData("-1")]
    [InlineData("99")]
    public void An_out_of_range_index_names_nothing(string selector)
        => Assert.Null(GpuDevice.ResolveAdapter(TwoIdenticalCards(), selector));

    [Fact]
    public void A_number_beyond_the_last_index_is_still_matched_against_the_names()
    {
        var cards = TwoIdenticalCards();
        // "2" is no index here (there are two cards), but it is part of "RTX 2080 SUPER".
        Assert.Same(cards[0], GpuDevice.ResolveAdapter(cards, "2"));
    }

    [Fact]
    public void An_exact_model_id_names_the_first_such_card()
    {
        var cards = TwoIdenticalCards();
        Assert.Same(cards[0], GpuDevice.ResolveAdapter(cards, cards[0].Id));
        Assert.Same(cards[0], GpuDevice.ResolveAdapter(cards, cards[0].Id.ToLowerInvariant()));
    }

    [Fact]
    public void An_exact_luid_names_that_card()
    {
        var cards = TwoIdenticalCards();
        Assert.Same(cards[1], GpuDevice.ResolveAdapter(cards, cards[1].Luid.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Same(cards[0], GpuDevice.ResolveAdapter(cards, $" {cards[0].Luid} "));
    }

    [Theory]
    [InlineData("2080", 0)]
    [InlineData("geforce", 0)]
    [InlineData("NVIDIA", 0)]
    public void Part_of_a_name_names_the_first_card_that_has_it(string selector, int expected)
    {
        var cards = TwoIdenticalCards();
        Assert.Same(cards[expected], GpuDevice.ResolveAdapter(cards, selector));
    }

    [Fact]
    public void A_selector_that_matches_nothing_names_nothing()
    {
        Assert.Null(GpuDevice.ResolveAdapter(TwoIdenticalCards(), "RTX 5090"));
        Assert.Null(GpuDevice.ResolveAdapter([], "secondary"));
    }

    [Fact]
    public void Identical_cards_stay_separate_entries()
    {
        var cards = TwoIdenticalCards();
        // Same model id, different LUID: both must remain selectable for offload.
        Assert.Equal(cards[0].Id, cards[1].Id);
        Assert.NotEqual(cards[0].Luid, cards[1].Luid);
    }

    [Fact]
    public void The_cards_Windows_reports_are_listed_once_each()
    {
        var cards = GpuDevice.List();
        Assert.All(cards, c =>
        {
            Assert.False(string.IsNullOrWhiteSpace(c.Name));
            Assert.True(c.Luid != 0);
        });
        Assert.Equal(cards.Count, cards.Select(c => c.Luid).Distinct().Count());
    }

    [Fact]
    public void The_card_driving_the_display_of_a_window_is_one_of_the_listed_ones()
    {
        Assert.Null(GpuDevice.DisplayAdapterLuidForWindow(0));
        var window = InterpolatIt.Core.Capture.WindowEnumerator.GetForegroundCapturableWindow();
        if (window is null) return;                     // nothing to look up (a headless or locked desktop)
        if (GpuDevice.DisplayAdapterLuidForWindow(window.Handle) is not long luid) return;
        Assert.NotEqual(0, luid);
        Assert.Contains(GpuDevice.List(), card => card.Luid == luid);
    }

    // ---- foreground window guards --------------------------------------------------------------------------

    /// <summary>A throwaway top-level window owned by the test process, so the guards can be exercised off-screen.</summary>
    private sealed class ScratchWindow : IDisposable
    {
        private const int SW_MINIMIZE = 6;
        private const uint WS_POPUP = 0x8000_0000, WS_VISIBLE = 0x1000_0000;

        private ScratchWindow(nint handle) => Handle = handle;

        public nint Handle { get; }

        public static ScratchWindow Create(int width = 320, int height = 240)
        {
            nint hwnd = User32.CreateWindowExW(0, "STATIC", "core-m5-dev guard window", WS_POPUP | WS_VISIBLE,
                -3000, -3000, width, height, 0, 0, 0, 0);
            Assert.NotEqual(0, hwnd);                   // the test host runs on a real desktop
            return new ScratchWindow(hwnd);
        }

        public void Minimize() => User32.ShowWindow(Handle, SW_MINIMIZE);

        public void Dispose() => User32.DestroyWindow(Handle);
    }

    [Fact]
    public void The_foreground_guard_rejects_a_window_handle_that_is_not_there()
    {
        Assert.Null(WindowEnumerator.ValidateForegroundCandidate(0, 0));
        Assert.Null(WindowEnumerator.ValidateForegroundCandidate(0, (uint)Environment.ProcessId));
        Assert.Null(WindowEnumerator.ValidateForegroundCandidate(new nint(0x5EED_1234), 0));
    }

    [Fact]
    public void The_foreground_guard_leaves_the_windows_of_our_own_process_alone()
    {
        using var window = ScratchWindow.Create();
        uint self = (uint)Environment.ProcessId;

        Assert.Null(WindowEnumerator.ValidateForegroundCandidate(window.Handle, self));
        // Our own process is the default exclusion, so an explicit 0 means the same thing.
        Assert.Null(WindowEnumerator.ValidateForegroundCandidate(window.Handle, 0));

        var info = Assert.IsType<WindowInfo>(
            WindowEnumerator.ValidateForegroundCandidate(window.Handle, self + 1));
        Assert.Equal(window.Handle, info.Handle);
        Assert.Equal(self, info.ProcessId);
        Assert.False(info.Bounds.IsEmpty);
    }

    [Fact]
    public void The_foreground_guard_skips_a_minimized_window()
    {
        using var window = ScratchWindow.Create();
        uint other = (uint)Environment.ProcessId + 1;    // any process other than ours
        Assert.NotNull(WindowEnumerator.ValidateForegroundCandidate(window.Handle, other));

        window.Minimize();
        Assert.Null(WindowEnumerator.ValidateForegroundCandidate(window.Handle, other));
    }

    [Fact]
    public void The_foreground_guard_skips_a_window_without_a_rectangle()
    {
        using var window = ScratchWindow.Create(width: 0, height: 0);
        Assert.Null(WindowEnumerator.ValidateForegroundCandidate(window.Handle, (uint)Environment.ProcessId + 1));
    }

    // ---- diagnostics ---------------------------------------------------------------------------------------

    [Fact]
    public void Diagnostics_names_the_flow_scale_and_its_size()
    {
        var stats = new EngineStats
        {
            Width = 1920,
            Height = 1080,
            InferenceWidth = 960,
            InferenceHeight = 544,
            FlowScalePercent = 50,
            Model = "rife-v4.6",
            Pacing = "x2",
        };
        string line = stats.Diagnostics();
        Assert.Contains("flow 50% (960x544)", line);
        Assert.DoesNotContain("dual-gpu", line);
    }

    [Fact]
    public void Diagnostics_says_nothing_about_a_flow_that_is_not_sized_yet()
    {
        var stats = new EngineStats { Width = 1920, Height = 1080, Model = "rife-v4.6" };
        Assert.DoesNotContain("flow", stats.Diagnostics());
    }

    [Fact]
    public void Diagnostics_marks_a_session_whose_frames_cross_cards()
    {
        var stats = new EngineStats
        {
            Width = 1920,
            Height = 1080,
            InferenceWidth = 960,
            InferenceHeight = 544,
            FlowScalePercent = 50,
            DualGpuOffload = true,
            Model = "rife-v4.6",
        };
        string line = stats.Diagnostics();
        Assert.Contains("| dual-gpu", line);
        Assert.EndsWith("| dual-gpu", line);
    }
}
