using System.Globalization;

namespace InterpolatIt.Core.Pipeline;

/// <summary>What the status block knows when it asks why the output is below its target.</summary>
/// <param name="TargetFps">Rate the engine aims for (already limited to the display).</param>
/// <param name="ActualFps">Rate Windows confirms as shown.</param>
/// <param name="LateRecently">Frames shown late, dropped or missed in the last <paramref name="Seconds"/> seconds.</param>
/// <param name="Preparing">TensorRT is still being prepared, DirectML runs meanwhile.</param>
/// <param name="InferenceMs">AI time of one in-between frame.</param>
/// <param name="GeneratedFps">In-between frames made per second.</param>
/// <param name="GpuLoadPercent">Load of the whole card (NVIDIA only), or null.</param>
/// <param name="MeasuredHz">Refresh rate the engine measured from the compositor's clock.</param>
/// <param name="DisplayHz">Refresh rate Windows has set for the display, 0 when unknown.</param>
/// <param name="PresentedFps">Frames the overlay handed to Windows per second.</param>
public readonly record struct ShortfallInput(double TargetFps, double ActualFps, long LateRecently, double Seconds, bool Preparing,
    double InferenceMs, double GeneratedFps, uint? GpuLoadPercent, double MeasuredHz, int DisplayHz, double PresentedFps);

/// <summary>
/// One line for the status block when the output stays below its target: the most likely cause, from the engine's own
/// readings, and what helps. Nothing when the target is met.
/// </summary>
public static class Shortfall
{
    public static string? Explain(in ShortfallInput s)
    {
        if (s.TargetFps <= 0 || s.ActualFps <= 0) return null;
        bool below = s.ActualFps < 0.95 * s.TargetFps || s.LateRecently > 0.02 * s.TargetFps * s.Seconds;
        if (!below) return null;
        var c = CultureInfo.InvariantCulture;
        if (s.Preparing)
            return "Below target while TensorRT is being prepared for this card: DirectML runs until it is ready.";
        if (s.DisplayHz > 0 && s.MeasuredHz > 0 && Math.Abs(s.MeasuredHz - s.DisplayHz) > 0.03 * s.DisplayHz)
            return string.Create(c, $"Below target: the display does not refresh at a steady {s.DisplayHz} Hz (measured {s.MeasuredHz:F0}). ") +
                   "G-Sync or FreeSync may be on for windowed apps; fullscreen gaming, or variable refresh for fullscreen only, keeps it steady.";
        double busy = s.InferenceMs * s.GeneratedFps / 1000;
        bool fewLate = s.LateRecently <= 0.02 * s.TargetFps * s.Seconds;
        if (fewLate && s.PresentedFps >= 0.97 * s.TargetFps)
            return string.Create(c, $"Below target: every frame is handed over in time, but Windows shows {s.ActualFps:F0} of the {s.PresentedFps:F0} each second. ") +
                   "Another window redrawing on the same display, or variable refresh, can cause it.";
        if (busy > 0.75)
            return string.Create(c, $"Below target: the graphics card is at its limit ({s.InferenceMs:F1} ms per in-between frame, AI {busy:P0} of the time). ") +
                   "A lower output rate, a lower Flow Scale, or the Performance profile helps.";
        if (s.GpuLoadPercent is >= 90)
            return string.Create(c, $"Below target: the graphics card is {s.GpuLoadPercent} % busy, while frame generation uses about {busy:P0} of it. ") +
                   "Another application is using the card.";
        return string.Create(c, $"Below target: {s.LateRecently} frames late in {s.Seconds:F0} s. ") +
               "Other windows that redraw constantly, or a browser using the card, can cause it; Copy diagnostics helps to find out.";
    }
}
