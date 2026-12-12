using System.Globalization;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace InterpolatIt.Core.Gpu;

/// <summary>A graphics card as Direct3D reports it. The LUID is only valid until the next restart.</summary>
public sealed record GpuInfo(long Luid, string Name, uint VendorId, uint DeviceId)
{
    /// <summary>Identifies the card model across restarts.</summary>
    public string Id => $"{VendorId:X4}:{DeviceId:X4}";
    public bool IsNvidia => VendorId == 0x10DE;

    /// <summary>Dedicated video memory.</summary>
    public long VramBytes { get; init; }

    /// <summary>Version of the display driver as Windows counts it, such as 32.0.16.2147, or null.</summary>
    public string? DriverVersion { get; init; }
}

/// <summary>
/// The single Direct3D 11 device shared by capture, analysis, synthesis and presentation.
/// <para>
/// The immediate context is one piece of state that several threads use: the pipeline and the presenter. Every
/// sequence of calls therefore runs inside <see cref="UseContext"/>, which holds Direct3D's own multithread lock:
/// a sequence of ours is never cut in two by another thread's calls. Nothing blocks on the GPU while inside —
/// use <see cref="WaitForGpu"/> (outside) before a read-back.
/// </para>
/// </summary>
public sealed class GpuDevice : IDisposable
{
    private readonly ID3D11Multithread? _multithread;
    private readonly Lock _sync = new();
    private readonly ID3D11DeviceContext4? _context4;
    private readonly ID3D11Fence? _fence;
    private readonly ID3D11Query? _eventQuery;
    private readonly AutoResetEvent _fenceEvent = new(false);
    private ulong _fenceValue;

    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public AdapterDescription1 Adapter { get; }

    /// <summary>
    /// Exclusive use of the immediate context until the returned scope is disposed
    /// (<c>using (gpu.UseContext()) { ... }</c>). Re-entrant. Do not take other locks that a Media Foundation
    /// callback may hold while inside.
    /// </summary>
    public ContextScope UseContext() => new(this);

    public readonly struct ContextScope : IDisposable
    {
        private readonly GpuDevice _gpu;

        internal ContextScope(GpuDevice gpu)
        {
            _gpu = gpu;
            gpu._sync.Enter();
            gpu._multithread?.Enter();
        }

        public void Dispose()
        {
            _gpu._multithread?.Leave();
            _gpu._sync.Exit();
        }
    }

    /// <summary>True when GPU completion is awaited through a D3D11.4 fence (an event query is the fallback).</summary>
    public bool UsesFence => _fence is not null;

    private GpuDevice(ID3D11Device device, ID3D11DeviceContext context, AdapterDescription1 adapter)
    {
        Device = device;
        Context = context;
        Adapter = adapter;

        // Calls made on other threads (the capture's, Media Foundation's) are serialised by Direct3D itself.
        _multithread = device.QueryInterfaceOrNull<ID3D11Multithread>();
        _multithread?.SetMultithreadProtected(true);

        var device5 = device.QueryInterfaceOrNull<ID3D11Device5>();
        _context4 = context.QueryInterfaceOrNull<ID3D11DeviceContext4>();
        if (device5 is not null && _context4 is not null)
        {
            try { _fence = device5.CreateFence(0, FenceFlags.None); }
            catch (SharpGen.Runtime.SharpGenException) { _fence = null; }
        }
        device5?.Dispose();
        if (_fence is null)
            _eventQuery = device.CreateQuery(QueryType.Event, QueryFlags.None);
    }

    /// <summary>
    /// The hardware adapters, fastest first. A card that a virtual display driver lists again appears once; two
    /// identical cards stay separate entries, because dual-GPU offload needs both of them selectable.
    /// </summary>
    public static IReadOnlyList<GpuInfo> List()
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory6>();
        var found = new List<GpuInfo>();
        for (uint i = 0; factory.EnumAdapterByGpuPreference(i, GpuPreference.HighPerformance, out IDXGIAdapter1? adapter).Success; i++)
        {
            using (adapter)
            {
                var desc = adapter!.Description1;
                var info = new GpuInfo(LuidToInt64(desc.Luid), desc.Description.Trim(), (uint)desc.VendorId, (uint)desc.DeviceId)
                {
                    VramBytes = (long)(ulong)desc.DedicatedVideoMemory,
                    DriverVersion = DriverVersion(adapter),
                };
                if ((desc.Flags & AdapterFlags.Software) == 0 && !found.Any(known => known.Luid == info.Luid)) found.Add(info);
            }
        }
        return found;
    }

    private static string? DriverVersion(IDXGIAdapter1 adapter)
    {
        try
        {
            return adapter.CheckInterfaceSupport(typeof(IDXGIDevice), out long v)
                ? $"{(v >> 48) & 0xFFFF}.{(v >> 32) & 0xFFFF}.{(v >> 16) & 0xFFFF}.{v & 0xFFFF}" : null;
        }
        catch (SharpGen.Runtime.SharpGenException) { return null; }
    }

    /// <summary>Creates the device on the adapter with the given LUID, or on the high-performance adapter.</summary>
    public static GpuDevice Create(long? adapterLuid = null)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory6>();
        IDXGIAdapter1? chosen = null;
        for (uint i = 0; factory.EnumAdapterByGpuPreference(i, GpuPreference.HighPerformance, out IDXGIAdapter1? adapter).Success; i++)
        {
            var desc = adapter!.Description1;
            bool usable = (desc.Flags & AdapterFlags.Software) == 0
                          && (adapterLuid is null || LuidToInt64(desc.Luid) == adapterLuid);
            if (usable && chosen is null) chosen = adapter;
            else adapter.Dispose();
        }
        if (chosen is null)
            throw new InvalidOperationException(adapterLuid is null
                ? "No hardware Direct3D adapter found."
                : "The selected graphics card is no longer available.");

        using (chosen)
        {
            FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0];
            D3D11.D3D11CreateDevice(chosen, DriverType.Unknown, DeviceCreationFlags.BgraSupport, levels,
                out ID3D11Device device, out ID3D11DeviceContext context).CheckError();
            return new GpuDevice(device, context, chosen.Description1);
        }
    }

    public static long LuidToInt64(Vortice.Luid luid) => luid;

    /// <summary>
    /// The adapter that drives the display showing <paramref name="hwnd"/>, or null when it cannot be told
    /// (window gone, an output DXGI does not list, or DXGI refusing the query). A different adapter than the one
    /// inference runs on means the frames cross cards: dual-GPU offload.
    /// </summary>
    public static long? DisplayAdapterLuidForWindow(nint hwnd)
    {
        if (hwnd == 0) return null;
        try
        {
            nint monitor = Native.User32.MonitorFromWindow(hwnd, Native.User32.MONITOR_DEFAULTTONEAREST);
            if (monitor == 0) return null;
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success; a++)
            {
                bool found = false;
                using (adapter)
                {
                    for (uint o = 0; adapter!.EnumOutputs(o, out IDXGIOutput? output).Success; o++)
                    {
                        using (output)
                        {
                            if (output!.Description.Monitor == monitor)
                            {
                                found = true;
                                break;
                            }
                        }
                    }
                    if (found) return LuidToInt64(adapter.Description1.Luid);
                }
            }
        }
        catch (SharpGen.Runtime.SharpGenException) { }
        return null;
    }

    /// <summary>
    /// The card a selector names, from the ones <see cref="List"/> returned: empty or "auto" means "pick the
    /// primary one" (null), "secondary"/"offload" the second card, then an exact model id, an exact LUID, a small
    /// index and finally a piece of the card's name.
    /// </summary>
    public static GpuInfo? ResolveAdapter(IReadOnlyList<GpuInfo> cards, string? selector)
    {
        if (cards.Count == 0) return null;
        string value = selector?.Trim() ?? "";
        if (value.Length == 0 || value.Equals("auto", StringComparison.OrdinalIgnoreCase)) return null;
        if (value.Equals("secondary", StringComparison.OrdinalIgnoreCase) || value.Equals("offload", StringComparison.OrdinalIgnoreCase))
            return cards.Count > 1 ? cards[1] : null;
        foreach (var card in cards)
            if (card.Id.Equals(value, StringComparison.OrdinalIgnoreCase)) return card;
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long luid))
            foreach (var card in cards)
                if (card.Luid == luid) return card;
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) && index >= 0 && index < cards.Count)
            return cards[index];
        foreach (var card in cards)
            if (card.Name.Contains(value, StringComparison.OrdinalIgnoreCase)) return card;
        return null;
    }

    /// <summary>
    /// Asks the GPU scheduler to run this device's work ahead of other work: the few small draws and copies per
    /// refresh must not queue behind our own inference or another application's rendering, or a frame reaches
    /// the compositor one refresh late. (Measured: with the GPU clocked down at light load and a second GPU
    /// client active, a third of the presents made during an inference were shown a refresh late.)
    /// Returns a short description of what was granted.
    /// </summary>
    public string RaiseSchedulingPriority()
    {
        string device = "device priority unchanged";
        using (var dxgi = Device.QueryInterfaceOrNull<IDXGIDevice>())
        {
            if (dxgi is not null && dxgi.SetGPUThreadPriority(7).Success) device = "device priority +7";
        }
        // The process-wide class needs no privilege up to "high"; "realtime" would need SeIncreaseBasePriority.
        int status = Native.Gdi32.D3DKMTSetProcessSchedulingPriorityClass(Native.Kernel32.GetCurrentProcess(),
            Native.Gdi32.D3DKMT_SCHEDULINGPRIORITYCLASS_HIGH);
        return status == 0 ? $"{device}, process class high" : $"{device}, process class unchanged (0x{status:X8})";
    }

    /// <summary>
    /// Flushes and blocks until everything submitted so far has executed on the GPU. Call without holding
    /// <see cref="Sync"/>; other threads can keep submitting while this one waits.
    /// </summary>
    public void WaitForGpu()
    {
        if (_fence is not null)
        {
            ulong value;
            using (UseContext())
            {
                value = ++_fenceValue;
                _context4!.Signal(_fence, value);
                Context.Flush();
            }
            _fence.SetEventOnCompletion(value, _fenceEvent);
            _fenceEvent.WaitOne();
            return;
        }

        using (UseContext())
        {
            Context.End(_eventQuery!);
            Context.Flush();
        }
        var spin = new SpinWait();
        while (true)
        {
            using (UseContext())
            {
                if (Context.GetData(_eventQuery!, AsyncGetDataFlags.DoNotFlush, out int done) && done != 0)
                    return;
            }
            spin.SpinOnce();
        }
    }

    /// <summary>Copies a BGRA8 texture to system memory (diagnostics: it stalls the pipeline for a moment).</summary>
    public unsafe byte[] ReadBack(ID3D11Texture2D texture, int width, int height)
    {
        var desc = new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)width, (uint)height, 1, 1,
            BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
        using var staging = Device.CreateTexture2D(desc);
        var pixels = new byte[width * height * 4];
        using (UseContext())
        {
            Context.CopySubresourceRegion(staging, 0, 0, 0, 0, texture, 0, new Vortice.Mathematics.Box(0, 0, 0, width, height, 1));
            var map = Context.Map(staging, 0, MapMode.Read);
            try
            {
                fixed (byte* dst = pixels)
                {
                    for (int y = 0; y < height; y++)
                        Buffer.MemoryCopy((byte*)map.DataPointer + (long)y * map.RowPitch, dst + (long)y * width * 4, width * 4, width * 4);
                }
            }
            finally
            {
                Context.Unmap(staging, 0);
            }
        }
        return pixels;
    }

    public void Dispose()
    {
        _multithread?.Dispose();
        _fence?.Dispose();
        _eventQuery?.Dispose();
        _context4?.Dispose();
        _fenceEvent.Dispose();
        Context.ClearState();
        Context.Flush();
        Context.Dispose();
        Device.Dispose();
    }
}
