using InterpolatIt.Core.Native;
using InterpolatIt.Timing;

namespace InterpolatIt.Core.Pipeline;

/// <summary>Counts events and reports their rate over the last second. Safe for one writer and many readers.</summary>
public sealed class RateMeter
{
    private readonly double[] _times = new double[512];
    private long _count;

    public long Total => Interlocked.Read(ref _count);

    public void Mark() => Mark(Qpc.Now);

    public void Mark(double now)
    {
        long n = Interlocked.Read(ref _count);
        _times[n & 511] = now;
        Interlocked.Exchange(ref _count, n + 1);
    }

    /// <summary>Events per second over the last <paramref name="window"/> seconds.</summary>
    public double Rate(double window = 1.0)
    {
        long n = Interlocked.Read(ref _count);
        if (n < 2) return 0;
        double now = Qpc.Now;
        int inWindow = 0;
        double newest = _times[(n - 1) & 511];
        double oldest = newest;
        for (long i = n - 1; i >= Math.Max(0, n - 512); i--)
        {
            double t = _times[i & 511];
            if (now - t > window) break;
            inWindow++;
            oldest = t;
        }
        if (inWindow < 2) return 0;
        double span = newest - oldest;
        return span > 0 ? (inWindow - 1) / span : 0;
    }
}

/// <summary>Live numbers of a running session; all members can be read from any thread.</summary>
public sealed class EngineStats
{
    public RateMeter Arrived { get; } = new();          // frames delivered by the capture
    public RateMeter Accepted { get; } = new();         // frames accepted into the source timeline
    public RateMeter Presented { get; } = new();        // successful output presents
    internal RateMeter Displayed { get; } = new();      // distinct display refreshes confirmed by DXGI
    public RateMeter Generated { get; } = new();        // interpolated frames rendered

    private long _poolDropped, _late, _misses, _stale, _cuts, _reanchors;

    /// <summary>Frames the capture pool had to throw away because a newer one had already arrived.</summary>
    public long PoolDropped => Interlocked.Read(ref _poolDropped);
    internal void CountPoolDropped(int n)
    {
        if (n > 0) Interlocked.Add(ref _poolDropped, n);
    }

    private long _overlayRepairs;

    /// <summary>Times the overlay window was found hidden, cloaked or underneath its target and was put right.</summary>
    public long OverlayRepairs => Interlocked.Read(ref _overlayRepairs);
    internal void CountOverlayRepair(string problem)
    {
        Interlocked.Increment(ref _overlayRepairs);
        LastOverlayProblem = problem;
    }

    /// <summary>What was wrong with the overlay the last time it had to be put right.</summary>
    public string? LastOverlayProblem { get; private set; }

    public long LatePresents => Interlocked.Read(ref _late);
    public long Misses => Interlocked.Read(ref _misses);
    public long StaleDropped => Interlocked.Read(ref _stale);
    public long SceneCuts => Interlocked.Read(ref _cuts);

    /// <summary>Times the plan started over from a new anchor frame (stall, resize, mode change).</summary>
    public long Reanchors => Interlocked.Read(ref _reanchors);

    internal void CountLate() => Interlocked.Increment(ref _late);
    internal void CountMiss() => Interlocked.Increment(ref _misses);
    internal void CountStale(int n) => Interlocked.Add(ref _stale, n);
    internal void CountCut() => Interlocked.Increment(ref _cuts);
    internal void CountReanchor() => Interlocked.Increment(ref _reanchors);

    /// <summary>Effective output rate the engine is aiming for; 0 when idle.</summary>
    public double TargetFps { get; internal set; }

    /// <summary>Requested manual rate, or null when pacing uses a source multiplier.</summary>
    public int? RequestedTargetFps { get; internal set; }

    /// <summary>The source window's display is in HDR: frames are captured in 16 bits and scaled back to SDR.</summary>
    public bool Hdr { get; internal set; }

    /// <summary>Windows' "SDR content brightness" of that display in nits; 0 when it is not in HDR.</summary>
    public double SdrWhiteNits { get; internal set; }

    /// <summary>The output follows the display's refresh rate (see <see cref="EngineOptions.FollowDisplay"/>).</summary>
    public bool FollowsDisplay { get; internal set; }

    /// <summary>Why the output runs below the display's rate although it was asked to follow it; null otherwise.</summary>
    public string? TargetNote { get; internal set; }

    /// <summary>The measured display refresh rate is below the requested manual rate.</summary>
    public bool TargetFpsLimited => RequestedTargetFps is int requested && RefreshHz > 0 &&
        PacingPolicy.IsManualTargetLimited(requested, 1.0 / RefreshHz);

    /// <summary>Measured source rate; 0 when unknown.</summary>
    public double SourceFps { get; internal set; }

    /// <summary>Measured display refresh rate, or zero when no measurement is available.</summary>
    public double RefreshHz { get; internal set; }
    public double DelayMs { get; internal set; }
    public double InferenceMs { get; internal set; }

    /// <summary>Refreshes between a frame's present and its own refresh on the glass.</summary>
    public int Lag { get; internal set; } = 1;

    public string Pacing { get; internal set; } = "";
    public string Backend { get; internal set; } = "";

    /// <summary>How presents are synchronised with the display, as shown to the user: "VRR (event-driven)",
    /// "AllowTearing", "AllowTearing (unsupported -> VRR)" or "VSync". Empty before the presenter starts.</summary>
    public string SyncMode { get; internal set; } = "";

    /// <summary>The network reads the analysed frame and writes the field on the card: nothing travels through the host.</summary>
    public bool ZeroCopy { get => _zeroCopy; internal set => _zeroCopy = value; }
    private volatile bool _zeroCopy;

    /// <summary>Why the TensorRT path still copies through the host, or null when there is nothing to explain.</summary>
    public string? ZeroCopyNote { get => _zeroCopyNote; internal set => _zeroCopyNote = value; }
    private volatile string? _zeroCopyNote;

    /// <summary>What is being prepared while playback already runs, if anything.</summary>
    public string? Preparation { get => _preparation; internal set => _preparation = value; }
    private volatile string? _preparation;

    /// <summary>Why a requested TensorRT is not used.</summary>
    public string? TensorRtProblem { get => _tensorRtProblem; internal set => _tensorRtProblem = value; }
    private volatile string? _tensorRtProblem;
    public string Model { get; internal set; } = "";
    public string GpuPriority { get; internal set; } = "";

    /// <summary>Name of the card inference runs on (Direct3D's adapter description).</summary>
    public string GpuName { get; internal set; } = "";

    /// <summary>The display showing the target window is driven by another card than the one inference runs on:
    /// every generated frame crosses from one card to the other (dual-GPU offload).</summary>
    public bool DualGpuOffload { get; internal set; }

    public int InferenceWidth { get; internal set; }
    public int InferenceHeight { get; internal set; }

    /// <summary>Optical-flow scale the user asked for, or null when the profile and budget decide.</summary>
    public int? RequestedFlowScalePercent { get; internal set; }

    /// <summary>Optical-flow scale the session actually runs at, in percent of the window's resolution.</summary>
    public int FlowScalePercent { get; internal set; }
    public int Width { get; internal set; }
    public int Height { get; internal set; }
    public EngineState State { get; internal set; } = EngineState.Starting;
    public string? Message { get; internal set; }

    /// <summary>Share of the picture that changes strongly from one accepted frame to the next (running average).</summary>
    public double StrongChange { get; internal set; }

    /// <summary>Overlay frames per second observed in DXGI frame statistics, or zero without recent confirmation.</summary>
    public double ActualFps => Displayed.Rate();

    /// <summary>One line with the counters that explain how a session is going (for logs).</summary>
    public string Diagnostics()
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        string sync = SyncMode.Length > 0 ? SyncMode : "sync unknown";
        string flow = InferenceWidth > 0 && FlowScalePercent > 0
            ? $" | flow {FlowScalePercent}% ({InferenceWidth}x{InferenceHeight})" : "";
        return string.Create(invariant,
            $"{Width}x{Height} | per s: arrived {Arrived.Rate():F0} accepted {Accepted.Rate():F0} generated {Generated.Rate():F0} presented {Presented.Rate():F0} shown {ActualFps:F0} | " +
            $"dropped: pool {PoolDropped} | late {LatePresents} stale {StaleDropped} miss {Misses} | " +
            $"cuts {SceneCuts} anchors {Reanchors} overlay-repairs {OverlayRepairs}{(LastOverlayProblem is null ? "" : $" ({LastOverlayProblem})")} | change {StrongChange:P0} | " +
            $"{sync} | {Model} {Pacing}{flow}{(DualGpuOffload ? " | dual-gpu" : "")}{(Hdr ? $" | HDR, SDR white {SdrWhiteNits:F0} nits" : "")}{(TargetNote is string note ? " | " + note : "")}" +
            $"{(ZeroCopy ? " | zero-copy" : ZeroCopyNote is string zc ? " | host-copy (" + zc + ")" : "")}");
    }
}
