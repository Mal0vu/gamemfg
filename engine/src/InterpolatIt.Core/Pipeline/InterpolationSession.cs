using InterpolatIt.Core.Capture;
using InterpolatIt.Core.Gpu;
using InterpolatIt.Core.Inference;
using InterpolatIt.Core.Native;
using InterpolatIt.Core.Presentation;
using InterpolatIt.Timing;

namespace InterpolatIt.Core.Pipeline;

/// <summary>
/// One running "interpolate this window" session: owns the GPU device, the capture, the overlay and the two
/// worker threads (pipeline: capture -> analysis -> inference -> synthesis; presenter: paced presentation).
/// </summary>
public sealed partial class InterpolationSession : IDisposable
{
    private readonly SessionContext _ctx;
    private readonly Thread _pipelineThread, _presenterThread;
    private readonly PacingLog? _log;
    private bool _disposed;

    public EngineOptions Options { get; }
    public EngineStats Stats => _ctx.Stats;

    /// <summary>Raised (on a worker thread) when the session ends by itself: target closed, or a failure.</summary>
    public event Action<string>? Stopped;

    /// <summary>The on/off switch. Off cloaks the overlay at the next refresh and stops generating; capture and
    /// the compiled model stay loaded, so switching back on is immediate.</summary>
    public bool Enabled
    {
        get => _ctx.Enabled;
        set
        {
            _ctx.Enabled = value;
            if (!value) _ctx.Stats.State = EngineState.Bypass;
        }
    }

    /// <summary>Shows or hides the fps readout in the overlay.</summary>
    public bool HudVisible { get; set; }

    public bool IsRunning => !_ctx.Stop.IsCancellationRequested;
    public string? StopReason => _ctx.StopReason;

    private InterpolationSession(EngineOptions options)
    {
        Options = options;
        ValidateOptions(options);
        nint hwnd = options.TargetWindow;
        var tracker = new WindowTracker(hwnd);
        TargetState target = tracker.Poll();
        if (!target.Exists) throw new InvalidOperationException("The target window does not exist.");
        if (target.Minimized) throw new InvalidOperationException("The target window is minimised; restore it first.");
        if (target.Bounds.IsEmpty) throw new InvalidOperationException("The target window has no visible area.");

        Kernel32.OptOutOfPowerThrottling();
        double refreshPeriod = DisplayClock.MeasureRefreshPeriod(out bool measuredRefresh);
        var clock = new VBlankClock(refreshPeriod, measuredRefresh);
        // The presenter keeps verifying the measured lag with DXGI frame statistics.
        var scheduler = new GameScheduler(clock, options.Factor, lag: 1,
            targetFps: options.FollowDisplay ? null : options.ManualTargetFps, followDisplay: options.FollowDisplay)
        {
            Phase = Math.Clamp(options.PresentPhase, 0.05, 0.95),
            // Variable refresh / tearing output is not tied to the vblank grid: slots are spaced evenly in time.
            EventDriven = options.Sync != SyncMode.VSync,
        };
        var gpu = GpuDevice.Create(options.AdapterLuid);
        string gpuPriority = options.RaiseGpuPriority ? gpu.RaiseSchedulingPriority() : "not raised";
        // When the window's display hangs off another card, every frame crosses from inference to presentation.
        long? displayLuid = GpuDevice.DisplayAdapterLuidForWindow(hwnd);
        bool dualGpu = displayLuid is long display && display != GpuDevice.LuidToInt64(gpu.Adapter.Luid);
        OverlayWindow overlay;
        try
        {
            overlay = new OverlayWindow(hwnd, target.Bounds);
        }
        catch
        {
            gpu.Dispose();
            throw;
        }
        if (options.PacingLogPath is not null) _log = new PacingLog(options.PacingLogPath);
        _ctx = new SessionContext
        {
            Options = options,
            Gpu = gpu,
            Overlay = overlay,
            Tracker = tracker,
            Clock = clock,
            Scheduler = scheduler,
            Stats = new EngineStats
            {
                RefreshHz = measuredRefresh ? 1.0 / refreshPeriod : 0,
                RequestedTargetFps = options.FollowDisplay ? null : options.ManualTargetFps,
                FollowsDisplay = options.FollowDisplay,
                GpuPriority = gpuPriority,
                GpuName = gpu.Adapter.Description.Trim(),
                DualGpuOffload = dualGpu,
                RequestedFlowScalePercent = options.FlowScalePercent,
                SyncMode = SessionContext.Label(options.Sync),
            },
            Log = _log,
            Phase = Math.Clamp(options.PresentPhase, 0.05, 0.95),
            Sync = options.Sync,
            // Only vblank-paced presentation waits for the next vblank; the other modes use sync interval 0.
            SyncInterval = options.Sync == SyncMode.VSync ? (uint)Math.Clamp(options.SyncInterval, 0, 1) : 0,
            CalibrateLag = options.CalibrateLag,
        };
        _ctx.Enabled = options.StartEnabled;
        HudVisible = options.ShowHud;
        _hud = new Hud(gpu);
        _ctx.DrawHud = DrawHud;
        _ctx.StopRequested += () => Stopped?.Invoke(_ctx.StopReason ?? "stopped");

        _presenterThread = new Thread(new Presenter(_ctx).Run) { IsBackground = true, Name = "InterpolatIt presenter" };
        _pipelineThread = new Thread(PipelineMain) { IsBackground = true, Name = "InterpolatIt pipeline", Priority = ThreadPriority.AboveNormal };
    }

    /// <summary>
    /// Rejects option values that no run can honour. Separate from the constructor so the rules can be checked
    /// without a window or a card; a session calls it before it touches either.
    /// </summary>
    internal static void ValidateOptions(EngineOptions options)
    {
        if (!options.FollowDisplay && options.ManualTargetFps is int targetFps && targetFps is < PacingPolicy.MinManualTargetFps or > PacingPolicy.MaxManualTargetFps)
            throw new ArgumentOutOfRangeException(nameof(options), "Choose a supported manual frame rate.");
        if (options.FlowScalePercent is int scale && scale is < InferenceSizing.MinFlowScalePercent or > InferenceSizing.MaxFlowScalePercent)
            throw new ArgumentOutOfRangeException(nameof(options), "Choose a flow scale between 25 and 100 percent.");
    }

    /// <summary>Starts interpolating the target window. Throws when the window cannot be captured or covered.</summary>
    public static InterpolationSession Start(EngineOptions options)
    {
        var session = new InterpolationSession(options);
        session._presenterThread.Start();
        session._pipelineThread.Start();
        return session;
    }

    private readonly Hud _hud;
    private double _hudNextUpdate;

    /// <summary>
    /// Draws the fps readout into the back buffer. Runs on the presenter thread under the GPU lock, just before
    /// Present; the text is refreshed four times per second.
    /// </summary>
    private void DrawHud(WindowSwapChain chain)
    {
        if (!HudVisible) return;
        double now = Qpc.Now;
        if (now >= _hudNextUpdate)
        {
            _hudNextUpdate = now + 0.25;
            var s = _ctx.Stats;
            _hud.SetText(Hud.FpsLines(s.SourceFps, s.TargetFps, s.ActualFps), scale: chain.Height >= 1600 ? 3 : 2);
        }
        // Inside the client area of a normal window: below a title bar, clear of the rounded corner.
        _hud.Draw(chain.BackBuffer, chain.Width, chain.Height, 16, Math.Min(48, Math.Max(0, chain.Height - 82)));
    }

    /// <summary>Refreshes between a frame's own time on the glass and its copy in the overlay (delay line).</summary>
    private const int PassthroughDelay = 1;

    /// <summary>
    /// The refresh at which a captured frame is on the glass in the real window. The capture timestamp is that
    /// vblank (measured: the frame reaches us about 7 ms before its own timestamp on a 120 Hz display); half a
    /// period is added because our tick times trail the true vblank by the thread wake-up latency.
    /// </summary>
    internal static long GlassRefresh(VBlankClock clock, double captureTimestamp)
        => clock.CountAt(captureTimestamp + 0.5 * clock.Period);

    private void PipelineMain()
    {
        try
        {
            if (Options.Passthrough) RunPassthrough();
            else RunInterpolation();
        }
        catch (Exception e)
        {
            _ctx.RequestStop($"pipeline failed: {e.GetType().Name}: {e.Message}", failed: true);
        }
    }

    /// <summary>
    /// Delay line: every captured frame is shown unchanged in the overlay, one refresh after it is on the glass
    /// in the real window. That is the minimum: the frame arrives about a millisecond after DWM composed it and
    /// has to be presented in that same refresh interval. Exercises capture, the frame store, the overlay and
    /// the presenter without any inference.
    /// </summary>
    private void RunPassthrough()
    {
        var ctx = _ctx;
        using var color = new DisplayColorWatch(Options.TargetWindow);
        using var capture = new WgcCapture(ctx.Gpu, Options.TargetWindow, color.Current.Hdr || Options.ForceHdrCapture);
        using var store = new FrameStore(ctx.Gpu, realCapacity: 8, generatedCapacity: 1);
        WaitHandle[] handles = [capture.FrameSignal, ctx.Stop.Token.WaitHandle];
        long id = 0;
        double lastTime = double.NaN;
        ctx.Stats.Pacing = "passthrough";
        ctx.Stats.State = EngineState.Waiting;

        while (!ctx.Stop.IsCancellationRequested)
        {
            WaitHandle.WaitAny(handles, 100);
            if (capture.IsClosed) { ctx.RequestStop("the target window was closed"); break; }
            if (capture.TryAcquireLatest(out CapturedFrame? frame, out int poolDropped))
            {
                ctx.Stats.Arrived.Mark();
                ctx.Stats.CountPoolDropped(poolDropped);
            }
            using (frame)
            {
                if (frame is null) continue;
                FollowDisplayColor(color, capture, store);
                if (!ctx.Enabled) continue;
                int w = frame.ContentWidth, h = frame.ContentHeight;
                if (w != store.Width || h != store.Height)
                {
                    ctx.ContentWidth = ctx.ContentHeight = 0;
                    ctx.Queue.Clear();                      // no frame from the old textures may be left
                    store.Configure(w, h);
                    ctx.ContentWidth = w;
                    ctx.ContentHeight = h;
                    ctx.Stats.Width = w;
                    ctx.Stats.Height = h;
                }
                if (Qpc.Now - frame.Time > 0.1) continue;   // never display a frame from before the warm-up
                GpuFrame stored = store.StoreReal(frame, id);
                long refresh;
                double presentAt;
                lock (ctx.Timing)
                {
                    refresh = GlassRefresh(ctx.Clock, frame.Time) + PassthroughDelay;
                    presentAt = ctx.Clock.TimeOf(refresh);
                    ctx.Stats.DelayMs = Math.Max(0, ctx.Clock.TimeOf(refresh) - frame.Time) * 1000;
                }
                ctx.Queue.Enqueue(new QueuedFrame(refresh, stored, PlannedKind.Real, id, id, 0f, presentAt));
                ctx.Stats.Accepted.Mark();
                if (!double.IsNaN(lastTime) && frame.Time > lastTime)
                {
                    ctx.SourcePeriod = 0.9 * ctx.SourcePeriod + 0.1 * (frame.Time - lastTime);
                    ctx.Stats.SourceFps = 1.0 / ctx.SourcePeriod;
                }
                ctx.Stats.TargetFps = ctx.Stats.SourceFps;
                lastTime = frame.Time;
                id++;
            }
            _log?.Flush();
        }
        ctx.Queue.Clear();      // the presenter must not take a frame whose textures are about to go
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_ctx.Stop.IsCancellationRequested)
        {
            _ctx.Stats.State = EngineState.Stopped;
            _ctx.Stop.Cancel();
        }
        _presenterThread.Join();
        _pipelineThread.Join();
        _hud.Dispose();
        _ctx.Queue.Dispose();
        _ctx.Overlay.Dispose();
        _log?.Dispose();
        _ctx.Gpu.Dispose();
        _ctx.Stop.Dispose();
    }
}
