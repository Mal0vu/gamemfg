namespace InterpolatIt.Core.Inference;

/// <summary>
/// Chooses the resolution at which motion is estimated. The picture itself is always composed at window
/// resolution; this only decides how fine the flow field is and how long an inference takes.
/// </summary>
public static class InferenceSizing
{
    /// <summary>Pixel budgets the governor steps through, smallest first (about 0.25 / 0.37 / 0.90 / 2.1 MP).</summary>
    public static readonly int[] Tiers = [640 * 384, 832 * 448, 1280 * 704, 1920 * 1088];

    /// <summary>Smallest optical-flow scale the user can pick; below this the field is too coarse to follow motion.</summary>
    public const int MinFlowScalePercent = 25;

    /// <summary>Full window resolution: the flow is estimated on the picture itself.</summary>
    public const int MaxFlowScalePercent = 100;

    /// <summary>The flow scale steps the picker offers (percent of the window's resolution).</summary>
    public static readonly int[] FlowScalePresets = [50, 65, 75, 85, 100];

    /// <summary>
    /// Width and height that are the window's own size scaled by <paramref name="scalePercent"/>, rounded to
    /// multiples of <paramref name="multiple"/> and never larger than the window (unless the 2 * multiple floor
    /// makes that unavoidable). Used when the user picks an optical-flow scale instead of a pixel budget.
    /// </summary>
    public static (int Width, int Height) ForScale(int contentWidth, int contentHeight, int scalePercent, int multiple = 64)
    {
        if (contentWidth <= 0) throw new ArgumentOutOfRangeException(nameof(contentWidth));
        if (contentHeight <= 0) throw new ArgumentOutOfRangeException(nameof(contentHeight));
        if (multiple <= 0) throw new ArgumentOutOfRangeException(nameof(multiple));
        int percent = Math.Clamp(scalePercent, MinFlowScalePercent, MaxFlowScalePercent);
        double scale = percent / 100.0;
        int w = Round(contentWidth * scale, multiple), h = Round(contentHeight * scale, multiple);
        // Rounding up can pass the window's own size: step the offending axis back, never below the 2 * multiple floor.
        while ((w > contentWidth || h > contentHeight) && (w > 2 * multiple || h > 2 * multiple))
        {
            if (w > contentWidth && w > 2 * multiple) w -= multiple;
            else if (h > contentHeight && h > 2 * multiple) h -= multiple;
            else break;
        }
        return (w, h);
    }

    /// <summary>
    /// The flow scale a session actually runs at, in percent: the geometric mean of the two sizes' pixel ratio.
    /// Zero when any size is unknown, and at least one percent so a very small flow still reads as a scale.
    /// </summary>
    public static int EffectiveScalePercent(int contentWidth, int contentHeight, int inferenceWidth, int inferenceHeight)
    {
        if (contentWidth <= 0 || contentHeight <= 0 || inferenceWidth <= 0 || inferenceHeight <= 0) return 0;
        double ratio = Math.Sqrt(((double)inferenceWidth * inferenceHeight) / ((double)contentWidth * contentHeight)) * 100.0;
        return Math.Clamp((int)Math.Round(ratio), 1, 100);
    }

    /// <summary>
    /// Width and height that are multiples of <paramref name="multiple"/>, keep the window's aspect ratio as
    /// closely as that allows, do not exceed the window itself, and stay within <paramref name="maxPixels"/>.
    /// </summary>
    public static (int Width, int Height) For(int contentWidth, int contentHeight, int maxPixels, int multiple = 64)
    {
        if (contentWidth <= 0 || contentHeight <= 0) throw new ArgumentOutOfRangeException(nameof(contentWidth));
        double scale = Math.Min(1.0, Math.Sqrt((double)maxPixels / ((double)contentWidth * contentHeight)));
        int w = Round(contentWidth * scale, multiple), h = Round(contentHeight * scale, multiple);
        // Rounding up both axes can overshoot the budget (or the window): take the excess off the longer axis.
        while ((long)w * h > maxPixels * 1.06 && (w > 2 * multiple || h > 2 * multiple))
        {
            if (w >= h && w > 2 * multiple) w -= multiple;
            else h -= multiple;
        }
        return (w, h);
    }

    /// <summary>
    /// Like <see cref="For"/>, limited to one 16:9 and one 21:9 size per tier where the window is near either, so
    /// that a compiled network serves many window sizes. The slight stretch is undone with the flow's own scale.
    /// </summary>
    public static (int Width, int Height) ForCompiled(int contentWidth, int contentHeight, int maxPixels, int multiple = 64)
    {
        if (contentWidth <= 0 || contentHeight <= 0) throw new ArgumentOutOfRangeException(nameof(contentWidth));
        int tier = TierAtOrBelow((int)Math.Min(maxPixels, (long)contentWidth * contentHeight));
        double aspect = (double)contentWidth / contentHeight;
        double wide = Math.Abs(Math.Log(aspect / (16.0 / 9))), ultrawide = Math.Abs(Math.Log(aspect / (43.0 / 18)));
        if (Math.Min(wide, ultrawide) > Math.Log(1.25)) return For(contentWidth, contentHeight, maxPixels, multiple);
        return wide <= ultrawide ? For(1920, 1080, tier, multiple) : For(3440, 1440, tier, multiple);
    }

    private static int Round(double value, int multiple)
        => Math.Max(2 * multiple, (int)Math.Round(value / multiple) * multiple);

    /// <summary>The largest tier that is not larger than <paramref name="maxPixels"/> (at least the smallest).</summary>
    public static int TierAtOrBelow(int maxPixels)
    {
        int best = Tiers[0];
        foreach (int tier in Tiers)
            if (tier <= maxPixels) best = tier;
        return best;
    }

    /// <summary>The next smaller tier, or the same when already at the smallest.</summary>
    public static int Lower(int pixels)
    {
        int result = Tiers[0];
        foreach (int tier in Tiers)
            if (tier < pixels) result = tier;
        return result;
    }
}
