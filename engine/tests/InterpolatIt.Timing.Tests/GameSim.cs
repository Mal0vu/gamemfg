using InterpolatIt.Timing;

namespace InterpolatIt.Timing.Tests;

/// <summary>A synthetic game source feeding a <see cref="GameScheduler"/>, and the plan it produced.</summary>
internal sealed class GameSim
{
    private long _next;

    public GameSim(double refreshHz, int factor = 2, int lag = 1, int? targetFps = null, bool followDisplay = false)
    {
        Clock = new VBlankClock(1.0 / refreshHz);
        Clock.Update(0, 0.0);
        Scheduler = new GameScheduler(Clock, factor, lag, targetFps, followDisplay);
    }

    public VBlankClock Clock { get; }

    public GameScheduler Scheduler { get; }

    public List<PlannedFrame> Plan { get; } = new();

    /// <summary><see cref="GameScheduler.Delay"/> as it was after each fed frame.</summary>
    public List<double> Delays { get; } = new();

    public List<long> Fed { get; } = new();

    public double Delay => Scheduler.Delay;

    public bool Flush(double now, out PlannedFrame frame) => Scheduler.Flush(now, out frame);

    /// <summary>Feeds one captured game frame.</summary>
    public void Feed(double capture, double captureLatency = 0.004, double generation = 0.006, bool cutBefore = false)
    {
        Fed.Add(_next);
        Scheduler.OnSourceFrame(_next, capture, cutBefore, capture + captureLatency, generation, Plan);
        Delays.Add(Scheduler.Delay);
        _next++;
    }

    /// <summary>Capture timestamps of presents at <paramref name="presentAt"/>, quantised to the vblank grid: the
    /// compositor shows a game frame at the first refresh at or after its present, which is what capture reports.</summary>
    public static double[] Captures(double refreshHz, Func<int, double> presentAt, int count)
    {
        double p = 1.0 / refreshHz;
        var result = new double[count];
        for (int n = 0; n < count; n++) result[n] = Math.Ceiling(presentAt(n) / p - 1e-9) * p;
        return result;
    }

    /// <summary>Presents of a steady source.</summary>
    public static Func<int, double> Steady(double fps, double start = 0.01) => n => start + n / fps;

    /// <summary>Presents of a source whose frame time wobbles deterministically between two rates.</summary>
    public static Func<int, double> Wobble(double slowFps, double fastFps, double start = 0.01)
    {
        var times = new List<double> { start };
        for (int n = 0; n < 5000; n++)
        {
            // 0, 1/8, 2/8 ... of the way from the slow to the fast rate: a repeating, reproducible pattern.
            double fps = slowFps + (fastFps - slowFps) * (n % 8) / 8.0;
            times.Add(times[^1] + 1.0 / fps);
        }
        return n => times[n];
    }

    /// <summary>Output frames per second whose content time falls in [from, to).</summary>
    public double Rate(double from, double to)
        => Plan.Count(frame => frame.ContentTime >= from && frame.ContentTime < to) / (to - from);

    /// <summary>The invariants every plan must keep, whatever the source did.</summary>
    public void AssertSane()
    {
        for (int i = 1; i < Plan.Count; i++)
            Assert.True(Plan[i].Refresh > Plan[i - 1].Refresh, $"refresh {i} did not advance: {Plan[i - 1]} then {Plan[i]}");

        foreach (var frame in Plan)
        {
            if (frame.Kind == PlannedKind.Real)
            {
                Assert.Equal(0f, frame.T);
                Assert.Equal(frame.FrameA, frame.FrameB);
            }
            else
            {
                Assert.InRange(frame.T, 0.0001f, 0.9999f);
                Assert.True(frame.FrameA < frame.FrameB, $"interpolated {frame} does not join two frames in order");
            }
        }

        foreach (long id in Fed)
            Assert.Contains(Plan, frame => frame.Kind == PlannedKind.Real && frame.FrameB == id);
    }
}
