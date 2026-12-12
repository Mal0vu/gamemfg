using InterpolatIt.Core.Capture;
using InterpolatIt.Core.Native;
using InterpolatIt.Core.Pipeline;
using InterpolatIt.Core.Presentation;
using InterpolatIt.Timing;
using Microsoft.Win32.SafeHandles;
using Vortice.DXGI;

namespace InterpolatIt.Core.Tests;

/// <summary>
/// The presentation contract of the sync modes: which present flags a mode produces, how the queue orders and
/// releases frames for a time-based (variable refresh / tearing) schedule, and the overlay styles Windows needs
/// for click-through.
/// </summary>
public class PresentationTests
{
    // ---- present flags ------------------------------------------------------------------------------------

    [Theory]
    [InlineData(0u, true, true, PresentFlags.AllowTearing)]     // tearing asked for, adapter allows it, no vblank wait
    [InlineData(0u, true, false, PresentFlags.None)]            // adapter does not allow tearing
    [InlineData(0u, false, true, PresentFlags.None)]            // tearing not asked for
    [InlineData(1u, true, true, PresentFlags.None)]             // a vblank wait cannot tear
    [InlineData(2u, true, true, PresentFlags.None)]
    [InlineData(1u, false, false, PresentFlags.None)]
    public void AllowTearing_is_only_used_where_it_can_apply(uint interval, bool requested, bool supported,
        PresentFlags expected)
        => Assert.Equal(expected, WindowSwapChain.FlagsFor(interval, requested, supported));

    // ---- queue: ordering and the time-based take ------------------------------------------------------------

    /// <summary>Frames of these tests never reach the GPU: the queue only carries the reference.</summary>
    private static QueuedFrame Frame(long refresh, double presentAt = 0, long frameA = 0)
        => new(refresh, null!, PlannedKind.Real, frameA, frameA, 0f, presentAt);

    [Fact]
    public void Queued_frames_keep_their_present_time()
    {
        var frame = Frame(10, 1.5);
        Assert.Equal(1.5, frame.PresentAt);
        Assert.Equal(0, Frame(10).PresentAt);       // refresh-only plans carry no present time
    }

    [Fact]
    public void Enqueue_signals_arrival_at_once()
    {
        using var queue = new PresentQueue();
        using var arrived = new AutoResetEvent(false);
        arrived.SafeWaitHandle = new SafeWaitHandle(queue.ArrivedHandle, ownsHandle: false);
        Assert.False(arrived.WaitOne(0));

        queue.Enqueue(Frame(10));

        Assert.True(arrived.WaitOne(0), "the presenter sleeps on ArrivedHandle and must wake on an enqueue");
        Assert.Equal(1, queue.Count);
    }

    [Fact]
    public void The_queue_is_ordered_by_present_time_whatever_the_arrival_order()
    {
        using var queue = new PresentQueue();
        queue.Enqueue(Frame(30, 3.0));
        queue.Enqueue(Frame(10, 1.0));
        queue.Enqueue(Frame(20, 2.0));

        Assert.Equal(1.0, queue.NextPresentAt);
        Assert.Equal(10, queue.NextRefresh);
    }

    [Fact]
    public void Refresh_only_frames_order_by_refresh_and_offer_no_present_time()
    {
        using var queue = new PresentQueue();
        queue.Enqueue(Frame(30));
        queue.Enqueue(Frame(10));

        Assert.Null(queue.NextPresentAt);
        Assert.Equal(10, queue.NextRefresh);
        Assert.True(queue.HasDue(10, onTimeOnly: true));
        Assert.True(queue.TryTakeDue(10, onTimeOnly: true, out var taken, out int stale));
        Assert.Equal(10, taken.Refresh);
        Assert.Equal(0, stale);
    }

    [Fact]
    public void The_same_refresh_slot_is_replaced_instead_of_shown_twice()
    {
        using var queue = new PresentQueue();
        queue.Enqueue(Frame(10, 1.0, frameA: 1));
        queue.Enqueue(Frame(10, 1.0, frameA: 2));

        Assert.Equal(1, queue.Count);
        Assert.True(queue.TryTakeDueByTime(1.0, onTimeOnly: true, out var taken, out _));
        Assert.Equal(2, taken.FrameA);
    }

    [Fact]
    public void Nothing_is_due_before_the_first_present_time()
    {
        using var queue = new PresentQueue();
        queue.Enqueue(Frame(10, 1.0));

        Assert.False(queue.HasDueByTime(0.99, onTimeOnly: true));
        Assert.False(queue.TryTakeDueByTime(0.99, onTimeOnly: true, out var frame, out int stale));
        Assert.Equal(default, frame);
        Assert.Equal(0, stale);
        Assert.Equal(1, queue.Count);
    }

    [Fact]
    public void The_newest_due_frame_is_taken_and_the_overtaken_ones_are_counted_stale()
    {
        using var queue = new PresentQueue();
        queue.Enqueue(Frame(10, 1.00));
        queue.Enqueue(Frame(11, 1.01));
        queue.Enqueue(Frame(12, 1.02));
        queue.Enqueue(Frame(13, 1.50));

        Assert.True(queue.HasDueByTime(1.03, onTimeOnly: true));
        Assert.True(queue.TryTakeDueByTime(1.03, onTimeOnly: true, out var taken, out int stale));

        Assert.Equal(12, taken.Refresh);
        Assert.Equal(2, stale);
        Assert.Equal(1.50, queue.NextPresentAt);
        Assert.Equal(1, queue.Count);
    }

    [Fact]
    public void An_overdue_frame_is_not_taken_while_the_caller_can_still_wait()
    {
        using var queue = new PresentQueue();
        queue.Enqueue(Frame(10, 1.00));

        // Twenty milliseconds past its present time: beyond the default on-time window, but not beyond the
        // caller's patience.
        Assert.False(queue.HasDueByTime(1.020, onTimeOnly: true));
        Assert.False(queue.TryTakeDueByTime(1.020, onTimeOnly: true, out _, out _, maxStaleAge: 0.005));
        Assert.Equal(1, queue.Count);

        // Once waiting is over, the late frame is still shown rather than dropped.
        Assert.True(queue.HasDueByTime(1.020, onTimeOnly: false));
        Assert.True(queue.TryTakeDueByTime(1.020, onTimeOnly: false, out var taken, out int stale));
        Assert.Equal(10, taken.Refresh);
        Assert.Equal(0, stale);
    }

    [Fact]
    public void A_frame_inside_the_stale_window_is_still_on_time()
    {
        using var queue = new PresentQueue();
        queue.Enqueue(Frame(10, 1.000));

        Assert.True(queue.HasDueByTime(1.004, onTimeOnly: true));
        Assert.True(queue.TryTakeDueByTime(1.004, onTimeOnly: true, out _, out _, maxStaleAge: 0.01));
    }

    [Fact]
    public void An_absurd_stale_window_falls_back_to_the_default()
    {
        using var queue = new PresentQueue();
        queue.Enqueue(Frame(10, 1.0));

        Assert.True(queue.TryTakeDueByTime(1.0, onTimeOnly: true, out _, out _, double.NaN));
    }

    [Fact]
    public void A_frame_whose_moment_has_long_passed_still_keeps_the_presenter_awake()
    {
        using var queue = new PresentQueue();
        queue.Enqueue(Frame(10, 1.0));

        // The event-driven loop only sleeps when nothing is due. An overdue frame must report due even though its
        // present time is far behind the clock (the arrival signal may already have been consumed), or it would
        // sit in the queue until the idle wake-up.
        Assert.True(queue.HasDueByTime(1.5, onTimeOnly: false));
        Assert.True(queue.NextPresentAt is double next && next <= 1.5);

        Assert.True(queue.TryTakeDueByTime(1.5, onTimeOnly: false, out var taken, out int stale));
        Assert.Equal(10, taken.Refresh);
        Assert.Equal(0, stale);

        // Afterwards there is nothing left: the next iteration may sleep until the idle interval.
        Assert.False(queue.HasDueByTime(1.5, onTimeOnly: false));
        Assert.Null(queue.NextPresentAt);
    }

    [Fact]
    public void Clear_empties_the_time_queue()
    {
        using var queue = new PresentQueue();
        queue.Enqueue(Frame(10, 1.0));
        queue.Clear();

        Assert.Equal(0, queue.Count);
        Assert.Null(queue.NextPresentAt);
        Assert.Null(queue.NextRefresh);
    }

    // ---- overlay styles ----------------------------------------------------------------------------------

    [Fact]
    public void The_overlay_keeps_the_styles_click_through_depends_on()
    {
        uint style = OverlayWindow.ExtendedStyle;

        // Layered + transparent is how Windows routes mouse input to the target window across processes, and it
        // also keeps browsers from treating the overlay as an occluder. Losing either breaks the overlay.
        Assert.NotEqual(0u, style & User32.WS_EX_LAYERED);
        Assert.NotEqual(0u, style & User32.WS_EX_TRANSPARENT);
        Assert.NotEqual(0u, style & User32.WS_EX_NOACTIVATE);
        Assert.NotEqual(0u, style & User32.WS_EX_TOOLWINDOW);
        Assert.NotEqual(0u, style & User32.WS_EX_NOREDIRECTIONBITMAP);
        Assert.Equal(255, OverlayWindow.LayerAlpha);

        uint topmost = OverlayWindow.TopmostExtendedStyle;
        Assert.Equal(style | User32.WS_EX_TOPMOST, topmost);
    }

    [Fact]
    public void An_unowned_topmost_overlay_covers_only_while_the_target_is_foreground()
    {
        var bounds = new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        var backgroundTarget = new TargetState(true, false, true, false, false, true, bounds) { IsForeground = false };
        var foregroundTarget = backgroundTarget with { IsForeground = true };

        Assert.True(Presenter.CanCover(in backgroundTarget, enabled: true, unownedTopmost: false));
        Assert.False(Presenter.CanCover(in backgroundTarget, enabled: true, unownedTopmost: true));
        Assert.True(Presenter.CanCover(in foregroundTarget, enabled: true, unownedTopmost: true));
        Assert.False(Presenter.CanCover(in foregroundTarget, enabled: false, unownedTopmost: true));
    }

    // ---- sync mode plumbing --------------------------------------------------------------------------------

    [Fact]
    public void Variable_refresh_is_the_default_sync_mode()
    {
        var options = new EngineOptions { TargetWindow = 0 };
        Assert.Equal(SyncMode.Vrr, options.Sync);
        Assert.Equal(1, options.SyncInterval);          // kept for the vblank-paced mode
    }

    [Fact]
    public void Sync_modes_are_named_for_the_diagnostics()
    {
        Assert.Equal("VRR (event-driven)", SessionContext.Label(SyncMode.Vrr));
        Assert.Equal("AllowTearing", SessionContext.Label(SyncMode.AllowTearing));
        Assert.Equal("VSync", SessionContext.Label(SyncMode.VSync));
    }

    [Fact]
    public void The_diagnostics_line_names_the_sync_mode()
    {
        var stats = new EngineStats { SyncMode = "VRR (event-driven)" };
        Assert.Contains("VRR (event-driven)", stats.Diagnostics());
    }
}
