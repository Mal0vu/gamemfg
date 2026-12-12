namespace InterpolatIt.Timing;

/// <summary>
/// Tells a scene cut from motion by comparing small brightness pictures of two frames (one value per tile, 0 to 1).
/// <para>
/// Black bars around the film are left out, because they are the same in every scene and make any two look alike.
/// What remains is compared by correlation, which also works in dark scenes. Small shifts are tried so that a fast
/// pan still matches. A cut between two similarly arranged dark scenes shows in the brightness instead.
/// </para>
/// </summary>
public static class SceneCutDetector
{
    /// <summary>Correlation below this is a different scene.</summary>
    private const double Unrelated = 0.55;

    /// <summary>Correlation below this is a different scene if the brightness changed as well.</summary>
    private const double Doubtful = 0.75;

    /// <summary>Share of the light that moved or changed, above which the brightness counts as changed.</summary>
    private const double BrightnessChange = 0.30;

    /// <summary>Darker than about three 8-bit levels: a black bar.</summary>
    private const float Black = 0.012f;

    /// <summary>Keeps compression noise in an (almost) uniform picture from looking like structure.</summary>
    private const double Noise = 4e-6;

    private const int ShiftX = 4, ShiftY = 2, MinimumTiles = 6;

    public static bool IsCut(ReadOnlySpan<float> before, ReadOnlySpan<float> after, int width, int height)
    {
        if (width <= 0 || height <= 0 || before.Length < width * height || after.Length < width * height)
            throw new ArgumentException("The pictures do not have the given size.");

        int left = width, right = -1, top = height, bottom = -1;
        double difference = 0, light = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float a = before[y * width + x], b = after[y * width + x];
                difference += Math.Abs(a - b);
                light += a + b;
                if (Math.Max(a, b) <= Black) continue;
                left = Math.Min(left, x);
                right = Math.Max(right, x);
                top = Math.Min(top, y);
                bottom = y;
            }
        }
        if (right - left + 1 < MinimumTiles || bottom - top + 1 < MinimumTiles) return false;      // (almost) black
        double needed = difference > BrightnessChange * light ? Doubtful : Unrelated;

        // Ordinary motion passes at the first comparison, without a shift.
        for (int distance = 0; distance <= ShiftX + ShiftY; distance++)
        {
            // Among many shifts one can fit two soft pictures by chance, while a real pan fits well.
            if (distance == 1) needed = Doubtful;
            for (int dy = -Math.Min(distance, ShiftY); dy <= Math.Min(distance, ShiftY); dy++)
            {
                int dx = distance - Math.Abs(dy);
                if (dx > ShiftX) continue;
                if (Correlation(before, after, width, left, right, top, bottom, dx, dy) >= needed) return false;
                if (dx > 0 && Correlation(before, after, width, left, right, top, bottom, -dx, dy) >= needed) return false;
            }
        }
        return true;
    }

    private static double Correlation(ReadOnlySpan<float> before, ReadOnlySpan<float> after, int width,
        int left, int right, int top, int bottom, int dx, int dy)
    {
        int x0 = Math.Max(left, left - dx), x1 = Math.Min(right, right - dx);
        int y0 = Math.Max(top, top - dy), y1 = Math.Min(bottom, bottom - dy);
        int n = (x1 - x0 + 1) * (y1 - y0 + 1);
        if (x1 - x0 < 1 || y1 - y0 < 1) return -1;
        double sa = 0, sb = 0, saa = 0, sbb = 0, sab = 0;
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                double a = before[y * width + x], b = after[(y + dy) * width + x + dx];
                sa += a; sb += b;
                saa += a * a; sbb += b * b; sab += a * b;
            }
        double va = Math.Max(0, saa / n - sa / n * (sa / n)), vb = Math.Max(0, sbb / n - sb / n * (sb / n));
        return (sab / n - sa / n * (sb / n) + Noise) / (Math.Sqrt(va * vb) + Noise);
    }
}
