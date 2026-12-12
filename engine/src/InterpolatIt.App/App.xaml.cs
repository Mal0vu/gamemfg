using System.Globalization;
using System.Windows;
using System.Windows.Threading;

namespace InterpolatIt.App;

/// <summary>
/// Command-line options, all optional and meant for unattended checks of the application itself:
/// <c>--start-on-title TEXT</c> starts on the first window whose title contains TEXT,
/// <c>--factor N</c> / <c>--model ID</c> / <c>--profile TAG</c> override the saved choices for this run,
/// <c>--flow-scale auto|25..100</c> fixes the optical-flow scale or leaves it automatic,
/// <c>--gpu auto|secondary|index|name</c> chooses the graphics card,
/// <c>--sync vrr|tearing|vsync</c> overrides the saved presentation mode,
/// <c>--no-gpu-priority</c> leaves the GPU scheduler's priority alone,
/// <c>--log FILE</c> writes a status line per second, <c>--exit-after SECONDS</c> closes the application.
/// </summary>
public sealed record StartupOptions(string? StartOnTitle, string? LogPath, double ExitAfter, int Factor, string? Model)
{
    /// <summary><c>--pacing-log FILE</c>: the engine's per-refresh log (numbers only), one file per start.</summary>
    public string? PacingLogPath { get; init; }
    public int? TargetFps { get; init; }

    /// <summary><c>--target-fps display</c>: output at the display's refresh rate.</summary>
    public bool FollowDisplay { get; init; }
    public string? Profile { get; init; }
    public string? Engine { get; init; }

    /// <summary><c>--sync vrr|tearing|vsync</c>: how generated frames reach the screen for this run. Case does not
    /// matter; anything else leaves the saved choice in place.</summary>
    public string? Sync { get; init; }

    /// <summary><c>--flow-scale auto|25..100</c>: optical-flow resolution for this run, or null (the automatic
    /// choice) when "auto" or an unusable value was given.</summary>
    public int? FlowScalePercent { get; init; }

    /// <summary><c>--flow-scale</c> was given as "auto" or as a usable percent: the run overrides the saved
    /// choice, also when it asks for the automatic one. False when the option is missing or malformed.</summary>
    public bool FlowScaleExplicit { get; init; }

    /// <summary><c>--gpu auto|secondary|index|name</c>: the card this run should use, or null for automatic.</summary>
    public string? Gpu { get; init; }

    /// <summary><c>--no-gpu-priority</c>: leave the GPU scheduler's priority alone for this run.</summary>
    public bool NoGpuPriority { get; init; }

    public int DiagnosticInterval { get; init; } = 1;

    /// <summary><c>--hud</c>: start with the fps readout drawn in the covered window.</summary>
    public bool Hud { get; init; }

    /// <summary><c>--no-settings</c>: start from the defaults and save nothing (a check must not depend on, or
    /// change, what the user chose last time).</summary>
    public bool NoSettings { get; init; }

    /// <summary><c>--render-windows FOLDER</c>: draw the main window and the About window into PNG files
    /// without showing them anywhere, then exit. For looking at the layout from a script.</summary>
    public string? RenderWindowsTo { get; init; }

    /// <summary><c>--benchmark [dml|tensorrt]</c>: runs the benchmark at start (all engines unless one is named).</summary>
    public string? Benchmark { get; init; }

    /// <summary>Nobody is watching: an error is logged and ends the run instead of waiting in a message box.</summary>
    public bool Unattended => ExitAfter > 0;

    public static StartupOptions Parse(string[] args)
    {
        string? Value(string name)
        {
            int i = Array.FindIndex(args, a => a.Equals("--" + name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        double.TryParse(Value("exit-after"), NumberStyles.Float, CultureInfo.InvariantCulture, out double exitAfter);
        int.TryParse(Value("factor"), out int factor);
        int.TryParse(Value("target-fps"), out int targetFps);
        int.TryParse(Value("log-interval"), out int diagnosticInterval);
        int.TryParse(Value("flow-scale"), out int flowScale);
        int? flowScalePercent = flowScale is >= InterpolatIt.Core.Inference.InferenceSizing.MinFlowScalePercent
            and <= InterpolatIt.Core.Inference.InferenceSizing.MaxFlowScalePercent ? flowScale : null;
        return new StartupOptions(Value("start-on-title"), Value("log"), exitAfter, factor, Value("model"))
        {
            PacingLogPath = Value("pacing-log"),
            TargetFps = targetFps > 0 ? targetFps : null,
            FollowDisplay = string.Equals(Value("target-fps"), "display", StringComparison.OrdinalIgnoreCase),
            Profile = Value("profile"),
            Engine = Value("engine"),
            Sync = SyncTag(Value("sync")),
            FlowScalePercent = flowScalePercent,
            // "auto" and a usable percent both mean the run decides: only a missing or unusable value leaves the
            // saved choice alone.
            FlowScaleExplicit = string.Equals(Value("flow-scale"), "auto", StringComparison.OrdinalIgnoreCase) || flowScalePercent is not null,
            Gpu = Value("gpu"),
            NoGpuPriority = args.Any(a => a.Equals("--no-gpu-priority", StringComparison.OrdinalIgnoreCase)),
            DiagnosticInterval = Math.Clamp(diagnosticInterval, 1, 60),
            Hud = args.Any(a => a.Equals("--hud", StringComparison.OrdinalIgnoreCase)),
            NoSettings = args.Any(a => a.Equals("--no-settings", StringComparison.OrdinalIgnoreCase)),
            RenderWindowsTo = Value("render-windows"),
            Benchmark = args.Contains("--benchmark", StringComparer.OrdinalIgnoreCase)
                ? Value("benchmark") is string only && !only.StartsWith("--", StringComparison.Ordinal) ? only : "all" : null,
        };
    }

    /// <summary>The saved spelling of a sync mode, or null when the text is not one of them. The older
    /// <c>--sync 0|1</c> stays accepted (0: tearing at once, 1: wait for the refresh), as on the command line.</summary>
    private static string? SyncTag(string? value) => value?.ToLowerInvariant() switch
    {
        "vrr" => "vrr",
        "tearing" or "0" => "tearing",
        "vsync" or "1" => "vsync",
        _ => null,
    };
}

public partial class App : Application
{
    public static StartupOptions Options { get; private set; } = new(null, null, 0, 0, null);

    protected override void OnStartup(StartupEventArgs e)
    {
        // --benchmark-pattern: this process is only the benchmark's test film (started by the benchmark itself).
        int pattern = Array.FindIndex(e.Args, a => a.Equals("--benchmark-pattern", StringComparison.OrdinalIgnoreCase));
        if (pattern >= 0)
        {
            nint near = pattern + 1 < e.Args.Length && long.TryParse(e.Args[pattern + 1], out long handle) ? (nint)handle : 0;
            int parent = pattern + 2 < e.Args.Length && int.TryParse(e.Args[pattern + 2], out int id) ? id : 0;
            int code = InterpolatIt.Core.Benchmark.BenchmarkPattern.Run(near, parent, window =>
            {
                Console.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"window {(long)window}"));
                Console.Out.Flush();
            });
            Environment.Exit(code);
        }

        // Numbers are shown and logged the same way everywhere (the readout drawn in the target window has a
        // bitmap font with a decimal point only).
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        Options = StartupOptions.Parse(e.Args);
        DispatcherUnhandledException += OnUnhandledException;
        base.OnStartup(e);
    }

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (Options.LogPath is string log)
        {
            try { System.IO.File.AppendAllText(log, $"unhandled {e.Exception}\n"); } catch (System.IO.IOException) { }
        }
        e.Handled = true;
        if (Options.Unattended)
        {
            Current.Shutdown(1);        // a message box would wait for nobody
            return;
        }
        MessageBox.Show(e.Exception.Message, "AI Game Frame Generator", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
