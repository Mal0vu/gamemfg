using InterpolatIt.Core.Capture;
using InterpolatIt.Core.Gpu;
using InterpolatIt.Core.Native;
using InterpolatIt.Core.Presentation;
using InterpolatIt.Timing;
using Vortice.DXGI;

namespace InterpolatIt.Core.Pipeline;

/// <summary>
/// The presentation loop. Two pacing models share the same overlay maintenance, statistics and logging:
/// <list type="bullet">
/// <item><see cref="RunVSync"/>: one decision per display refresh. It wakes on the compositor clock (DWM's tick
/// at the display's vblank) and presents the frame due for a numbered refresh.</item>
/// <item><see cref="RunEventDriven"/>: the display follows the engine (variable refresh, or an explicit
/// AllowTearing present). Every frame carries its own present time; there is no vblank grid to hit, so the loop
/// sleeps until the next frame is due and presents what has arrived.</item>
/// </list>
/// <para>
/// Refresh numbering used throughout the engine ("glass" convention): a frame belongs to the refresh at which
/// it is on the display. Capture timestamps are already in that convention (Windows.Graphics.Capture stamps a
/// frame with the vblank at which it reaches the glass, and hands it over about one refresh earlier), and so
/// are DXGI frame statistics for our own presents.
/// </para>
/// <para>
/// Measured on Windows 11 26300 (frame statistics and the screen probe agree): a frame presented in the middle
/// of interval r is shown at refresh r + 2. The sync interval decides how reliably:
/// with 0 the frame is available to the compositor at once, and the compositor's own latch moment moves around
/// the tick by a millisecond or more (further under GPU load), so 0.5-7 % of the frames landed one refresh
/// early at phase 0.5, 6 % early at phase 0.15 and 9 % late at phase 0.9. With 1 the present takes effect at
/// the next vblank whatever the compositor does: 729 of 730 frames on plan, at the same lag. Hence sync
/// interval 1 for the vblank-paced mode, presented mid-interval (very late presents, phase 0.85, missed the
/// vblank 2 % of the time). The event-driven modes trade that determinism for latency: the panel presents a
/// frame as soon as it arrives, so the frame times are what the schedule says and nothing is held to a vblank.
/// </para>
/// </summary>
internal sealed class Presenter
{
    /// <summary>
    /// Earliest point in a refresh interval at which a waiting frame is presented. Measured with sync interval 1:
    /// presents at phase 0.1 landed on the planned refresh 1107 times out of 1107 (0.25: 1122 of 1124, 0.5: 1106
    /// of 1111, under the same load) - the earlier the copy is submitted, the less a busy GPU can delay it.
    /// </summary>
    private const double EarliestPhase = 0.1;

    /// <summary>
    /// Longest the event-driven loop sleeps when no frame is waiting (40 ms). It is not a pacing interval - the
    /// next present time ends the sleep earlier - but it keeps the target check, the overlay repair, the idle
    /// cloak and the frame-statistics reading running while the source is quiet, without spinning.
    /// </summary>
    private const double IdleWakeInterval = 0.04;

    private readonly SessionContext _ctx;
    private readonly (uint PresentId, long Planned, bool OverlayVisible)[] _presentRing = new (uint, long, bool)[64];
    private int _presentRingNext;
    private uint _lastStatPresentCount, _lastStatPresentRefresh;
    private double _lastDisplayedAt = double.NegativeInfinity;
    private readonly sbyte[] _lagWindow = new sbyte[40];
    private int _lagWindowNext, _lagWindowCount;

    public Presenter(SessionContext ctx) => _ctx = ctx;

    public void Run()
    {
        var ctx = _ctx;
        Thread.CurrentThread.Priority = ThreadPriority.Highest;
        uint taskIndex = 0;
        nint mmcss = Avrt.AvSetMmThreadCharacteristicsW("Games", ref taskIndex);
        try
        {
            using var timer = new HighResolutionTimer();
            if (ctx.EventDriven) RunEventDriven(timer);
            else RunVSync(timer);
        }
        catch (Exception e)
        {
            ctx.RequestStop($"presenter failed: {e.GetType().Name}: {e.Message}", failed: true);
        }
        finally
        {
            if (mmcss != 0) Avrt.AvRevertMmThreadCharacteristics(mmcss);
        }
    }

    /// <summary>Vblank-paced presentation: one decision per compositor tick, for a numbered refresh.</summary>
    private void RunVSync(HighResolutionTimer timer)
    {
        var ctx = _ctx;
        WindowSwapChain? chain = null;
        try
        {
            double period = ctx.Clock.Period;
            bool measuredRefresh = ctx.Clock.HasMeasuredPeriod;
            long refresh = 0;
            double lastTick = double.NaN, lastPresent = double.NegativeInfinity;
            int presentsWhileCloaked = 0, timeouts = 0;
            RECT bounds = ctx.Overlay.Bounds;
            double nextOverlayCheck = 0;

            while (!ctx.Stop.IsCancellationRequested)
            {
                if (!DisplayClock.WaitForTick(100))
                {
                    // Display off, session locked or remote session: nothing can be shown. Do not spin.
                    if (++timeouts > 5)
                    {
                        ctx.Overlay.SetCloaked(true);
                        Thread.Sleep(50);
                    }
                    continue;
                }
                timeouts = 0;
                double tick = Qpc.Now;
                long steps = !measuredRefresh || double.IsNaN(lastTick)
                    ? 1 : Math.Max(1, (long)Math.Round((tick - lastTick) / period));
                refresh += steps;
                lastTick = tick;
                int lag;
                lock (ctx.Timing)
                {
                    ctx.Clock.Update(refresh, tick);
                    period = ctx.Clock.Period;
                    measuredRefresh = ctx.Clock.HasMeasuredPeriod;
                    lag = ctx.Scheduler.Lag;
                }
                if (measuredRefresh) ctx.Stats.RefreshHz = 1.0 / period;
                ctx.Stats.Lag = lag;

                // ---- the target window ------------------------------------------------------------------
                TargetState target = ctx.Tracker.Poll();
                if (!target.Exists)
                {
                    ctx.RequestStop("the target window was closed");
                    break;
                }
                bool coverable = CanCover(in target, ctx.Enabled, ctx.Overlay.IsUnownedTopmost);
                if (coverable && (target.Bounds.Width != ctx.ContentWidth || target.Bounds.Height != ctx.ContentHeight))
                    coverable = false;      // the capture has not caught up with a resize yet
                if (!coverable)
                {
                    if (!ctx.Overlay.IsCloaked) ctx.Overlay.SetCloaked(true);
                    presentsWhileCloaked = 0;
                    ctx.Queue.Clear();
                    Log(tick, refresh, "cloak", lag, 0, null, 0, 0, chain, period, refreshNumbered: true);
                    continue;
                }
                if (!Same(target.Bounds, bounds) || chain is null)
                {
                    bool resized = chain is null || target.Bounds.Width != bounds.Width || target.Bounds.Height != bounds.Height;
                    bounds = target.Bounds;
                    ctx.Overlay.SetBounds(bounds);
                    ctx.Overlay.SetRoundedCorners(!target.FillsMonitor);
                    if (resized)
                    {
                        ctx.Overlay.SetCloaked(true);
                        presentsWhileCloaked = 0;
                        if (chain is null) chain = CreateChain(bounds);
                        else chain.Resize(bounds.Width, bounds.Height);
                        ctx.Queue.Clear();
                    }
                }
                if (chain is null) continue;
                // One refresh after the first present the new picture is the window's content: safe to show.
                if (ctx.Overlay.IsCloaked && presentsWhileCloaked >= 1)
                {
                    ctx.Overlay.SetCloaked(false);
                    ctx.Stats.State = ctx.Options.Passthrough ? EngineState.Bypass : EngineState.Interpolating;
                }

                // ---- present the frame that is due ---------------------------------------------------------
                // As early as possible, as late as necessary. A present made anywhere in this interval is shown
                // at refresh + lag, so a frame that is already waiting goes out at once: its copy then has
                // nearly the whole interval to get through a busy GPU, and it is on its way before this
                // interval's capture arrives and starts an inference. A frame that is still being generated is
                // waited for until the phase the scheduler's deadlines are based on; only then does an overdue
                // frame get the slot.
                double latest = tick + ctx.Phase * period;
                timer.WaitUntil(Math.Min(latest, tick + EarliestPhase * period));
                long due = refresh + lag;

                // Wait for the frame planned for this refresh; an overdue one is taken once the phase is up.
                // Availability is only peeked at here: the frame is removed from the queue while the GPU context
                // is held, so FrameStore.Configure cannot release its texture between the take and the copy.
                while (!ctx.Queue.HasDue(due, onTimeOnly: true) && Qpc.Now < latest)
                    timer.WaitUntil(latest, ctx.Queue.ArrivedHandle);

                bool had, taken;
                QueuedFrame frame;
                int stale;
                uint presentId = 0;
                using (ctx.Gpu.UseContext())
                {
                    taken = ctx.Queue.TryTakeDue(due, onTimeOnly: Qpc.Now < latest, out frame, out stale);
                    had = taken && frame.Frame.Width == chain.Width && frame.Frame.Height == chain.Height;
                    if (had)
                    {
                        ctx.Gpu.Context.CopyResource(chain.BackBuffer, frame.Frame.Texture);
                        ctx.DrawHud?.Invoke(chain);
                        chain.Present(ctx.SyncInterval);
                        presentId = chain.LastPresentCount;
                    }
                }
                if (stale > 0) ctx.Stats.CountStale(stale);
                if (had)
                {
                    double now = Qpc.Now;
                    ctx.Stats.Presented.Mark(now);
                    lastPresent = now;
                    int late = (int)(due - frame.Refresh);
                    if (late > 0) ctx.Stats.CountLate();
                    if (ctx.Overlay.IsCloaked) presentsWhileCloaked++;
                    _presentRing[_presentRingNext] = (presentId, due, !ctx.Overlay.IsCloaked);
                    _presentRingNext = (_presentRingNext + 1) % _presentRing.Length;
                    Log(tick, refresh, "present", lag, late, frame, ctx.Queue.Count, presentId, chain, period, refreshNumbered: true);
                }
                else
                {
                    // Nothing due. If the source has gone quiet, step aside: the real window then shows with no
                    // delay at all, which is what the user wants while a video is paused or a page sits still.
                    // Not too eagerly, though: stepping aside and coming back each make the picture jump by the
                    // playback delay, and a stream that hiccups for a tenth of a second (measured on a game
                    // streamed over the network: several times a minute) should just stand still for that long.
                    // Until then the last frame stays up - the newest real one, see the pipeline's flush.
                    double idle = Math.Max(6 * ctx.SourcePeriod, 0.5);
                    if (!ctx.Overlay.IsCloaked && tick - lastPresent > idle)
                    {
                        ctx.Overlay.SetCloaked(true);
                        presentsWhileCloaked = 0;
                        ctx.Stats.State = EngineState.Waiting;
                    }
                    Log(tick, refresh, taken ? "size" : "none", lag, 0, null, ctx.Queue.Count, 0, chain, period, refreshNumbered: true);
                }

                // Ten times a second: is the overlay really where it should be? (Measured: in two of twelve test
                // runs it had ended up underneath its target - an owned window is not kept above an owner from
                // another process as reliably as the documentation suggests - and nothing but this check noticed.)
                if (tick >= nextOverlayCheck)
                {
                    nextOverlayCheck = tick + 0.1;
                    CheckOverlay();
                }
            }
        }
        finally
        {
            ctx.Overlay.SetCloaked(true);
            chain?.Dispose();
        }
    }

    /// <summary>
    /// Event-driven presentation for a variable refresh display (or an explicit tearing present): the panel shows
    /// a frame when it arrives, so the loop sleeps until the next frame's present time and then submits it with
    /// sync interval 0, letting DXGI tear only when the user asked for it and the adapter allows it.
    /// <para>
    /// Lock order: the wait happens outside the GPU context, and a frame is only ever taken from the queue while
    /// the GPU context is held - the same order the pipeline uses for <c>FrameStore.Configure</c>. Holding the
    /// context across a sleep would stall inference for as long as the display is idle.
    /// </para>
    /// </summary>
    private void RunEventDriven(HighResolutionTimer timer)
    {
        var ctx = _ctx;
        WindowSwapChain? chain = null;
        try
        {
            double period;
            lock (ctx.Timing)
            {
                // A real anchor for the refresh numbering in the log rows; the fixed-refresh loop gets one from
                // the compositor tick, which does not exist here. Seeding the count from the QPC clock keeps the
                // numbers positive and continuous with a later re-anchor.
                if (!ctx.Clock.HasSamples) ctx.Clock.Update((long)Math.Floor(Qpc.Now / ctx.Clock.Period), Qpc.Now);
                period = ctx.Clock.Period;
            }
            if (ctx.Clock.HasMeasuredPeriod) ctx.Stats.RefreshHz = 1.0 / period;
            double lastPresent = double.NegativeInfinity;
            int presentsWhileCloaked = 0;
            RECT bounds = ctx.Overlay.Bounds;
            double nextOverlayCheck = 0;

            while (!ctx.Stop.IsCancellationRequested)
            {
                // ---- sleep outside the GPU lock ----------------------------------------------------------
                // Until the next frame is due, and never longer than the idle interval, so that the target
                // window, the overlay and the frame statistics are looked after while the source is quiet.
                // A frame that is already due ends the sleep at once: the arrival signal may already have been
                // consumed by the previous iteration, so its present time alone decides whether we may sleep.
                double before = Qpc.Now;
                if (!ctx.Queue.HasDueByTime(before, onTimeOnly: false))
                {
                    double wakeAt = before + IdleWakeInterval;
                    if (ctx.Queue.NextPresentAt is double next && next < wakeAt) wakeAt = next;
                    if (wakeAt > before) timer.WaitUntil(wakeAt, ctx.Queue.ArrivedHandle);
                }
                if (ctx.Stop.IsCancellationRequested) break;

                double tick = Qpc.Now;
                long refresh;
                int lag;
                lock (ctx.Timing)
                {
                    period = ctx.Clock.Period;
                    refresh = ctx.Clock.CountAt(tick);
                    lag = ctx.Scheduler.Lag;
                }
                if (ctx.Clock.HasMeasuredPeriod) ctx.Stats.RefreshHz = 1.0 / period;
                ctx.Stats.Lag = lag;

                // ---- the target window ------------------------------------------------------------------
                TargetState target = ctx.Tracker.Poll();
                if (!target.Exists)
                {
                    ctx.RequestStop("the target window was closed");
                    break;
                }
                bool coverable = CanCover(in target, ctx.Enabled, ctx.Overlay.IsUnownedTopmost);
                if (coverable && (target.Bounds.Width != ctx.ContentWidth || target.Bounds.Height != ctx.ContentHeight))
                    coverable = false;      // the capture has not caught up with a resize yet
                if (!coverable)
                {
                    if (!ctx.Overlay.IsCloaked) ctx.Overlay.SetCloaked(true);
                    presentsWhileCloaked = 0;
                    ctx.Queue.Clear();
                    Log(tick, refresh, "cloak", lag, 0, null, 0, 0, chain, period, refreshNumbered: false);
                    continue;
                }
                if (!Same(target.Bounds, bounds) || chain is null)
                {
                    bool resized = chain is null || target.Bounds.Width != bounds.Width || target.Bounds.Height != bounds.Height;
                    bounds = target.Bounds;
                    ctx.Overlay.SetBounds(bounds);
                    ctx.Overlay.SetRoundedCorners(!target.FillsMonitor);
                    if (resized)
                    {
                        ctx.Overlay.SetCloaked(true);
                        presentsWhileCloaked = 0;
                        if (chain is null) chain = CreateChain(bounds);
                        else chain.Resize(bounds.Width, bounds.Height);
                        ctx.Queue.Clear();
                    }
                }
                if (chain is null) continue;
                if (ctx.Overlay.IsCloaked && presentsWhileCloaked >= 1)
                {
                    ctx.Overlay.SetCloaked(false);
                    ctx.Stats.State = ctx.Options.Passthrough ? EngineState.Bypass : EngineState.Interpolating;
                }

                // ---- present what is due ---------------------------------------------------------------
                bool had = false, taken;
                QueuedFrame frame;
                int stale;
                uint presentId = 0;
                using (ctx.Gpu.UseContext())
                {
                    taken = ctx.Queue.TryTakeDueByTime(tick, onTimeOnly: false, out frame, out stale);
                    had = taken && frame.Frame.Width == chain.Width && frame.Frame.Height == chain.Height;
                    if (had)
                    {
                        ctx.Gpu.Context.CopyResource(chain.BackBuffer, frame.Frame.Texture);
                        ctx.DrawHud?.Invoke(chain);
                        chain.Present(0, allowTearing: ctx.AllowTearing);
                        presentId = chain.LastPresentCount;
                    }
                }
                if (stale > 0) ctx.Stats.CountStale(stale);
                if (had)
                {
                    double now = Qpc.Now;
                    ctx.Stats.Presented.Mark(now);
                    lastPresent = now;
                    // Late means the frame went out more than half a refresh after its present time.
                    double behind = frame.PresentAt > 0 ? now - frame.PresentAt : 0;
                    int late = behind > 0.5 * period ? Math.Max(1, (int)Math.Round(behind / period)) : 0;
                    if (late > 0) ctx.Stats.CountLate();
                    if (ctx.Overlay.IsCloaked) presentsWhileCloaked++;
                    _presentRing[_presentRingNext] = (presentId, frame.Refresh, !ctx.Overlay.IsCloaked);
                    _presentRingNext = (_presentRingNext + 1) % _presentRing.Length;
                    Log(tick, refresh, "present", lag, late, frame, ctx.Queue.Count, presentId, chain, period, refreshNumbered: false);
                }
                else
                {
                    // Nothing due: the last frame stays up. When the source has gone quiet for a while, step
                    // aside so the real window shows without the playback delay (see the vblank-paced loop).
                    // The idle timeout follows the measured source period, so it is read fresh each time.
                    double idle = Math.Max(6 * ctx.SourcePeriod, 0.5);
                    if (!ctx.Overlay.IsCloaked && tick - lastPresent > idle)
                    {
                        ctx.Overlay.SetCloaked(true);
                        presentsWhileCloaked = 0;
                        ctx.Stats.State = EngineState.Waiting;
                    }
                    Log(tick, refresh, taken ? "size" : "none", lag, 0, null, ctx.Queue.Count, 0, chain, period, refreshNumbered: false);
                }

                if (tick >= nextOverlayCheck)
                {
                    nextOverlayCheck = tick + 0.1;
                    CheckOverlay();
                }
            }
        }
        finally
        {
            ctx.Overlay.SetCloaked(true);
            chain?.Dispose();
        }
    }

    /// <summary>Creates the overlay's swap chain and records whether tearing is actually available.</summary>
    private WindowSwapChain CreateChain(RECT bounds)
    {
        var ctx = _ctx;
        var chain = new WindowSwapChain(ctx.Gpu, ctx.Overlay.Handle, bounds.Width, bounds.Height);
        if (ctx.AllowTearing && !chain.TearingSupported)
            ctx.Stats.SyncMode = SessionContext.Label(SyncMode.AllowTearing) + " (unsupported -> VRR)";
        else if (ctx.AllowTearing)
            ctx.Stats.SyncMode = SessionContext.Label(SyncMode.AllowTearing);
        return chain;
    }

    /// <summary>Ten times a second: is the overlay really where it should be?</summary>
    private void CheckOverlay()
    {
        var ctx = _ctx;
        if (ctx.Overlay.Verify() is string problem)
        {
            ctx.Stats.CountOverlayRepair(problem);
            if (ctx.Options.TraceEvents) Console.Error.WriteLine($"overlay: {problem}; corrected");
        }
    }

    private static bool Same(RECT a, RECT b) => a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    /// <summary>
    /// Writes the pacing row and uses DXGI frame statistics to check on which refresh our presents really became
    /// visible, i.e. whether the assumed lag is right. With <paramref name="refreshNumbered"/> false (the
    /// event-driven modes) the refreshes are not the unit the plan is made in, so only the shown rate is counted.
    /// </summary>
    private void Log(double tick, long refresh, string action, int lag, int late, QueuedFrame? frame, int queue,
        uint presentId, WindowSwapChain? chain, double period, bool refreshNumbered)
    {
        var ctx = _ctx;
        FrameStatistics s = default;
        bool hasStats = chain is not null && chain.TryGetFrameStatistics(out s);
        double syncTime = hasStats ? Qpc.FromTicks(s.SyncQPCTime) : 0;

        if (hasStats && s.PresentCount != _lastStatPresentCount && s.SyncQPCTime != 0)
        {
            // The statistics describe the newest present that reached the screen. They are read once per refresh,
            // so now and then two presents have reached it since the last reading: in order, one per refresh. As
            // many as both counters moved on were shown (two presents and one refresh: one of them was replaced).
            // Counting only the newest one made the shown rate look about 10% low in a browser at 200 Hz.
            uint presents = s.PresentCount - _lastStatPresentCount, refreshes = s.PresentRefreshCount - _lastStatPresentRefresh;
            int newlyShown = _lastStatPresentCount == 0 ? 1 : (int)Math.Min(Math.Min(presents, refreshes), 16);
            _lastStatPresentCount = s.PresentCount;
            _lastStatPresentRefresh = s.PresentRefreshCount;
            double newestShownAt = syncTime + ((long)s.PresentRefreshCount - s.SyncRefreshCount) * period;
            for (int back = newlyShown - 1; back >= 0; back--)
            {
                uint id = s.PresentCount - (uint)back;
                double at = newestShownAt - back * period;
                foreach (var entry in _presentRing)
                {
                    if (entry.PresentId != id || id == 0) continue;
                    if (entry.OverlayVisible && at - _lastDisplayedAt > 0.5 * period)
                    {
                        ctx.Stats.Displayed.Mark(at);
                        _lastDisplayedAt = at;
                    }
                    break;
                }
            }
            if (refreshNumbered)
            {
                foreach (var (id, planned, overlayVisible) in _presentRing)
                {
                    if (id != s.PresentCount || id == 0) continue;
                    // When did that present reach the screen, in our own refresh numbering?
                    double shownAt = newestShownAt;
                    long shown;
                    lock (ctx.Timing) shown = ctx.Clock.CountAt(shownAt + 0.25 * period);
                    int delta = (int)(shown - planned);
                    ctx.LastLagError = delta;
                    Interlocked.Increment(ref ctx.LagHistogram[Math.Clamp(delta, -2, 2) + 2]);

                    // The lag is a property of how the overlay is being composed and only changes when that does
                    // (composed <-> direct flip). Single early or late frames are jitter in the compositor's own
                    // timing; reacting to them would shift the whole schedule back and forth. So: change the lag
                    // only when nearly all of the last presents agree on the same error.
                    _lagWindow[_lagWindowNext] = (sbyte)Math.Clamp(delta, -3, 3);
                    _lagWindowNext = (_lagWindowNext + 1) % _lagWindow.Length;
                    if (_lagWindowCount < _lagWindow.Length) _lagWindowCount++;
                    if (delta != 0 && _lagWindowCount == _lagWindow.Length && ctx.CalibrateLag)
                    {
                        int agree = 0;
                        foreach (sbyte d in _lagWindow) if (d == delta) agree++;
                        if (agree >= _lagWindow.Length * 9 / 10)
                        {
                            lock (ctx.Timing) ctx.Scheduler.OnLagChanged(Math.Clamp(lag + delta, 1, 5));
                            _lagWindowCount = 0;
                        }
                    }
                    break;
                }
            }
        }

        ctx.Log?.Row(tick, refresh, action, frame?.Refresh ?? 0, frame is null ? "" : frame.Value.Kind == PlannedKind.Real ? "real" : "interp",
            frame?.FrameA ?? -1, frame?.FrameB ?? -1, frame?.T ?? 0, late, queue, ctx.Overlay.IsCloaked, lag, presentId,
            hasStats ? s.PresentCount : 0, hasStats ? s.PresentRefreshCount : 0, hasStats ? s.SyncRefreshCount : 0, syncTime);
    }

    internal static bool CanCover(in Capture.TargetState target, bool enabled, bool unownedTopmost)
        => target.Coverable && enabled && (!unownedTopmost || target.IsForeground);
}
