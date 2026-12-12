namespace InterpolatIt.Core.Pipeline;

/// <summary>How the overlay's presents relate to the display's refresh.</summary>
public enum SyncMode
{
    /// <summary>Present as soon as a frame is ready, without waiting for vblank: the panel follows the engine
    /// (G-Sync / FreeSync), so the output rate is not snapped to the refresh. Engine default.</summary>
    Vrr,

    /// <summary>Present as soon as a frame is ready with AllowTearing, so a frame is never held back for the
    /// next vblank. Lowest latency; the picture tears where it misses the scan-out.</summary>
    AllowTearing,

    /// <summary>Wait for vblank on every present (sync interval 1): deterministic pacing, the compositor's own
    /// timing decides when it lands, no tearing.</summary>
    VSync,
}

public sealed class EngineOptions
{
    /// <summary>The window to capture and cover.</summary>
    public required nint TargetWindow { get; init; }

    /// <summary>Requested multiplier: 2, 3 or 4.</summary>
    public int Factor { get; init; } = 2;

    /// <summary>Fixed output rate in frames per second, capped by the measured display rate. Null uses Factor.</summary>
    public int? ManualTargetFps { get; init; }

    /// <summary>Output at the display's own refresh rate, whatever the source's rate (ManualTargetFps and Factor are
    /// then not used).</summary>
    public bool FollowDisplay { get; init; } = false;

    /// <summary>Let the scheduler plan around scene cuts (a real frame instead of a smear across the cut).</summary>
    public bool DetectSceneChanges { get; init; } = false;

    public bool AutomaticProfile { get; init; }

    /// <summary>Delay line without AI: every captured frame is shown unchanged a fixed number of refreshes later.
    /// Used to verify capture, overlay alignment and pacing in isolation.</summary>
    public bool Passthrough { get; init; }

    /// <summary>Model id from rife-models.json.</summary>
    public string ModelId { get; init; } = "rife-v4.6";

    /// <summary>"nv", "dml", "cpu" ... or null for the best available backend.</summary>
    public string? BackendId { get; init; }

    public string? ModelsDirectory { get; init; }
    public string? CacheDirectory { get; init; }

    /// <summary>Direct3D adapter for capture, inference and presentation. Null picks the high-performance one.</summary>
    public long? AdapterLuid { get; init; }

    /// <summary>Folder with the TensorRT libraries, or null to use <see cref="BackendId"/> only.</summary>
    public string? TensorRtDirectory { get; init; }

    /// <summary>Refuse to run parts of the network on the CPU.</summary>
    public bool StrictGpu { get; init; }

    /// <summary>Per-refresh CSV log of what the presenter did (verification and tuning).</summary>
    public string? PacingLogPath { get; init; }

    /// <summary>Draw the fps readout in the overlay from the start.</summary>
    public bool ShowHud { get; init; }

    /// <summary>Start with interpolation switched on.</summary>
    public bool StartEnabled { get; init; } = true;

    /// <summary>Largest inference resolution in pixels (width x height); the governor never goes above it.</summary>
    public int MaxInferencePixels { get; init; } = 1280 * 704;

    /// <summary>Optical-flow scale as a percent of the window's resolution. Null lets the profile and the
    /// automatic budget decide; 25..100 (see <see cref="Inference.InferenceSizing.MinFlowScalePercent"/>) fixes the
    /// flow's size and turns the automatic budget off.</summary>
    public int? FlowScalePercent { get; init; }

    /// <summary>Where inside a refresh interval frames are presented (0 = at the compositor tick, 1 = at the next).</summary>
    public double PresentPhase { get; init; } = 0.5;

    /// <summary>How frames are synchronised with the display: variable refresh (the default, best for games),
    /// tearing (lowest latency) or fixed vblank pacing. See <see cref="SyncMode"/>.</summary>
    public SyncMode Sync { get; init; } = SyncMode.Vrr;

    /// <summary>DXGI sync interval for the overlay's presents: 1 (takes effect at the next vblank; deterministic,
    /// the default) or 0 (available to the compositor at once; which composition it lands in then depends on
    /// the compositor's own timing). Only used when <see cref="Sync"/> is <see cref="SyncMode.VSync"/>; the other
    /// modes always present with sync interval 0.</summary>
    public int SyncInterval { get; init; } = 1;

    /// <summary>Let the engine correct its present-to-glass lag from DXGI frame statistics.</summary>
    public bool CalibrateLag { get; init; } = true;

    /// <summary>Write the pipeline's decisions (frames accepted or dropped, plan changes) to standard error,
    /// one line each. Diagnostics only.</summary>
    public bool TraceEvents { get; init; }

    /// <summary>Diagnostics: capture 16-bit frames (as for a display in HDR) whatever the display, to check the
    /// conversion back to 8 bits on an SDR display, where the result must equal an 8-bit capture.</summary>
    public bool ForceHdrCapture { get; init; }

    /// <summary>Diagnostics: write a few in-between frames together with the two real frames they were made
    /// from (PNG) into this folder, once the session has been interpolating for a few seconds.</summary>
    public string? DumpFramesDirectory { get; init; }

    /// <summary>Ask the GPU scheduler to run the engine's work ahead of other applications' (see
    /// <see cref="Gpu.GpuDevice.RaiseSchedulingPriority"/>). On by default: the presents must not queue behind
    /// other work on the card.</summary>
    public bool RaiseGpuPriority { get; init; } = true;
}

public enum EngineState
{
    Starting,       // creating capture, overlay, model session
    Waiting,        // running, but nothing to show: source idle, or target not coverable
    Interpolating,  // generated frames are on screen
    Bypass,         // switched off by the user
    Stopped,
    Failed,
}
