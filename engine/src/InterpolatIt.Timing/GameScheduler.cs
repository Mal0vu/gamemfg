namespace InterpolatIt.Timing;

public enum GamePacingMode
{
    /// <summary>Output on Factor times the source's own rate, up to the display's rate.</summary>
    Multiplier,

    /// <summary>Output at a fixed rate, up to the display's rate.</summary>
    TargetFps,

    /// <summary>Output on every refresh of the display, whatever the source's rate.</summary>
    MatchDisplay,
}

/// <summary>
/// Plans the output frames of a game source: which frame (a real one, or an interpolation at timestep t) belongs on
/// which display refresh.
/// <para>
/// A game has no stable cadence to lock onto and no future frames to wait for, so nothing is estimated, locked or
/// re-anchored: when frame B arrives the stretch between the previous frame A and B is spread over as many refreshes
/// as the chosen rate allows, and the newest frame is never dropped. The plan is planned forward, so the only source
/// of latency is the generation time plus the present lead; a hard cap on that latency limits how many slots an
/// interpolation may occupy rather than delaying the real frame. The plan restarts only on a pause and on a capture
/// time that went backwards, and a sample with a broken (non-finite) time is ignored outright.
/// </para>
/// <para>
/// With <see cref="EventDriven"/> the plan stops quantising presentation to vblank instants: slots are spaced evenly
/// at the inverse of the output rate and only the refresh count is derived from the resulting present time. This is
/// what a variable refresh display needs, and every frame carries that present time in
/// <see cref="PlannedFrame.PresentAt"/>.
/// </para>
/// </summary>
public sealed class GameScheduler
{
    /// <summary>A gap longer than this is a pause (alt-tab, loading screen): the plan restarts from the new frame.</summary>
    private const double PauseFloor = 0.25;

    /// <summary>Most output frames one source frame may be spread over: a stall must not fill a whole ring buffer.</summary>
    private const int MaxSlots = 24;

    private readonly VBlankClock _clock;
    private int _factor;

    private bool _anchored;
    private long _prevId;
    private double _prevTime;
    private long _lastPlanned = long.MinValue;

    // Newest present time handed out: every plan, however it was anchored, continues from here, so the presented
    // timeline never steps back even when a present time is measured against a restarted clock.
    private double _lastPresentAt = double.NegativeInfinity;

    // Fractional part of the slots-per-stretch count: an output rate that is not a whole multiple of the source rate
    // alternates between neighbouring slot counts instead of losing the remainder every frame.
    private double _slotCarry;

    private double _vrrHeadroom = 0.0005;

    // The newest real frame the delay pipeline is responsible for: the anchor frame, or one a flush just emitted. The
    // newest frame of a further plan is not marked here, because that plan may still sit in a queue nobody has drained.
    private long _lastShownReal = -1;

    public GameScheduler(VBlankClock clock, int factor = 2, int lag = 1, int? targetFps = null, bool followDisplay = false)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));

        if (followDisplay)
        {
            Mode = GamePacingMode.MatchDisplay;
        }
        else if (targetFps is int target)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(target);
            TargetFps = target;
            Mode = GamePacingMode.TargetFps;
        }
        else
        {
            Mode = GamePacingMode.Multiplier;
        }

        FollowDisplay = followDisplay;
        Factor = factor;
        Lag = Math.Max(1, lag);
    }

    /// <summary>Requested multiplier N, kept between 2 and 4.</summary>
    public int Factor
    {
        get => _factor;
        set => _factor = Math.Clamp(value, 2, 4);
    }

    /// <summary>The fixed output rate, or null when <see cref="Mode"/> is not <see cref="GamePacingMode.TargetFps"/>.</summary>
    public int? TargetFps { get; }

    public bool FollowDisplay { get; }

    public GamePacingMode Mode { get; }

    /// <summary>L: a frame presented during refresh interval u is the one on screen for refresh u + L.</summary>
    public int Lag { get; private set; }

    /// <summary>phi: position inside the refresh interval at which Present is called (0..1).</summary>
    public double Phase { get; set; } = 0.5;

    /// <summary>Safety margin kept between "frame ready" and its deadline.</summary>
    public double Guard { get; set; } = 0.001;

    /// <summary>
    /// Plans for a variable refresh display: output frames are spaced evenly at the inverse of the output rate
    /// instead of being snapped onto display refreshes. Off by default, which keeps the fixed refresh plan.
    /// </summary>
    public bool EventDriven { get; set; }

    /// <summary>
    /// Extra margin kept before the present time of an event-driven frame, covering the drift between the planned
    /// cadence and the panel's actual scan-out. Never negative; a non-finite value is treated as zero.
    /// </summary>
    public double VrrHeadroom
    {
        get => _vrrHeadroom;
        set => _vrrHeadroom = double.IsFinite(value) && value > 0 ? value : 0;
    }

    /// <summary>A slot this close (in timestep) to a real frame shows the real frame instead of an interpolation.</summary>
    public double Epsilon { get; set; } = 0.05;

    /// <summary>Hard ceiling on how far an output frame may sit after the source frame it belongs to.</summary>
    public double MaxDelay { get; set; } = 0.045;

    /// <summary>Time between the newest source frame and the produced frame it feeds; bounded by the cap.</summary>
    public double Delay { get; private set; }

    /// <summary>Smoothed source frame period, or NaN before the second frame.</summary>
    public double SourcePeriod { get; private set; } = double.NaN;

    /// <summary>Output frames per second the current plan aims at (never above the display's rate).</summary>
    public double TargetOutputFps { get; private set; }

    /// <summary>Seconds between a source frame's capture and the refresh its newest output frame is planned for.</summary>
    public double Lead => Math.Max(0, (Lag - Phase) * _clock.Period);

    /// <summary>Latest capture time a frame may have and still make <paramref name="refresh"/>.</summary>
    public double Deadline(long refresh) => _clock.TimeOf(refresh) - Lead;

    /// <summary>
    /// Latest capture time a frame may have and still be presented on time. An event-driven frame knows the instant
    /// it is due, so the deadline follows that present time (with the VRR headroom); otherwise it is the refresh.
    /// </summary>
    public double Deadline(in PlannedFrame frame)
        => EventDriven && frame.PresentAt > 0
            ? frame.PresentAt - Lead - VrrHeadroom
            : _clock.TimeOf(frame.Refresh) - Lead;

    /// <summary>Interpolation slots given up so the real frames kept their latency cap.</summary>
    public long DroppedByCapCount { get; private set; }

    /// <summary>Forgets the source: the next frame re-anchors the plan.</summary>
    public void Reset()
    {
        _anchored = false;
        _prevId = 0;
        _prevTime = 0;
        _lastPlanned = long.MinValue;
        _lastPresentAt = double.NegativeInfinity;
        _slotCarry = 0;
        _lastShownReal = -1;
        SourcePeriod = double.NaN;
        Delay = 0;
        TargetOutputFps = 0;
    }

    /// <summary>Adopts a measured present lag. Unlike a video pipeline nothing is replayed, so the plan is not slid.</summary>
    public void OnLagChanged(int newLag)
    {
        Lag = Math.Max(1, newLag);
    }

    /// <summary>
    /// Plans the output frames for the stretch that ends with <paramref name="frameId"/>. <paramref name="now"/> is
    /// the time the frame became available, <paramref name="generation"/> how long producing an output frame takes.
    /// A sample with a non-finite time is ignored, and a capture time that went backwards re-anchors the plan, so one
    /// broken clock reading cannot poison the estimate or drive <see cref="_prevTime"/> behind the newest frame.
    /// </summary>
    public void OnSourceFrame(long frameId, double captureTime, bool cutBefore, double now, double generation,
        List<PlannedFrame> plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!double.IsFinite(captureTime) || !double.IsFinite(now) || !double.IsFinite(generation)) return;

        if (!_anchored || captureTime - _prevTime > PauseFloor || captureTime < _prevTime)
        {
            _prevId = frameId;
            _prevTime = captureTime;
            _anchored = true;
            _slotCarry = 0;

            if (EventDriven)
            {
                double eventPresentAt = AdvancePresentAt(Math.Max(captureTime, now + Lead + Guard), TargetPeriod(),
                    spaceFromLast: true);
                long eventRefresh = Math.Max(_lastPlanned + 1, _clock.FirstAtOrAfter(eventPresentAt));
                plan.Add(new PlannedFrame(eventRefresh, PlannedKind.Real, frameId, frameId, 0f, captureTime, eventPresentAt));
                _lastPlanned = eventRefresh;
                _lastShownReal = frameId;
                Delay = Math.Max(0, eventPresentAt - captureTime);
                return;
            }

            long refresh = Math.Max(_lastPlanned + 1, _clock.FirstAtOrAfter(now + Lead + Guard));
            double presentAt = PresentFor(refresh);
            plan.Add(new PlannedFrame(refresh, PlannedKind.Real, frameId, frameId, 0f, captureTime, presentAt));
            _lastPlanned = refresh;
            _lastShownReal = frameId;
            Delay = Math.Max(0, _clock.TimeOf(refresh) - captureTime);
            return;
        }

        double gap = Math.Clamp(captureTime - _prevTime, 1e-4, PauseFloor);
        SourcePeriod = double.IsNaN(SourcePeriod) ? gap : 0.8 * SourcePeriod + 0.2 * gap;

        double displayRate = 1.0 / _clock.Period;
        double targetRate = Mode switch
        {
            GamePacingMode.MatchDisplay => displayRate,
            GamePacingMode.TargetFps => Math.Min(TargetFps!.Value, displayRate),
            _ => Math.Min(Factor / SourcePeriod, displayRate),
        };
        TargetOutputFps = targetRate;

        if (EventDriven)
        {
            // A variable refresh display takes a frame whenever it arrives, so the stretch is spaced evenly in time and
            // only the refresh count is looked up afterwards.
            PlanEventDriven(frameId, captureTime, cutBefore, now, generation, gap, targetRate, plan);
            return;
        }

        // How many output frames the stretch between A and B is worth, never more than one ring can hold.
        int totalSlots = Mode == GamePacingMode.Multiplier
            ? Math.Max(1, Math.Min(MaxSlots, Math.Min(Factor, (int)Math.Round(SourcePeriod / _clock.Period))))
            : Math.Max(1, Math.Min(MaxSlots, Math.Min(
                Math.Max(1, (int)Math.Round(gap / _clock.Period)),
                (int)Math.Round(gap * targetRate))));

        // The cap never costs the real frame: it only limits how many interpolations may sit in front of it.
        double effectiveMaxDelay = Math.Max(MaxDelay, 1.35 * SourcePeriod + Guard + Lead);
        long firstRefresh = Math.Max(_lastPlanned + 1, _clock.FirstAtOrAfter(now + Math.Max(0, generation) + Lead + Guard));

        double stepRefreshes = Math.Max(1.0, gap / totalSlots / _clock.Period);
        long lastRefresh = firstRefresh + (long)Math.Round((totalSlots - 1) * stepRefreshes);
        while (totalSlots > 1 && _clock.TimeOf(lastRefresh) > captureTime + effectiveMaxDelay)
        {
            totalSlots--;
            DroppedByCapCount++;
            stepRefreshes = Math.Max(1.0, gap / totalSlots / _clock.Period);
            lastRefresh = firstRefresh + (long)Math.Round((totalSlots - 1) * stepRefreshes);
        }

        for (int k = 1; k <= totalSlots; k++)
        {
            long refresh = Math.Max(_lastPlanned + 1, firstRefresh + (long)Math.Round((k - 1) * stepRefreshes));
            double presentAt = PresentFor(refresh);
            plan.Add(k == totalSlots
                ? new PlannedFrame(refresh, PlannedKind.Real, frameId, frameId, 0f, captureTime, presentAt)
                : Slot(k, totalSlots, refresh, presentAt, cutBefore, frameId, captureTime));
            _lastPlanned = refresh;
        }

        Delay = Math.Max(0, _clock.TimeOf(_lastPlanned) - captureTime);
        _prevId = frameId;
        _prevTime = captureTime;
    }

    /// <summary>
    /// The variable refresh plan: the stretch is cut into as many slots as the output rate is worth, and those slots
    /// are spaced by the output period from the previous present rather than snapped onto refreshes.
    /// </summary>
    private void PlanEventDriven(long frameId, double captureTime, bool cutBefore, double now, double generation,
        double gap, double targetRate, List<PlannedFrame> plan)
    {
        double spacing = 1.0 / targetRate;
        if (!double.IsFinite(spacing) || spacing <= 0) spacing = _clock.Period;

        double effectiveMaxDelay = Math.Max(MaxDelay, 1.35 * SourcePeriod + Guard + Lead);

        // Carrying the remainder keeps the long-run output rate on the target instead of rounding it every frame.
        double wanted = gap * targetRate + _slotCarry;
        if (!double.IsFinite(wanted)) wanted = 1;
        wanted = Math.Clamp(wanted, 0, MaxSlots);
        int slots = Math.Clamp((int)Math.Round(wanted), 1, MaxSlots);
        _slotCarry = slots >= MaxSlots ? 0 : Math.Clamp(wanted - slots, -1, 1);

        // Continue the cadence from the previous present, but never present before the frame can exist.
        double first = AdvancePresentAt(now + Math.Max(0, generation) + Lead + Guard, spacing, spaceFromLast: true);
        while (slots > 1 && first + (slots - 1) * spacing > captureTime + effectiveMaxDelay)
        {
            slots--;
            DroppedByCapCount++;
        }

        double presentAt = first;
        for (int k = 1; k <= slots; k++)
        {
            if (k > 1) presentAt = AdvancePresentAt(presentAt, spacing, spaceFromLast: false);
            long refresh = Math.Max(_lastPlanned + 1, _clock.FirstAtOrAfter(presentAt));
            plan.Add(k == slots
                ? new PlannedFrame(refresh, PlannedKind.Real, frameId, frameId, 0f, captureTime, presentAt)
                : Slot(k, slots, refresh, presentAt, cutBefore, frameId, captureTime));
            _lastPlanned = refresh;
            presentAt += spacing;
        }

        Delay = Math.Max(0, _lastPresentAt - captureTime);
        _prevId = frameId;
        _prevTime = captureTime;
    }

    private PlannedFrame Slot(int k, int slots, long refresh, double presentAt, bool cut, long frameId, double captureTime)
    {
        if (cut)
        {
            bool newest = k * 2 >= slots;
            return newest
                ? new PlannedFrame(refresh, PlannedKind.Real, frameId, frameId, 0f, captureTime, presentAt)
                : new PlannedFrame(refresh, PlannedKind.Real, _prevId, _prevId, 0f, _prevTime, presentAt);
        }

        float t = (float)k / slots;
        double content = _prevTime + t * (captureTime - _prevTime);
        if (t <= Epsilon) return new PlannedFrame(refresh, PlannedKind.Real, _prevId, _prevId, 0f, _prevTime, presentAt);
        if (t >= 1f - Epsilon) return new PlannedFrame(refresh, PlannedKind.Real, frameId, frameId, 0f, captureTime, presentAt);
        return new PlannedFrame(refresh, PlannedKind.Interpolated, _prevId, frameId, t, content, presentAt);
    }

    /// <summary>Seconds between two event-driven presents: the inverse of the current output rate.</summary>
    private double TargetPeriod()
    {
        double rate = TargetOutputFps;
        if (!double.IsFinite(rate) || rate <= 0) rate = 1.0 / _clock.Period;
        double period = 1.0 / rate;
        return double.IsFinite(period) && period > 0 ? period : _clock.Period;
    }

    /// <summary>
    /// Hands out the next present time: finite, and never earlier than the previous one (plus a slot when the caller is
    /// continuing the cadence). A broken candidate falls back to the previous time instead of poisoning the timeline.
    /// </summary>
    private double AdvancePresentAt(double candidate, double spacing, bool spaceFromLast)
    {
        double floor = _lastPresentAt;
        if (spaceFromLast && double.IsFinite(floor)) floor += Math.Max(0, spacing);
        if (!double.IsFinite(candidate)) candidate = double.IsFinite(floor) ? floor : 0;
        if (double.IsFinite(floor) && candidate < floor) candidate = floor;
        if (!double.IsFinite(candidate)) candidate = 0;
        _lastPresentAt = candidate;
        return candidate;
    }

    /// <summary>The present time of a fixed refresh plan: the refresh instant, kept non-decreasing.</summary>
    private double PresentFor(long refresh) => AdvancePresentAt(_clock.TimeOf(refresh), 0, spaceFromLast: false);

    /// <summary>
    /// Shows the newest real frame again, for when the plan ran dry (the source went quiet) and the display would
    /// otherwise be left without a frame. Returns false when the newest real frame is already the shown one.
    /// </summary>
    public bool Flush(double now, out PlannedFrame frame)
    {
        if (_anchored && _lastShownReal != _prevId)
        {
            if (EventDriven)
            {
                double presentAt = AdvancePresentAt(now + Lead + Guard, TargetPeriod(), spaceFromLast: true);
                long eventRefresh = Math.Max(_lastPlanned + 1, _clock.FirstAtOrAfter(presentAt));
                frame = new PlannedFrame(eventRefresh, PlannedKind.Real, _prevId, _prevId, 0f, _prevTime, presentAt);
                _lastPlanned = eventRefresh;
                _lastShownReal = _prevId;
                return true;
            }

            long refresh = Math.Max(_lastPlanned + 1, _clock.FirstAtOrAfter(now + Lead + Guard) + 1);
            frame = new PlannedFrame(refresh, PlannedKind.Real, _prevId, _prevId, 0f, _prevTime, PresentFor(refresh));
            _lastPlanned = refresh;
            _lastShownReal = _prevId;
            return true;
        }

        frame = default;
        return false;
    }
}
