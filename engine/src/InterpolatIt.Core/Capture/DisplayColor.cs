using System.Runtime.InteropServices;
using InterpolatIt.Core.Native;
using Vortice.DXGI;

namespace InterpolatIt.Core.Capture;

/// <summary>
/// How Windows composes the display a window is on. With HDR on, the desktop is composed in linear light (scRGB) and
/// ordinary (SDR) content is drawn at the "SDR content brightness" set in Windows, <see cref="SdrWhiteNits"/>: in scRGB
/// that is the value SdrWhiteNits / 80. An 8-bit capture of such a desktop is not scaled back - it clips at 80 nits,
/// which made the picture about three times too bright and washed out. A 16-bit capture divided by that value is the
/// window's own picture again.
/// </summary>
public sealed record DisplayColor(bool Hdr, double SdrWhiteNits)
{
    /// <summary>scRGB 1.0 is 80 nits.</summary>
    public const double ScRgbWhiteNits = 80;

    public static DisplayColor Sdr => new(false, ScRgbWhiteNits);

    /// <summary>Factor that brings a captured scRGB value back to the window's own 0..1 range.</summary>
    public float CaptureScale => Hdr && SdrWhiteNits > 0 ? (float)(ScRgbWhiteNits / SdrWhiteNits) : 1f;

    /// <summary>The display that shows most of <paramref name="window"/>. SDR when it cannot be read.</summary>
    public static DisplayColor Of(nint window)
    {
        if (window == 0) return Sdr;
        nint monitor = User32.MonitorFromWindow(window, User32.MONITOR_DEFAULTTONEAREST);
        if (monitor == 0 || !IsHdr(monitor)) return Sdr;
        var info = new MONITORINFOEXW { Size = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
        double white = User32.GetMonitorInfoW(monitor, ref info) ? SdrWhiteLevel(info.Device) ?? 0 : 0;
        // Windows' own default when the level cannot be read (the slider's middle position on most systems).
        return new DisplayColor(true, white is >= 80 and <= 1000 ? white : 200);
    }

    private static bool IsHdr(nint monitor)
    {
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success; a++)
            {
                using (adapter)
                {
                    for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput? output).Success; o++)
                    {
                        using (output)
                        {
                            if (output.Description.Monitor != monitor) continue;
                            using var output6 = output.QueryInterfaceOrNull<IDXGIOutput6>();
                            return output6?.Description1.ColorSpace == ColorSpaceType.RgbFullG2084NoneP2020;
                        }
                    }
                }
            }
        }
        catch (SharpGen.Runtime.SharpGenException) { }
        return false;
    }

    // ------------------------------------------------------------------ SDR white level (DisplayConfig)

    private const uint QdcOnlyActivePaths = 2;
    private const int GetSourceName = 1, GetSdrWhiteLevel = 11;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathInfo
    {
        public Luid SourceAdapter;
        public uint SourceId, SourceModeIndex, SourceFlags;
        public Luid TargetAdapter;
        public uint TargetId, TargetModeIndex;
        public int OutputTechnology, Rotation, Scaling;
        public uint RefreshNumerator, RefreshDenominator;
        public int ScanLineOrdering, TargetAvailable;
        public uint TargetFlags, Flags;
    }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct ModeInfo { public int InfoType; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header { public int Type; public uint Size; public Luid Adapter; public uint Id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceName
    {
        public Header Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string GdiName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WhiteLevel { public Header Header; public uint Level; }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] PathInfo[] pathArray, ref uint modes,
        [Out] ModeInfo[] modeArray, nint topology);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int GetSourceNameInfo(ref SourceName request);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int GetWhiteLevelInfo(ref WhiteLevel request);

    /// <summary>The "SDR content brightness" of the display whose GDI name is <paramref name="device"/>, in nits.</summary>
    private static double? SdrWhiteLevel(string device)
    {
        try
        {
            if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out uint pathCount, out uint modeCount) != 0) return null;
            var paths = new PathInfo[pathCount];
            var modes = new ModeInfo[modeCount];
            if (QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, 0) != 0) return null;
            foreach (var path in paths.AsSpan(0, (int)pathCount))
            {
                var name = new SourceName
                {
                    Header = new Header { Type = GetSourceName, Size = (uint)Marshal.SizeOf<SourceName>(), Adapter = path.SourceAdapter, Id = path.SourceId },
                };
                if (GetSourceNameInfo(ref name) != 0 || !string.Equals(name.GdiName, device, StringComparison.OrdinalIgnoreCase)) continue;
                var white = new WhiteLevel
                {
                    Header = new Header { Type = GetSdrWhiteLevel, Size = (uint)Marshal.SizeOf<WhiteLevel>(), Adapter = path.TargetAdapter, Id = path.TargetId },
                };
                return GetWhiteLevelInfo(ref white) == 0 ? white.Level / 1000.0 * ScRgbWhiteNits : null;
            }
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { }
        return null;
    }
}

/// <summary>
/// Reads <see cref="DisplayColor"/> for a window every two seconds on a thread pool timer, so that the pipeline sees
/// HDR switched on or off (or the window moved to another display) without spending its own time on it.
/// </summary>
public sealed class DisplayColorWatch : IDisposable
{
    private readonly nint _window;
    private readonly Timer _timer;
    private volatile DisplayColor _current;

    public DisplayColorWatch(nint window)
    {
        _window = window;
        _current = DisplayColor.Of(window);
        _timer = new Timer(_ => _current = DisplayColor.Of(_window), null, 2000, 2000);
    }

    public DisplayColor Current => _current;

    public void Dispose() => _timer.Dispose();
}
