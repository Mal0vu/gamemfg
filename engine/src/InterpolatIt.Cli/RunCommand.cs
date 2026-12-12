using System.Globalization;
using InterpolatIt.Core.Capture;
using InterpolatIt.Core.Gpu;
using InterpolatIt.Core.Inference;
using InterpolatIt.Core.Native;
using InterpolatIt.Core.Pipeline;

namespace InterpolatIt.Cli;

/// <summary>Runs a session on a window and prints one status line per second.</summary>
internal static class RunCommand
{
    public static int Run(Args a)
    {
        // The arguments are checked before the desktop is: a mistake in a script has to be reported as such even
        // when no window can be captured right now.
        SyncMode sync = ParseSync(a.Get("sync"));
        int? flowScalePercent = FlowScale(a.Get("flow-scale"));
        var cards = GpuDevice.List();
        string? gpuArg = a.Get("gpu");
        // A selector that names no card is a typo in a script: say so instead of quietly using the default one.
        // "auto", "secondary" and "offload" are keywords, not card names.
        bool gpuNamed = !string.IsNullOrWhiteSpace(gpuArg)
            && !gpuArg.Equals("auto", StringComparison.OrdinalIgnoreCase)
            && !gpuArg.Equals("secondary", StringComparison.OrdinalIgnoreCase)
            && !gpuArg.Equals("offload", StringComparison.OrdinalIgnoreCase);
        var card = GpuDevice.ResolveAdapter(cards, gpuArg);
        if (gpuNamed && card is null) throw new ArgumentException($"No graphics card matches --gpu '{gpuArg}'.");

        var window = a.Has("foreground")
            ? WindowEnumerator.GetForegroundCapturableWindow()
              ?? throw new ArgumentException("the foreground window cannot be captured (bring the game to the front, or use --title)")
            : Program.ResolveWindow(a);
        double seconds = a.GetDouble("seconds", 0);
        bool quiet = a.Has("quiet");
        var options = new EngineOptions
        {
            TargetWindow = window.Handle,
            Factor = a.GetInt("factor", 2),
            FollowDisplay = string.Equals(a.Get("target-fps"), "display", StringComparison.OrdinalIgnoreCase),
            ManualTargetFps = int.TryParse(a.Get("target-fps"), out int targetFps) ? targetFps : null,
            MaxInferencePixels = a.GetInt("max-pixels", 1280 * 704),
            FlowScalePercent = flowScalePercent,
            AdapterLuid = card?.Luid,
            Passthrough = a.Has("passthrough"),
            ModelId = a.Get("model") ?? "rife-v4.6",
            BackendId = a.Get("backend"),
            PacingLogPath = a.Get("log"),
            ShowHud = a.Has("hud"),
            PresentPhase = a.GetDouble("phase", 0.5),
            Sync = sync,
            SyncInterval = sync == SyncMode.VSync ? 1 : 0,
            CalibrateLag = !a.Has("no-calibrate"),
            RaiseGpuPriority = !a.Has("no-gpu-priority"),
            TraceEvents = a.Has("trace"),
            DumpFramesDirectory = a.Get("dump-frames"),
            ForceHdrCapture = a.Has("force-16bit"),
            TensorRtDirectory = a.Get("tensorrt"),
            CacheDirectory = a.Get("cache"),
        };

        using var done = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };
        Console.WriteLine($"target: {window}");
        var color = DisplayColor.Of(window.Handle);
        Console.WriteLine(color.Hdr ? $"color : HDR, SDR content {color.SdrWhiteNits:F0} nits (16-bit capture, scaled by {color.CaptureScale:F3})" : "color : SDR (8-bit capture)");

        InterpolationSession session;
        try
        {
            session = InterpolationSession.Start(options);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentOutOfRangeException or NotSupportedException or FileNotFoundException or DirectoryNotFoundException)
        {
            Console.Error.WriteLine("error: " + e.Message);
            return 1;
        }

        using (session)
        {
            session.Stopped += _ => done.Set();
            double start = Qpc.Now;
            var s = session.Stats;
            Console.WriteLine($"gpu   : {s.GpuName}{(s.DualGpuOffload ? "  dual-gpu offload" : "")}");
            Console.WriteLine($"gpu   : scheduling {s.GpuPriority}");
            if (s.SyncMode.Length > 0) Console.WriteLine($"sync  : {s.SyncMode}");
            bool inputChecked = false;
            double toggleEvery = a.GetDouble("toggle-every", 0), nextToggle = toggleEvery;
            double hudEvery = a.GetDouble("hud-every", 0), nextHud = hudEvery;
            while (!done.Wait(1000))
            {
                double elapsed = Qpc.Now - start;
                if (toggleEvery > 0 && elapsed >= nextToggle)
                {
                    session.Enabled = !session.Enabled;         // what the on/off hotkey does
                    nextToggle += toggleEvery;
                    Console.WriteLine($"toggle: interpolation {(session.Enabled ? "ON" : "OFF")}");
                }
                if (hudEvery > 0 && elapsed >= nextHud)
                {
                    session.HudVisible = !session.HudVisible;   // what the readout hotkey does
                    nextHud += hudEvery;
                    Console.WriteLine($"toggle: fps readout {(session.HudVisible ? "shown" : "hidden")}");
                }
                if (!inputChecked && elapsed >= 3 && s.State is EngineState.Interpolating or EngineState.Bypass && s.ActualFps > 0)
                {
                    // Which window gets a mouse click in the middle of the covered area? It must be the target
                    // (or one of its children), not the overlay that is drawn over it.
                    inputChecked = true;
                    var b = window.Bounds;
                    if (InterpolatIt.Core.Native.Dwm.TryGetExtendedFrameBounds(window.Handle, out RECT now)) b = now;
                    nint hit = User32.WindowFromPoint(new POINT { X = (b.Left + b.Right) / 2, Y = (b.Top + b.Bottom) / 2 });
                    nint root = User32.GetAncestor(hit, User32.GA_ROOT);
                    Console.WriteLine(root == window.Handle
                        ? "input : a click on the covered area goes to the target window (click-through ok)"
                        : "input : a click on the covered area would go to another window, NOT the target (is something on top of it?)");
                }
                if (!quiet)
                {
                    // How the picture reaches the network: on the card, or through the host as a fallback.
                    string copyMode = s.ZeroCopy ? "  zero-copy"
                        : s.Backend.StartsWith("TensorRT", StringComparison.Ordinal) ? "  host-copy" : "";
                    Console.WriteLine($"{elapsed,5:F0}s {s.State,-13} game {s.SourceFps,6:F2} fps  target {s.TargetFps,6:F2}  output {s.ActualFps,6:F2}  " +
                                      $"arriving {s.Arrived.Rate(),6:F1}  delay {s.DelayMs,5:F1} ms  lag {s.Lag}  late {s.LatePresents}  stale {s.StaleDropped}  " +
                                      $"miss {s.Misses}  pool {s.PoolDropped}  {s.Pacing}" +
                                      (s.InferenceMs > 0 ? $"  ai {s.InferenceMs:F1} ms  flow {s.FlowScalePercent}% ({s.InferenceWidth}x{s.InferenceHeight})" : "") + copyMode);
                }
                if (seconds > 0 && elapsed >= seconds) break;
            }
            Console.WriteLine($"summary: presented {s.Presented.Total}, arrived {s.Arrived.Total}, accepted {s.Accepted.Total}, generated {s.Generated.Total}, " +
                              $"late {s.LatePresents}, stale {s.StaleDropped}, misses {s.Misses}, pool dropped {s.PoolDropped}, " +
                              $"cuts {s.SceneCuts}, re-anchors {s.Reanchors}, overlay repairs {s.OverlayRepairs}{(s.LastOverlayProblem is null ? "" : $" ({s.LastOverlayProblem})")}, lag {s.Lag}, " +
                              (s.ZeroCopy ? "zero-copy" : s.ZeroCopyNote is string why ? $"host copy ({why})" : "host copy"));
            if (session.StopReason is string reason) Console.WriteLine("stopped: " + reason);
            return s.State == EngineState.Failed ? 1 : 0;
        }
    }

    /// <summary>
    /// <c>--sync vrr|tearing|vsync</c> says how generated frames reach the screen. The older <c>--sync 0|1</c> still
    /// works (0: present at once with tearing allowed, 1: wait for the refresh). Missing means VRR, the game default;
    /// any other value is a typo and an error, so it cannot quietly fall back to a different mode.
    /// </summary>
    private static SyncMode ParseSync(string? value) => value?.ToLowerInvariant() switch
    {
        null => SyncMode.Vrr,
        "vrr" => SyncMode.Vrr,
        "tearing" or "0" => SyncMode.AllowTearing,
        "vsync" or "1" => SyncMode.VSync,
        _ => throw new ArgumentException($"--sync must be vrr, tearing, vsync, 0, or 1, not '{value}'."),
    };

    /// <summary>
    /// <c>--flow-scale auto|25..100</c>: the optical-flow resolution as a percent of the window, or null when the
    /// profile and the automatic budget decide. A value outside the range the engine accepts is an error.
    /// </summary>
    private static int? FlowScale(string? value)
    {
        if (value is null || value.Length == 0 || value.Equals("auto", StringComparison.OrdinalIgnoreCase)) return null;
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int percent) &&
            percent is >= InferenceSizing.MinFlowScalePercent and <= InferenceSizing.MaxFlowScalePercent)
            return percent;
        throw new ArgumentException(
            $"--flow-scale must be auto or between {InferenceSizing.MinFlowScalePercent} and {InferenceSizing.MaxFlowScalePercent}, not '{value}'");
    }
}
