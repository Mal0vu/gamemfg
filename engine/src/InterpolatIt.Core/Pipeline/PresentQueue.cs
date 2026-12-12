using InterpolatIt.Core.Gpu;
using InterpolatIt.Timing;

namespace InterpolatIt.Core.Pipeline;

/// <summary>
/// A rendered frame waiting for its display refresh.
/// <para>
/// <see cref="PresentAt"/> is the monotonic time the frame should be submitted for presentation, when the
/// schedule has one (event-driven / variable refresh output); 0 means "not known, use the refresh".
/// </para>
/// </summary>
public readonly record struct QueuedFrame(long Refresh, GpuFrame Frame, PlannedKind Kind, long FrameA, long FrameB,
    float T, double PresentAt = 0);

/// <summary>
/// Frames handed from the pipeline thread to the presenter, ordered by the moment they are meant to be shown:
/// by present time when the schedule gives one (event-driven presentation), otherwise by refresh number.
/// </summary>
public sealed class PresentQueue : IDisposable
{
    /// <summary>
    /// Default window past a frame's present time in which it still counts as on time. Roughly a display refresh
    /// at 85 Hz: a wake-up this late is normal jitter, waiting longer means the frame has been overtaken.
    /// </summary>
    public const double DefaultMaxStaleAge = 0.012;

    private readonly Lock _lock = new();
    private readonly List<QueuedFrame> _frames = new(32);
    private readonly AutoResetEvent _arrived = new(false);

    public int Count
    {
        get { lock (_lock) return _frames.Count; }
    }

    /// <summary>Signalled whenever a frame is enqueued (the presenter waits on it while it has time to spare).</summary>
    public nint ArrivedHandle => _arrived.SafeWaitHandle.DangerousGetHandle();

    /// <summary>The ordering key of a frame: its present time when known, otherwise its refresh number.</summary>
    private static double OrderOf(in QueuedFrame frame) => frame.PresentAt > 0 ? frame.PresentAt : frame.Refresh;

    public void Enqueue(in QueuedFrame frame)
    {
        double key = OrderOf(frame);
        lock (_lock)
        {
            int i = _frames.Count;
            while (i > 0 && OrderOf(_frames[i - 1]) > key) i--;
            if (i > 0 && _frames[i - 1].Refresh == frame.Refresh) _frames[i - 1] = frame;      // same slot: newest wins
            else if (i < _frames.Count && _frames[i].Refresh == frame.Refresh) _frames[i] = frame;
            else _frames.Insert(i, frame);
        }
        _arrived.Set();
    }

    /// <summary>
    /// Takes the frame due at <paramref name="refresh"/>: the latest one planned for that refresh or earlier.
    /// Older ones are discarded and counted in <paramref name="stale"/> (a late frame is still shown, but two
    /// frames never share a refresh).
    /// <para>
    /// With <paramref name="onTimeOnly"/> nothing is taken unless the frame planned for exactly this refresh is
    /// there: early in a refresh interval it is better to wait for it than to show an overdue one in its place.
    /// </para>
    /// </summary>
    public bool TryTakeDue(long refresh, bool onTimeOnly, out QueuedFrame frame, out int stale)
    {
        frame = default;
        stale = 0;
        lock (_lock)
        {
            int due = 0;
            while (due < _frames.Count && _frames[due].Refresh <= refresh) due++;
            if (due == 0) return false;
            if (onTimeOnly && _frames[due - 1].Refresh != refresh) return false;
            frame = _frames[due - 1];
            stale = due - 1;
            _frames.RemoveRange(0, due);
            return true;
        }
    }

    /// <summary>The refresh of the earliest queued frame, or null when the queue is empty.</summary>
    public long? NextRefresh
    {
        get { lock (_lock) return _frames.Count > 0 ? _frames[0].Refresh : null; }
    }

    /// <summary>
    /// The present time of the earliest queued frame, or null when the queue is empty or that frame carries no
    /// present time (a fixed-refresh plan may run with refresh numbers only).
    /// </summary>
    public double? NextPresentAt
    {
        get { lock (_lock) return _frames.Count > 0 && _frames[0].PresentAt > 0 ? _frames[0].PresentAt : null; }
    }

    /// <summary>
    /// Whether <see cref="TryTakeDue"/> would return a frame now, without taking (and thereby owning) it: the
    /// presenter waits on this, so that a frame is only ever removed while the GPU context is held.
    /// </summary>
    public bool HasDue(long refresh, bool onTimeOnly)
    {
        lock (_lock)
        {
            int due = 0;
            while (due < _frames.Count && _frames[due].Refresh <= refresh) due++;
            if (due == 0) return false;
            return !onTimeOnly || _frames[due - 1].Refresh == refresh;
        }
    }

    /// <summary>
    /// Whether <see cref="TryTakeDueByTime"/> would return a frame at <paramref name="dueTime"/>, without taking
    /// it. A frame is due once its present time has passed; with <paramref name="onTimeOnly"/> it must also be no
    /// older than <see cref="DefaultMaxStaleAge"/>, so an early wake-up waits for the frame instead of taking an
    /// already overdue one in its place.
    /// </summary>
    public bool HasDueByTime(double dueTime, bool onTimeOnly)
    {
        lock (_lock)
        {
            int due = DueByTime(dueTime);
            if (due == 0) return false;
            return !onTimeOnly || dueTime - OrderOf(_frames[due - 1]) <= DefaultMaxStaleAge;
        }
    }

    /// <summary>
    /// Takes the frame to present at <paramref name="dueTime"/>: the newest frame whose present time has come.
    /// Any older due frames are discarded and counted in <paramref name="stale"/> - two frames never share one
    /// present. With <paramref name="onTimeOnly"/> nothing is taken while the newest due frame is further past its
    /// present time than <paramref name="maxStaleAge"/>: the caller is then still in time to wait for a better
    /// one. A frame that is late is still shown once the caller gives up waiting.
    /// </summary>
    public bool TryTakeDueByTime(double dueTime, bool onTimeOnly, out QueuedFrame frame, out int stale,
        double maxStaleAge = DefaultMaxStaleAge)
    {
        frame = default;
        stale = 0;
        if (!(maxStaleAge >= 0)) maxStaleAge = DefaultMaxStaleAge;
        lock (_lock)
        {
            int due = DueByTime(dueTime);
            if (due == 0) return false;
            if (onTimeOnly && dueTime - OrderOf(_frames[due - 1]) > maxStaleAge) return false;
            frame = _frames[due - 1];
            stale = due - 1;
            _frames.RemoveRange(0, due);
            return true;
        }
    }

    /// <summary>How many frames at the front of the queue have a present time at or before <paramref name="dueTime"/>.</summary>
    private int DueByTime(double dueTime)
    {
        int due = 0;
        while (due < _frames.Count && OrderOf(_frames[due]) <= dueTime) due++;
        return due;
    }

    public void Clear()
    {
        lock (_lock) _frames.Clear();
    }

    public void Dispose() => _arrived.Dispose();
}
