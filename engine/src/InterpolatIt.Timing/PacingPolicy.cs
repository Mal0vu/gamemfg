namespace InterpolatIt.Timing;

/// <summary>
/// Output-rate bookkeeping shared by the UI, the engine and the benchmark reports.
/// </summary>
public static class PacingPolicy
{
    public static IReadOnlyList<int> ManualTargetFpsOptions { get; } =
        Array.AsReadOnly(new[] { 48, 50, 60, 72, 96, 100, 120, 144, 192, 200 });

    /// <summary>Range of a manual target: the fixed choices above, and the refresh rate of any display.</summary>
    public const int MinManualTargetFps = 24, MaxManualTargetFps = 1000;

    /// <summary>
    /// Whether <paramref name="seconds"/> of output at <paramref name="targetFps"/> show that the card does not keep up:
    /// one frame in twenty missed or late, or inference alone taking 85% of the time.
    /// </summary>
    public static bool DisplayRateStrained(long missed, double seconds, double targetFps, double sourceFps, double inferenceMs)
        => missed >= Math.Max(5, 0.05 * seconds * targetFps)
           || inferenceMs / 1000 * Math.Max(0, targetFps - sourceFps) > 0.85;

    public static bool IsManualTargetLimited(int targetFps, double refreshPeriod) =>
        targetFps * refreshPeriod > 1.0 + 1e-9;
}
