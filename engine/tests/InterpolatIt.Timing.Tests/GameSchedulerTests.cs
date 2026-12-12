using InterpolatIt.Timing;

namespace InterpolatIt.Timing.Tests;

/// <summary>
/// A game source has no fixed cadence and no future frames: the plan only has to spread the time between the two
/// frames it has over the refreshes it can reach, never drop the newest frame, and keep latency capped.
/// </summary>
public class GameSchedulerTests
{
    // ---- construction and settings ----

    [Fact]
    public void Defaults_are_a_multiplier_of_two_with_one_refresh_of_lag()
    {
        var sim = new GameSim(144);
        var scheduler = sim.Scheduler;
        Assert.Equal(GamePacingMode.Multiplier, scheduler.Mode);
        Assert.Equal(2, scheduler.Factor);
        Assert.Null(scheduler.TargetFps);
        Assert.False(scheduler.FollowDisplay);
        Assert.Equal(1, scheduler.Lag);
        Assert.Equal(0.5, scheduler.Phase);
        Assert.Equal(0.001, scheduler.Guard);
        Assert.Equal(0.05, scheduler.Epsilon);
        Assert.Equal(0.045, scheduler.MaxDelay);
        Assert.Equal(0, scheduler.Delay);
        Assert.Equal(0, scheduler.DroppedByCapCount);
        Assert.True(double.IsNaN(scheduler.SourcePeriod));
        Assert.Equal(0, scheduler.TargetOutputFps);
        Assert.False(scheduler.EventDriven);                    // fixed refresh plan unless asked for VRR
        Assert.Equal(0.0005, scheduler.VrrHeadroom);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void A_multiplier_needs_no_target(int factor)
    {
        var scheduler = new GameScheduler(new VBlankClock(1.0 / 144), factor);
        Assert.Equal(GamePacingMode.Multiplier, scheduler.Mode);
        Assert.Equal(factor, scheduler.Factor);
        Assert.Null(scheduler.TargetFps);
    }

    [Fact]
    public void A_target_rate_selects_its_own_mode()
    {
        var scheduler = new GameScheduler(new VBlankClock(1.0 / 144), 2, 1, targetFps: 120);
        Assert.Equal(GamePacingMode.TargetFps, scheduler.Mode);
        Assert.Equal(120, scheduler.TargetFps);
        Assert.False(scheduler.FollowDisplay);
    }

    [Fact]
    public void Following_the_display_wins_over_a_target()
    {
        var scheduler = new GameScheduler(new VBlankClock(1.0 / 144), 2, 1, targetFps: 90, followDisplay: true);
        Assert.Equal(GamePacingMode.MatchDisplay, scheduler.Mode);
        Assert.True(scheduler.FollowDisplay);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_target_rate_must_be_positive(int target)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new GameScheduler(new VBlankClock(1.0 / 144), 2, 1, target));

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(4, 4)]
    [InlineData(9, 4)]
    [InlineData(-3, 2)]
    public void The_factor_is_kept_between_two_and_four(int requested, int expected)
    {
        var scheduler = new GameScheduler(new VBlankClock(1.0 / 144), requested);
        Assert.Equal(expected, scheduler.Factor);
        scheduler.Factor = requested;
        Assert.Equal(expected, scheduler.Factor);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-2, 1)]
    [InlineData(3, 3)]
    public void The_lag_is_at_least_one(int requested, int expected)
    {
        var scheduler = new GameScheduler(new VBlankClock(1.0 / 144), 2, requested);
        Assert.Equal(expected, scheduler.Lag);
        scheduler.OnLagChanged(requested);
        Assert.Equal(expected, scheduler.Lag);
    }

    [Fact]
    public void The_lead_and_the_deadline_follow_the_lag_and_the_phase()
    {
        var clock = new VBlankClock(1.0 / 144);
        clock.Update(0, 0);
        var scheduler = new GameScheduler(clock, 2, lag: 2);
        double period = clock.Period;
        Assert.Equal((2 - 0.5) * period, scheduler.Lead, 12);
        scheduler.Phase = 0.25;
        Assert.Equal((2 - 0.25) * period, scheduler.Lead, 12);
        Assert.Equal(clock.TimeOf(300) - scheduler.Lead, scheduler.Deadline(300), 12);
        scheduler.Phase = 1.0;
        Assert.Equal(1.0 * period, scheduler.Lead, 12);
        scheduler.Phase = 3.0;                                  // nonsense phase: no negative lead
        Assert.Equal(0, scheduler.Lead);
        Assert.Equal(0, scheduler.Deadline(0));
    }

    [Fact]
    public void A_lag_change_does_not_slide_the_plan()
    {
        var sim = new GameSim(144);
        double t = 0.02;
        for (int n = 0; n < 6; n++) sim.Feed(t + n / 60.0);
        int planned = sim.Plan.Count;
        double last = sim.Plan[^1].Refresh;

        sim.Scheduler.OnLagChanged(2);
        Assert.Equal(2, sim.Scheduler.Lag);
        Assert.Equal(planned, sim.Plan.Count);                  // nothing was replayed
        Assert.Equal(last, sim.Plan[^1].Refresh);
    }

    // ---- multipliers ----

    [Theory]
    [InlineData(200, 2, 60, 120)]
    [InlineData(240, 3, 60, 180)]
    [InlineData(144, 2, 60, 120)]
    [InlineData(200, 3, 60, 180)]
    public void A_steady_game_gets_the_requested_multiplier(double hz, int factor, double fps, double expected)
    {
        var sim = new GameSim(hz, factor);
        foreach (double capture in GameSim.Captures(hz, GameSim.Steady(fps), (int)(fps * 8))) sim.Feed(capture);
        sim.AssertSane();

        Assert.InRange(sim.Rate(2, 7), expected * 0.98, expected * 1.02);
        var tail = sim.Plan.Where(frame => frame.ContentTime >= 2).ToList();
        double interpolated = tail.Count(frame => frame.Kind == PlannedKind.Interpolated) / (double)tail.Count;
        Assert.Equal((factor - 1.0) / factor, interpolated, 2);
        Assert.InRange(sim.Delays.Max(), 0, 0.045);
    }

    [Theory]
    [InlineData(2, 240)]
    [InlineData(3, 240)]
    [InlineData(2, 144)]
    public void Fluctuating_game_times_keep_the_multiplier(int factor, double hz)
    {
        var sim = new GameSim(hz, factor);
        double[] captures = GameSim.Captures(hz, GameSim.Wobble(45, 90), 600);
        foreach (double capture in captures) sim.Feed(capture);
        sim.AssertSane();

        double average = (captures.Length - 1) / (captures[^1] - captures[0]);
        Assert.InRange(sim.Rate(1, captures[^1] - 0.5), factor * average * 0.95, factor * average * 1.05);
        Assert.InRange(sim.Delays.Max(), 0, 0.06);
    }

    [Fact]
    public void The_multiplier_never_asks_the_display_for_more_than_it_shows()
    {
        var sim = new GameSim(60, factor: 4);
        foreach (double capture in GameSim.Captures(60, GameSim.Steady(30), 240)) sim.Feed(capture);
        sim.AssertSane();
        Assert.InRange(sim.Rate(1, 6), 59, 61);                 // 4 x 30 fps cannot be shown on 60 Hz
        Assert.InRange(sim.Scheduler.TargetOutputFps, 0, 60);
    }

    // ---- target rate ----

    [Theory]
    [InlineData(144)]
    [InlineData(200)]
    public void A_target_rate_adds_frames_between_the_source_frames(double hz)
    {
        var sim = new GameSim(hz, 2, 1, targetFps: 120);
        double t = 0.02;
        // Whole slots per source frame: a 40 fps source spans 3 to 4 refreshes at 144 Hz, so the plan uses 2 or 3 of
        // them and lands near the target rather than exactly on it. It never goes above the display's rate.
        Assert.InRange(FeedPhase(sim, 40, 3, ref t), 120 * 0.8, 120 * 1.1);
        Assert.InRange(FeedPhase(sim, 55, 3, ref t), 120 * 0.85, 120 * 1.1);
        sim.AssertSane();
        Assert.InRange(sim.Scheduler.TargetOutputFps, 0, hz);
        Assert.InRange(sim.Delays.Max(), 0, 0.045);
    }

    [Fact]
    public void A_source_above_half_the_target_rate_stays_between_it_and_the_display()
    {
        var sim = new GameSim(144, 2, 1, targetFps: 120);
        double t = 0.02;
        FeedPhase(sim, 90, 3, ref t);
        sim.AssertSane();
        Assert.InRange(sim.Rate(0.5, 2.5), 90, 144.5);
    }

    [Fact]
    public void A_target_at_the_refresh_rate_caps_at_the_display()
    {
        var sim = new GameSim(144, 2, 1, targetFps: 240);
        double t = 0.02;
        Assert.InRange(FeedPhase(sim, 40, 4, ref t), 144 * 0.9, 144 * 1.01);
        sim.AssertSane();
        Assert.InRange(sim.Scheduler.TargetOutputFps, 0, 144);
    }

    // ---- match display ----

    [Theory]
    [InlineData(144)]
    [InlineData(200)]
    public void Match_display_puts_a_frame_on_the_display_whatever_the_source(double hz)
    {
        var sim = new GameSim(hz, followDisplay: true);
        double t = 0.02;
        Assert.InRange(FeedPhase(sim, 40, 3, ref t), hz * 0.92, hz * 1.01);
        Assert.InRange(FeedPhase(sim, 80, 3, ref t), hz * 0.85, hz * 1.01);
        Assert.InRange(FeedPhase(sim, 55, 3, ref t), hz * 0.92, hz * 1.01);
        sim.AssertSane();
        Assert.InRange(sim.Scheduler.TargetOutputFps, 0, hz);
    }

    [Fact]
    public void Match_display_at_40_fps_leaves_no_refresh_empty()
    {
        var sim = new GameSim(100, followDisplay: true);
        foreach (double capture in GameSim.Captures(100, GameSim.Steady(40), 200)) sim.Feed(capture);

        var tail = sim.Plan.Where(frame => frame.ContentTime >= 2).ToList();
        for (int i = 1; i < tail.Count; i++)
            Assert.InRange(tail[i].Refresh - tail[i - 1].Refresh, 1, 4);
        Assert.True(sim.Rate(2, 4.5) >= 92, $"only {sim.Rate(2, 4.5):F1} fps");
    }

    // ---- latency ----

    [Fact]
    public void Latency_stays_under_the_cap_over_a_thousand_jittery_frames()
    {
        const double hz = 144;
        var sim = new GameSim(hz);
        var random = new Random(4711);
        double t = 0.02;
        for (int n = 0; n < 1200; n++)
        {
            t += 1.0 / (45 + random.NextDouble() * 45);         // 45..90 fps of frame time
            if (n % 137 == 136) t += 0.03;                      // a hitch: three refreshes lost
            double capture = Math.Ceiling(t * hz - 1e-9) / hz;
            bool late = n % 89 == 88;                           // a frame the pipeline picked up late
            sim.Feed(capture, captureLatency: late ? 0.03 : 0.002 + random.NextDouble() * 0.004);
        }
        sim.AssertSane();

        Assert.InRange(sim.Delays.Max(), 0, 0.06);

        // Neither the worst nor the typical delay grows: the plan pays a late frame back instead of carrying it on.
        double earlyWorst = sim.Delays.Take(400).Max(), lateWorst = sim.Delays.Skip(800).Max();
        Assert.True(lateWorst <= earlyWorst + 0.01, $"worst delay grew from {earlyWorst * 1000:F1} to {lateWorst * 1000:F1} ms");
        double earlyMedian = Median(sim.Delays.Take(400)), lateMedian = Median(sim.Delays.Skip(800));
        Assert.True(lateMedian <= earlyMedian + 0.005, $"median delay grew from {earlyMedian * 1000:F1} to {lateMedian * 1000:F1} ms");

        // No output frame is shown far behind the frame it belongs to, even at the worst moment.
        foreach (var frame in sim.Plan)
            Assert.True(sim.Clock.TimeOf(frame.Refresh) - frame.ContentTime <= 0.06,
                $"{frame} sits {(sim.Clock.TimeOf(frame.Refresh) - frame.ContentTime) * 1000:F1} ms after its content");
    }

    [Fact]
    public void A_tight_cap_gives_up_interpolations_but_never_the_real_frame()
    {
        var sim = new GameSim(144, factor: 4);
        sim.Scheduler.MaxDelay = 0.002;
        foreach (double capture in GameSim.Captures(144, GameSim.Steady(30), 240)) sim.Feed(capture);
        sim.AssertSane();

        Assert.True(sim.Scheduler.DroppedByCapCount > 0);
        Assert.Equal(PlannedKind.Real, sim.Plan[^1].Kind);
        Assert.InRange(sim.Rate(2, 6), 0, 144.5);
    }

    [Fact]
    public void A_pause_restarts_the_plan_without_carrying_the_delay()
    {
        var sim = new GameSim(144);
        double t = 0.02;
        for (int n = 0; n < 10; n++) sim.Feed(t + n / 60.0, captureLatency: 0.02);
        double before = sim.Delays.Max();

        t += 1.5;                                              // alt-tab, loading screen
        sim.Feed(t);
        sim.AssertSane();
        Assert.True(sim.Delay < 0.02, $"delay after the pause was {sim.Delay * 1000:F1} ms");
        Assert.True(sim.Delay <= before);
    }

    // ---- scene cuts ----

    [Fact]
    public void A_cut_between_two_frames_plans_real_frames_only()
    {
        var sim = new GameSim(144, factor: 3);
        double t = 0.02;
        int cuts = 0;
        for (int n = 0; n < 400; n++)
        {
            bool cut = n % 7 == 0;
            int before = sim.Plan.Count;
            sim.Feed(t, cutBefore: cut);
            t += 1.0 / 55;

            if (!cut) continue;
            cuts++;
            var plan = sim.Plan.Skip(before).ToList();
            Assert.All(plan, frame => Assert.Equal(PlannedKind.Real, frame.Kind));
            if (n > 0) Assert.All(plan, frame => Assert.Contains(frame.FrameA, new[] { sim.Fed[^2], sim.Fed[^1] }));
            Assert.Equal(sim.Fed[^1], plan[^1].FrameB);           // the newest frame always ends the plan
        }

        sim.AssertSane();
        Assert.True(cuts > 50);
        Assert.Contains(sim.Plan, frame => frame.Kind == PlannedKind.Interpolated);   // stretches without a cut still blend
    }

    // ---- sources at or above the output rate ----

    [Theory]
    [InlineData(144, 144, null, false)]     // the display itself
    [InlineData(144, 200, 120, false)]      // faster than the target
    [InlineData(144, 200, null, false)]     // faster than a 2x multiplier on 144 Hz
    [InlineData(200, 240, null, false)]
    [InlineData(165, 200, null, true)]
    public void A_source_at_or_above_the_output_rate_gets_no_interpolations(double hz, double fps, int? target, bool followDisplay)
    {
        var sim = new GameSim(hz, 2, 1, target, followDisplay);
        foreach (double capture in GameSim.Captures(hz, GameSim.Steady(fps), (int)(fps * 4))) sim.Feed(capture);
        sim.AssertSane();
        Assert.DoesNotContain(sim.Plan, frame => frame.Kind == PlannedKind.Interpolated);
        Assert.InRange(sim.Rate(1, 3), fps * 0.9, fps * 1.05);
    }

    // ---- flush ----

    [Fact]
    public void Flush_shows_the_newest_real_frame_once_when_the_source_goes_quiet()
    {
        var sim = new GameSim(144);
        double t = 0.02;
        Assert.False(sim.Flush(t, out _));                      // nothing has been shown yet

        sim.Feed(t);
        Assert.False(sim.Flush(t + 0.002, out _));              // just planned: this one is the shown frame

        for (int n = 1; n <= 5; n++) sim.Feed(t + n / 60.0);
        long newest = sim.Fed[^1];

        double idle = t + 5 / 60.0 + 0.2;
        Assert.True(sim.Flush(idle, out var frame));
        Assert.Equal(PlannedKind.Real, frame.Kind);
        Assert.Equal(newest, frame.FrameA);
        Assert.Equal(newest, frame.FrameB);
        Assert.Equal(0f, frame.T);
        Assert.True(frame.Refresh > sim.Plan[^1].Refresh);
        Assert.False(sim.Flush(idle + 0.001, out _));           // nothing new to show
    }

    [Fact]
    public void Reset_forgets_the_source_and_the_next_frame_anchors_again()
    {
        var sim = new GameSim(144);
        double t = 0.02;
        for (int n = 0; n < 20; n++) sim.Feed(t + n / 60.0);
        Assert.False(double.IsNaN(sim.Scheduler.SourcePeriod));

        sim.Scheduler.Reset();
        Assert.True(double.IsNaN(sim.Scheduler.SourcePeriod));
        Assert.Equal(0, sim.Scheduler.Delay);
        Assert.Equal(0, sim.Scheduler.TargetOutputFps);
        Assert.False(sim.Flush(t + 1.0, out _));

        long planned = sim.Plan[^1].Refresh;
        sim.Feed(t + 1.2);                                      // a new frame, right after a Reset
        Assert.Equal(PlannedKind.Real, sim.Plan[^1].Kind);
        Assert.True(sim.Plan[^1].Refresh > planned);
    }

    // ---- broken clock samples ----

    [Theory]
    [InlineData(double.NaN, 0.1, 0.006)]                // capture time
    [InlineData(double.PositiveInfinity, 0.1, 0.006)]
    [InlineData(double.NegativeInfinity, 0.1, 0.006)]
    [InlineData(0.1, double.NaN, 0.006)]                // arrival time
    [InlineData(0.1, double.PositiveInfinity, 0.006)]
    [InlineData(0.1, 0.104, double.NaN)]                // generation time
    [InlineData(0.1, 0.104, double.NegativeInfinity)]
    public void A_non_finite_timing_sample_is_ignored(double capture, double now, double generation)
    {
        var sim = new GameSim(144);
        double t = 0.02;
        for (int n = 0; n < 10; n++) sim.Feed(t + n / 60.0);

        int planned = sim.Plan.Count;
        long last = sim.Plan[^1].Refresh;
        double period = sim.Scheduler.SourcePeriod, delay = sim.Scheduler.Delay;
        double target = sim.Scheduler.TargetOutputFps;

        // A frame with a broken time: the scheduler must not touch the anchor, the estimate or the plan.
        sim.Scheduler.OnSourceFrame(sim.Fed.Count, capture, false, now, generation, sim.Plan);
        Assert.Equal(planned, sim.Plan.Count);
        Assert.Equal(last, sim.Plan[^1].Refresh);
        Assert.Equal(period, sim.Scheduler.SourcePeriod, 12);
        Assert.Equal(delay, sim.Scheduler.Delay, 12);
        Assert.Equal(target, sim.Scheduler.TargetOutputFps, 12);

        // ... and the timeline carries on as if it had never arrived.
        sim.Feed(t + 10 / 60.0);
        Assert.True(sim.Plan.Count > planned);
        Assert.True(sim.Plan[^1].Refresh > last);
        Assert.InRange(sim.Scheduler.SourcePeriod, 1 / 60.0 * 0.9, 1 / 60.0 * 1.1);
        sim.AssertSane();
    }

    [Fact]
    public void A_backwards_capture_time_re_anchors_instead_of_moving_the_previous_frame()
    {
        var sim = new GameSim(144);
        double t = 0.5;
        for (int n = 0; n < 12; n++) sim.Feed(t + n / 60.0);

        int planned = sim.Plan.Count;
        long last = sim.Plan[^1].Refresh;
        double period = sim.Scheduler.SourcePeriod;

        double backwards = t + 5 / 60.0;                        // the clock stepped back mid-stream
        sim.Feed(backwards);
        var frame = sim.Plan[^1];
        Assert.Equal(planned + 1, sim.Plan.Count);              // re-anchored: one real frame, no blend over the jump
        Assert.Equal(PlannedKind.Real, frame.Kind);
        Assert.Equal(sim.Fed[^1], frame.FrameB);
        Assert.Equal(backwards, frame.ContentTime, 12);
        Assert.True(frame.Refresh > last);                      // the plan still only moves forward
        Assert.Equal(period, sim.Scheduler.SourcePeriod, 12);   // the rate estimate survived the jump

        sim.Feed(backwards + 1 / 60.0);                         // and the next frame interpolates from the new anchor
        Assert.True(sim.Plan.Count > planned + 1);
        sim.AssertSane();
    }

    // ---- slot cap ----

    [Fact]
    public void A_stalling_source_never_plans_more_than_the_slot_cap()
    {
        const double hz = 240;
        var sim = new GameSim(hz, followDisplay: true);
        double t = 0.02;
        sim.Feed(t);                                            // anchor
        for (int n = 0; n < 20; n++)
        {
            t += 0.2;                                           // 5 fps: 48 refreshes of content in one stretch
            int before = sim.Plan.Count;
            sim.Feed(t);

            Assert.InRange(sim.Plan.Count - before, 1, 24);     // 48 refreshes of content, capped to one ring
            Assert.Equal(PlannedKind.Real, sim.Plan[^1].Kind);  // the real frame is still there
            Assert.Equal(sim.Fed[^1], sim.Plan[^1].FrameB);
        }
        sim.AssertSane();
        Assert.True(sim.Plan.Count <= 1 + 20 * 24, $"planned {sim.Plan.Count} frames for 21 source frames");
    }

    // ---- variable refresh (event driven) ----

    [Theory]
    [InlineData(144, 85, 85)]                                   // 85 fps on a 144 Hz panel
    [InlineData(120, 110, 110)]                                 // 110 fps on a 120 Hz panel
    [InlineData(144, 90, 45)]                                   // two slots per source frame
    public void Event_driven_spaces_presents_evenly_between_refreshes(double hz, int target, double fps)
    {
        var sim = new GameSim(hz, 2, 1, targetFps: target);
        sim.Scheduler.EventDriven = true;
        double t = 0.02;
        for (int n = 0; n < (int)(fps * 4); n++)
        {
            sim.Feed(t);
            t += 1.0 / fps;
        }
        sim.AssertSane();
        Assert.InRange(sim.Scheduler.TargetOutputFps, 0, hz);    // VRR never asks for more than the panel can scan
        Assert.InRange(sim.Delays.Max(), 0, 0.045);

        // Present times are spaced by the output period, not snapped onto refresh multiples.
        double expected = 1.0 / target;
        double period = sim.Clock.Period;
        var tail = sim.Plan.Skip(2).ToList();
        for (int i = 1; i < tail.Count; i++)
        {
            double delta = tail[i].PresentAt - tail[i - 1].PresentAt;
            Assert.InRange(delta, expected * 0.85, expected * 1.15);
            double refreshMultiple = delta / period;
            Assert.True(Math.Abs(refreshMultiple - Math.Round(refreshMultiple)) > 0.05,
                $"present spacing {delta * 1000:F2} ms is a multiple of the {(1 / period):F0} Hz refresh");
        }

        Assert.InRange(sim.Rate(1, 3), target * 0.9, target * 1.1);
    }

    [Fact]
    public void Event_driven_keeps_refreshes_and_presents_monotonic_when_the_source_drops_slots()
    {
        var sim = new GameSim(144, followDisplay: true);
        sim.Scheduler.EventDriven = true;
        foreach (double capture in GameSim.Captures(144, GameSim.Steady(40), 240)) sim.Feed(capture);
        sim.AssertSane();

        Assert.InRange(sim.Rate(2, 5), 144 * 0.92, 144 * 1.01);
        var plan = sim.Plan;
        for (int i = 2; i < plan.Count; i++)                   // the anchor frame is the warm-up
            Assert.InRange(plan[i].PresentAt - plan[i - 1].PresentAt, 0, sim.Clock.Period * 1.05);
    }

    [Fact]
    public void Event_driven_present_times_are_strictly_monotonic_through_jitter_late_arrivals_and_flush()
    {
        var sim = new GameSim(144, 2, 1, targetFps: 100);
        sim.Scheduler.EventDriven = true;
        var random = new Random(8128);
        double t = 0.02;
        int flushes = 0;
        for (int n = 0; n < 400; n++)
        {
            t += 1.0 / (50 + random.NextDouble() * 70);         // 50..120 fps of frame time
            bool late = n % 43 == 42;                           // a frame the pipeline picked up late
            sim.Feed(t, captureLatency: late ? 0.04 : 0.001 + random.NextDouble() * 0.005);
            if (n % 37 == 36 && sim.Flush(t + 0.08, out var flushed))
            {
                flushes++;
                Assert.True(flushed.PresentAt > 0, "a flushed frame must carry a present time");
            }
        }

        Assert.True(flushes > 5);
        sim.AssertSane();

        var plan = sim.Plan;
        for (int i = 1; i < plan.Count; i++)
        {
            Assert.True(double.IsFinite(plan[i].PresentAt), $"present time {i} is not finite");
            Assert.True(plan[i].PresentAt > plan[i - 1].PresentAt,
                $"present time went backwards at {i}: {plan[i - 1].PresentAt:F6} then {plan[i].PresentAt:F6}");
        }

        // Every plan entry is due at its present time minus the lead and the VRR headroom.
        foreach (var frame in plan)
            Assert.Equal(frame.PresentAt - sim.Scheduler.Lead - sim.Scheduler.VrrHeadroom,
                sim.Scheduler.Deadline(frame), 12);
        Assert.InRange(sim.Delays.Max(), 0, 0.09);
    }

    [Fact]
    public void The_planned_deadline_follows_the_present_time_only_in_event_driven_mode()
    {
        var clock = new VBlankClock(1.0 / 144);
        clock.Update(0, 0);
        var scheduler = new GameScheduler(clock, 2, 1, targetFps: 100);
        var frame = new PlannedFrame(300, PlannedKind.Real, 7, 7, 0f, 2.0, 2.08);
        Assert.True(frame.PresentAt > 0);

        scheduler.EventDriven = false;
        Assert.Equal(clock.TimeOf(300) - scheduler.Lead, scheduler.Deadline(frame), 12);
        Assert.Equal(clock.TimeOf(300) - scheduler.Lead, scheduler.Deadline(300), 12);

        scheduler.EventDriven = true;
        Assert.Equal(2.08 - scheduler.Lead - 0.0005, scheduler.Deadline(frame), 12);
        scheduler.VrrHeadroom = 0.002;
        Assert.Equal(2.08 - scheduler.Lead - 0.002, scheduler.Deadline(frame), 12);

        // A frame without a usable present time (or a fixed-refresh frame) falls back to its refresh.
        Assert.Equal(clock.TimeOf(300) - scheduler.Lead,
            scheduler.Deadline(frame with { PresentAt = 0 }), 12);
        Assert.Equal(clock.TimeOf(300) - scheduler.Lead,
            scheduler.Deadline(frame with { PresentAt = -1 }), 12);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-0.001)]
    [InlineData(-1)]
    public void A_broken_vrr_headroom_is_treated_as_zero(double requested)
    {
        var scheduler = new GameScheduler(new VBlankClock(1.0 / 144));
        Assert.Equal(0.0005, scheduler.VrrHeadroom);
        scheduler.VrrHeadroom = requested;
        Assert.Equal(0, scheduler.VrrHeadroom);
    }

    [Fact]
    public void Reset_clears_the_present_timeline_for_event_driven_plans()
    {
        var sim = new GameSim(144, 2, 1, targetFps: 100);
        sim.Scheduler.EventDriven = true;
        double t = 0.5;
        for (int n = 0; n < 30; n++) sim.Feed(t + n / 50.0);
        double before = sim.Plan[^1].PresentAt;
        Assert.True(before > t + 0.5);

        sim.Scheduler.Reset();
        Assert.True(sim.Scheduler.EventDriven);                 // Reset forgets the source, not the settings

        sim.Feed(0.1);                                          // a fresh anchor well before the old timeline
        var frame = sim.Plan[^1];
        Assert.Equal(PlannedKind.Real, frame.Kind);
        Assert.True(frame.PresentAt > 0);
        Assert.True(frame.PresentAt < before, $"the old present timeline survived Reset: {frame.PresentAt:F6} >= {before:F6}");
        Assert.InRange(frame.PresentAt, 0.1, 0.2);

        double planned = frame.PresentAt;
        int afterReset = sim.Plan.Count;
        for (int n = 1; n < 10; n++) sim.Feed(0.1 + n / 50.0);
        Assert.True(sim.Plan[^1].PresentAt > planned);
        for (int i = afterReset + 1; i < sim.Plan.Count; i++)
        {
            Assert.True(sim.Plan[i].Refresh > sim.Plan[i - 1].Refresh);
            Assert.True(sim.Plan[i].PresentAt > sim.Plan[i - 1].PresentAt);
        }
    }

    [Fact]
    public void Reset_clears_the_present_timeline_for_fixed_refresh_plans()
    {
        var sim = new GameSim(144);
        double t = 0.5;
        for (int n = 0; n < 30; n++) sim.Feed(t + n / 60.0);
        double before = sim.Plan[^1].PresentAt;
        Assert.Equal(sim.Clock.TimeOf(sim.Plan[^1].Refresh), before, 12);

        sim.Scheduler.Reset();
        sim.Feed(0.1);
        Assert.True(sim.Plan[^1].PresentAt < before);
        Assert.True(sim.Plan[^1].PresentAt > 0);
    }

    [Fact]
    public void A_fixed_refresh_plan_still_annotates_every_frame_with_its_refresh_time()
    {
        var sim = new GameSim(144);
        double t = 0.02;
        for (int n = 0; n < 300; n++)
        {
            t += 1.0 / (45 + n % 53);                           // deterministic wobble
            sim.Feed(t, captureLatency: 0.002 + (n % 7) * 0.0005);
            if (n % 41 == 40) sim.Flush(t + 0.06, out _);
        }
        sim.AssertSane();

        var plan = sim.Plan;
        for (int i = 0; i < plan.Count; i++)
        {
            Assert.Equal(sim.Clock.TimeOf(plan[i].Refresh), plan[i].PresentAt, 12);
            if (i > 0) Assert.True(plan[i].PresentAt >= plan[i - 1].PresentAt);
        }
    }

    // ---- helpers ----

    /// <summary>Feeds one phase of a source at a fixed rate, and returns the output rate it produced.</summary>
    private static double FeedPhase(GameSim sim, double fps, double seconds, ref double t)
    {
        int before = sim.Plan.Count;
        double p = sim.Clock.Period;
        for (int n = 0; n < (int)Math.Round(fps * seconds); n++)
        {
            double capture = Math.Ceiling(t / p - 1e-9) * p;
            t += 1.0 / fps;
            sim.Feed(capture);
        }
        return (sim.Plan.Count - before) / seconds;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted[sorted.Count / 2];
    }
}
