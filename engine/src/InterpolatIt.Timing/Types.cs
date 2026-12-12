namespace InterpolatIt.Timing;

// All times are seconds on one monotonic clock (QPC converted to double); refreshes are counted display vblanks.

public enum PlannedKind { Real, Interpolated }

/// <summary>One output frame assigned to the display refresh on which it must become visible.</summary>
/// <param name="Refresh">Refresh count (vblank index) the frame is planned for.</param>
/// <param name="FrameA">Older source frame id (the frame itself when <see cref="PlannedKind.Real"/>).</param>
/// <param name="FrameB">Newer source frame id (equal to <paramref name="FrameA"/> when real).</param>
/// <param name="T">Timestep in (0, 1) between A and B; 0 for a real frame.</param>
/// <param name="ContentTime">Source-timeline time this output frame represents (for logging and tests).</param>
/// <param name="PresentAt">Monotonic time the frame should be submitted for presentation (0 when unknown). With variable
/// refresh this is not a vblank instant but the intended present time, which may sit between two refreshes.</param>
public readonly record struct PlannedFrame(long Refresh, PlannedKind Kind, long FrameA, long FrameB, float T,
    double ContentTime = 0, double PresentAt = 0);
