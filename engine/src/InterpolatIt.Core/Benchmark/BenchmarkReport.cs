using System.Globalization;
using System.Text;
using InterpolatIt.Core.Pipeline;

namespace InterpolatIt.Core.Benchmark;

/// <summary>What one engine did with the benchmark film. Rates are averages over the measured time.</summary>
public sealed record BenchmarkStage(string Engine, string Model)
{
    /// <summary>Why the stage has no measurement (the engine is not installed, failed, ...), or null.</summary>
    public string? Problem { get; init; }

    public int InferenceWidth { get; init; }
    public int InferenceHeight { get; init; }
    public double InferenceMs { get; init; }
    public double InferenceMsP95 { get; init; }
    public double SourceFps { get; init; }
    public double TargetFps { get; init; }
    public double PresentedFps { get; init; }
    public double ShownFps { get; init; }
    public double GeneratedFps { get; init; }
    public double DelayMs { get; init; }

    /// <summary>Frames shown one or more refreshes after their slot, and frames dropped before or at presentation.</summary>
    public long Late { get; init; }
    public long Dropped { get; init; }
    public long Reanchors { get; init; }
    public double MeasuredSeconds { get; init; }

    /// <summary>Board-wide readings (NVIDIA only), or null where the driver gives none.</summary>
    public double? GpuLoadPercent { get; init; }
    public double? VramMiB { get; init; }

    /// <summary>Seconds the engine needed before it ran (TensorRT compiles once per card and size), or null.</summary>
    public double? PreparationSeconds { get; init; }

    public bool Measured => Problem is null && MeasuredSeconds > 0;

    /// <summary>The engine the app plays films with on this computer, with its present settings.</summary>
    public bool UsedForPlayback { get; init; }

    public string Label => UsedForPlayback ? $"{Engine} (used for playback)" : Engine;

    /// <summary>In-between frames per second the card could compute at this size, from the inference time alone.</summary>
    public double CapacityFps => InferenceMs > 0 ? 1000 / InferenceMs : 0;
}

/// <summary>A finished benchmark: the computer it ran on and what each engine did.</summary>
public sealed record BenchmarkReport(string AppVersion, string Windows, string Gpu, string Driver, int VramMiB,
    string Display, int WindowWidth, int WindowHeight, DateTime TakenUtc, IReadOnlyList<BenchmarkStage> Stages)
{
    public const string Repository = "https://github.com/bozsi-debug/AiFrameGenerator";

    /// <summary>GitHub refuses longer addresses; the issue text is cut to fit well below this.</summary>
    private const int MaxIssueUriLength = 7500;

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private static string F(double value, string format) => value.ToString(format, Invariant);

    public string Title => $"Benchmark: {Gpu}";

    /// <summary>The result as the application shows it.</summary>
    public string ToText()
    {
        var text = new StringBuilder();
        text.AppendLine($"{Gpu}  ·  {VramMiB / 1024.0:F0} GB  ·  driver {Driver}");
        text.AppendLine($"{Display}  ·  Windows {Windows}  ·  app {AppVersion}");
        text.AppendLine($"Test film {WindowWidth} × {WindowHeight} at {F(BenchmarkPattern.FramesPerSecond, "0")} FPS");
        foreach (var stage in Stages)
        {
            text.AppendLine();
            text.AppendLine($"{stage.Label}  ·  {stage.Model}");
            if (!stage.Measured)
            {
                text.AppendLine($"  {stage.Problem ?? "not measured"}");
                continue;
            }
            text.AppendLine($"  AI time per frame {F(stage.InferenceMs, "0.0")} ms (95 % under {F(stage.InferenceMsP95, "0.0")} ms) at {stage.InferenceWidth} × {stage.InferenceHeight}"
                            + $"  ·  room for about {F(stage.CapacityFps, "0")} in-between frames per second");
            text.AppendLine($"  Output {F(stage.ShownFps, "0.#")} FPS shown of {F(stage.TargetFps, "0.#")} FPS target  ·  {F(stage.GeneratedFps, "0.#")} generated per second");
            text.AppendLine($"  {stage.Late} late, {stage.Dropped} dropped, {stage.Reanchors} resyncs in {F(stage.MeasuredSeconds, "0")} s  ·  video delay {F(stage.DelayMs, "0")} ms");
            var extra = new List<string>();
            if (stage.GpuLoadPercent is double load) extra.Add($"GPU load {F(load, "0")} %");
            if (stage.VramMiB is double vram) extra.Add($"VRAM in use {F(vram, "#,0")} MiB (whole card)");
            if (stage.PreparationSeconds is double prepared) extra.Add($"prepared in {F(prepared, "0")} s");
            if (extra.Count > 0) text.AppendLine("  " + string.Join("  ·  ", extra));
        }
        return text.ToString().TrimEnd();
    }

    /// <summary>The result as a GitHub issue body: a table, and the system in one line.</summary>
    public string ToMarkdown()
    {
        var md = new StringBuilder();
        md.AppendLine($"**{Gpu}**, {VramMiB / 1024.0:F0} GB, driver {Driver}  ");
        md.AppendLine($"{Display}, Windows {Windows}, app {AppVersion}  ");
        md.AppendLine($"Test film {WindowWidth} × {WindowHeight}, {F(BenchmarkPattern.FramesPerSecond, "0")} FPS");
        md.AppendLine();
        md.AppendLine("| Engine | Model | AI ms (p95) | Inference size | Room (FPS) | Target | Shown | Late | Dropped | Resyncs | GPU load | VRAM MiB | Prepared |");
        md.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var s in Stages)
        {
            if (!s.Measured)
            {
                md.AppendLine($"| {s.Label} | {s.Model} | {Escape(s.Problem ?? "not measured")} | | | | | | | | | | |");
                continue;
            }
            md.AppendLine($"| {s.Label} | {s.Model} | {F(s.InferenceMs, "0.0")} ({F(s.InferenceMsP95, "0.0")}) | {s.InferenceWidth}×{s.InferenceHeight} | {F(s.CapacityFps, "0")} " +
                          $"| {F(s.TargetFps, "0.#")} | {F(s.ShownFps, "0.#")} | {s.Late} | {s.Dropped} | {s.Reanchors} " +
                          $"| {(s.GpuLoadPercent is double load ? F(load, "0") + " %" : "n/a")} | {(s.VramMiB is double vram ? F(vram, "0") : "n/a")} " +
                          $"| {(s.PreparationSeconds is double prepared ? F(prepared, "0") + " s" : "")} |");
        }
        md.AppendLine();
        md.Append($"Measured over {F(Stages.Where(s => s.Measured).Select(s => s.MeasuredSeconds).DefaultIfEmpty(0).Max(), "0")} s per engine on {TakenUtc:yyyy-MM-dd}. GPU load and VRAM are for the whole card.");
        return md.ToString();
    }

    /// <summary>A new-issue page on GitHub with the result filled in. Nothing is sent until the user submits it.</summary>
    public Uri IssueUri()
    {
        string body = ToMarkdown();
        string Build(string text) =>
            $"{Repository}/issues/new?template=benchmark.yml&title={Uri.EscapeDataString(Title)}" +
            $"&gpu={Uri.EscapeDataString(Gpu)}&results={Uri.EscapeDataString(text)}";
        string uri = Build(body);
        while (uri.Length > MaxIssueUriLength && body.Length > 200)
        {
            body = body[..(body.Length * 3 / 4)] + "\n\n(cut to fit, please paste the rest from the app)";
            uri = Build(body);
        }
        return new Uri(uri);
    }

    private static string Escape(string text) => text.Replace("|", "/").Replace("\r", " ").Replace("\n", " ");
}

/// <summary>Collects the numbers of one engine's run while the benchmark film plays.</summary>
public sealed class BenchmarkSampler
{
    private readonly List<double> _inference = [], _shown = [], _presented = [], _generated = [], _source = [],
        _target = [], _delay = [], _load = [], _vram = [];
    private readonly long _late, _dropped, _reanchors;
    private readonly double _start;
    private readonly EngineStats _stats;

    public BenchmarkSampler(EngineStats stats)
    {
        _stats = stats;
        _late = stats.LatePresents;
        _dropped = stats.StaleDropped + stats.Misses;
        _reanchors = stats.Reanchors;
        _start = Native.Qpc.Now;
    }

    public double Elapsed => Native.Qpc.Now - _start;

    public void Sample(double? gpuLoadPercent, double? vramMiB)
    {
        if (_stats.InferenceMs > 0) _inference.Add(_stats.InferenceMs);
        _shown.Add(_stats.ActualFps);
        _presented.Add(_stats.Presented.Rate());
        _generated.Add(_stats.Generated.Rate());
        _source.Add(_stats.SourceFps);
        _target.Add(_stats.TargetFps);
        _delay.Add(_stats.DelayMs);
        if (gpuLoadPercent is double load) _load.Add(load);
        if (vramMiB is double vram) _vram.Add(vram);
    }

    public BenchmarkStage Finish(string engine, string model, double? preparationSeconds) => new(engine, model)
    {
        InferenceWidth = _stats.InferenceWidth,
        InferenceHeight = _stats.InferenceHeight,
        InferenceMs = Percentile(_inference, 0.5),
        InferenceMsP95 = Percentile(_inference, 0.95),
        SourceFps = Mean(_source),
        TargetFps = Percentile(_target, 0.5),
        PresentedFps = Mean(_presented),
        ShownFps = Mean(_shown),
        GeneratedFps = Mean(_generated),
        DelayMs = Percentile(_delay, 0.5),
        Late = Math.Max(0, _stats.LatePresents - _late),
        Dropped = Math.Max(0, _stats.StaleDropped + _stats.Misses - _dropped),
        Reanchors = Math.Max(0, _stats.Reanchors - _reanchors),
        MeasuredSeconds = Elapsed,
        GpuLoadPercent = _load.Count > 0 ? Mean(_load) : null,
        VramMiB = _vram.Count > 0 ? _vram.Max() : null,
        PreparationSeconds = preparationSeconds,
    };

    private static double Mean(List<double> values) => values.Count > 0 ? values.Average() : 0;

    public static double Percentile(List<double> values, double q)
    {
        if (values.Count == 0) return 0;
        var sorted = values.Order().ToList();
        return sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Count) - 1, 0, sorted.Count - 1)];
    }
}

/// <summary>The settings every benchmark runs with, so that results from different computers can be compared.</summary>
public static class BenchmarkPlan
{
    public const string ModelId = "rife-v4.6";

    /// <summary>The inference size limit of the Balanced profile.</summary>
    public const int MaxInferencePixels = 832 * 448;

    /// <summary>Seconds the engine runs before measuring, and seconds measured.</summary>
    public const double SettleSeconds = 4, MeasureSeconds = 15;

    /// <summary>
    /// The output rate: the highest fixed rate up to 120 FPS that the display shows evenly (every frame for the
    /// same number of refreshes), so that uneven spacing is not counted against the card. Null when no rate fits:
    /// then the automatic 2× multiplier is used.
    /// </summary>
    public static int? TargetFor(double refreshHz)
    {
        if (!(refreshHz > 0)) return null;
        foreach (int fps in InterpolatIt.Timing.PacingPolicy.ManualTargetFpsOptions.Where(f => f <= 120).OrderDescending())
        {
            double refreshes = refreshHz / fps;
            if (refreshes >= 0.98 && Math.Abs(refreshes - Math.Round(refreshes)) < 0.02) return fps;      // Windows reports 59.94 Hz as 59
        }
        return null;
    }
}
