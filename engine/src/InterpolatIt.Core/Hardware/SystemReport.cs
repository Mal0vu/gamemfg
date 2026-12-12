using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using InterpolatIt.Core.Gpu;
using InterpolatIt.Core.Native;

namespace InterpolatIt.Core.Hardware;

/// <summary>A graphics card in a <see cref="SystemReport"/>.</summary>
public sealed record GpuReport(string Name, string VendorId, string DeviceId, long VramMiB, string? DriverVersion, GpuClass Class,
    IReadOnlyList<string> Engines)
{
    public static GpuReport From(GpuInfo gpu)
    {
        var kind = GpuClassifier.Classify(gpu.VendorId, gpu.Name);
        return new GpuReport(gpu.Name, gpu.VendorId.ToString("X4"), gpu.DeviceId.ToString("X4"), gpu.VramBytes >> 20, gpu.DriverVersion,
            kind, GpuClassifier.Engines(kind));
    }
}

/// <summary>Readings of the NVIDIA driver (NVML). A value the driver does not give is null.</summary>
public sealed record NvidiaReading(string? Driver, uint? TemperatureC, uint? CoreClockMHz, uint? MemoryClockMHz, double? PowerWatts,
    uint? LoadPercent, ulong? VramUsedMiB);

/// <summary>A display and the refresh rate Windows has set for it.</summary>
public sealed record DisplayReport(string Device, int Width, int Height, int RefreshHz)
{
    /// <summary>Windows HDR is on for this display.</summary>
    public bool Hdr { get; init; }

    /// <summary>"SDR content brightness" in nits while HDR is on, otherwise 0.</summary>
    public int SdrWhiteNits { get; init; }
}

/// <summary>
/// What the System block shows, in a form other features can store or send. It holds no names of windows, files or
/// users.
/// </summary>
public sealed record SystemReport(string App, string Windows, IReadOnlyList<GpuReport> Gpus, GpuReport? Selected,
    NvidiaReading? Nvidia, DisplayReport? Display)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static SystemReport Create(string app, IReadOnlyList<GpuInfo> gpus, GpuInfo? selected, NvidiaReading? nvidia, DisplayReport? display)
        => new(app, Environment.OSVersion.Version.ToString(), [.. gpus.Select(GpuReport.From)],
            selected is null ? null : GpuReport.From(selected), nvidia, display);
}

public static class Displays
{
    /// <summary>The display that shows most of a window, or null when it cannot be read.</summary>
    public static DisplayReport? Of(nint window)
    {
        if (window == 0) return null;
        var info = new MONITORINFOEXW { Size = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
        nint monitor = User32.MonitorFromWindow(window, User32.MONITOR_DEFAULTTONEAREST);
        if (monitor == 0 || !User32.GetMonitorInfoW(monitor, ref info)) return null;
        var mode = new DEVMODEW { Size = (ushort)Marshal.SizeOf<DEVMODEW>() };
        // A frequency of 0 or 1 means "the hardware's default", which says nothing.
        if (!EnumDisplaySettingsW(info.Device, -1, ref mode) || mode.Frequency <= 1) return null;
        var color = Capture.DisplayColor.Of(window);
        return new DisplayReport(info.Device, (int)mode.Width, (int)mode.Height, (int)mode.Frequency)
        {
            Hdr = color.Hdr,
            SdrWhiteNits = color.Hdr ? (int)Math.Round(color.SdrWhiteNits) : 0,
        };
    }

    [StructLayout(LayoutKind.Explicit, Size = 220, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(172)] public uint Width;
        [FieldOffset(176)] public uint Height;
        [FieldOffset(184)] public uint Frequency;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsW(string device, int mode, ref DEVMODEW settings);
}
