namespace InterpolatIt.Core.Inference;

/// <summary>
/// Checks that a flow network works on this card: a textured picture moved by a known distance must come back as
/// that motion, with finite numbers. Catches a compiled network that runs but computes garbage.
/// </summary>
public static unsafe class FlowSelfTest
{
    public const int Shift = 6;
    private const double Tolerance = 0.75;

    /// <summary>Null when the network is fine, otherwise what is wrong.</summary>
    public static string? Run(IFlowEstimator session)
    {
        int w = session.Width, h = session.Height;
        var a = Picture(w, h, 0);
        var b = Picture(w, h, Shift);
        fixed (Half* pa = a)
        fixed (Half* pb = b)
        {
            session.SubmitFrame((nint)pa);
            session.SubmitFrame((nint)pb);
        }
        session.Run(0.5f);
        return Judge(new ReadOnlySpan<Half>((void*)session.Flow, 4 * w * h), new ReadOnlySpan<Half>((void*)session.MaskLogit, w * h), w * h);
    }

    /// <summary>The horizontal flow towards the first frame must average half the shift, pointing back.</summary>
    public static string? Judge(ReadOnlySpan<Half> flow, ReadOnlySpan<Half> mask, int pixels)
    {
        double sum = 0;
        foreach (var v in flow[..pixels])
        {
            if (!Half.IsFinite(v)) return "the motion contains invalid numbers";
            sum += (float)v;
        }
        foreach (var v in mask)
            if (!Half.IsFinite(v)) return "the blend mask contains invalid numbers";
        double mean = sum / pixels;
        return Math.Abs(mean + Shift / 2.0) <= Tolerance ? null
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"a test motion of {Shift / 2.0:F1} pixels came back as {-mean:F2}");
    }

    /// <summary>Planar RGB fp16 random texture at four scales, moved to the right by <paramref name="shift"/> pixels.</summary>
    public static Half[] Picture(int width, int height, int shift)
    {
        var pixels = new Half[3 * width * height];
        (int Cell, double Weight)[] scales = [(160, 0.45), (40, 0.25), (10, 0.18), (4, 0.12)];
        for (int c = 0; c < 3; c++)
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    double value = 0;
                    foreach (var (cell, weight) in scales)
                    {
                        double u = (x - shift + 1000.0) / cell, v = (double)y / cell;
                        int i = (int)u, j = (int)v;
                        double fu = u - i, fv = v - j;
                        value += weight * ((1 - fv) * ((1 - fu) * Noise(i, j, c, cell) + fu * Noise(i + 1, j, c, cell))
                            + fv * ((1 - fu) * Noise(i, j + 1, c, cell) + fu * Noise(i + 1, j + 1, c, cell)));
                    }
                    pixels[(c * height + y) * width + x] = (Half)value;
                }
        return pixels;
    }

    private static double Noise(int x, int y, int channel, int cell)
    {
        uint n = (uint)(x * 374761393 + y * 668265263 + channel * 1274126177 + cell * 97);
        n = (n ^ (n >> 13)) * 1274126177;
        return ((n ^ (n >> 16)) & 0xFFFF) / 65535.0;
    }
}
