using System.Runtime.InteropServices;
using InterpolatIt.Core.Gpu;
using InterpolatIt.Core.Native;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace InterpolatIt.Core.Capture;

/// <summary>
/// One frame handed out by the capture pool. The texture belongs to the pool: copy what you need and dispose the
/// frame at once, or the pool runs out of buffers and capture stalls.
/// </summary>
public sealed class CapturedFrame : IDisposable
{
    private Direct3D11CaptureFrame? _frame;

    public ID3D11Texture2D Texture { get; }

    /// <summary>Size of the valid picture; the texture can be larger while the pool has not been resized yet.</summary>
    public int ContentWidth { get; }
    public int ContentHeight { get; }

    /// <summary>Time at which the compositor rendered this frame, in seconds on the QPC clock.</summary>
    public double Time { get; }

    /// <summary>Dirty rectangles reported by the system (-1 when the feature is unavailable).</summary>
    public int DirtyRegionCount { get; }
    public long DirtyArea { get; }

    internal CapturedFrame(Direct3D11CaptureFrame frame, ID3D11Texture2D texture, int dirtyCount, long dirtyArea)
    {
        _frame = frame;
        Texture = texture;
        ContentWidth = frame.ContentSize.Width;
        ContentHeight = frame.ContentSize.Height;
        Time = Qpc.FromTimeSpan(frame.SystemRelativeTime);
        DirtyRegionCount = dirtyCount;
        DirtyArea = dirtyArea;
    }

    public void Dispose()
    {
        Texture.Dispose();
        _frame?.Dispose();
        _frame = null;
    }
}

/// <summary>
/// Captures one window with Windows.Graphics.Capture: it reads the window's own DWM visual, so it works for any
/// renderer and keeps working when the window is covered by our overlay.
/// </summary>
public sealed class WgcCapture : IDisposable
{
    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint window, in Guid iid);
        nint CreateForMonitor(nint monitor, in Guid iid);
    }

    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        nint GetInterface(in Guid iid);
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);

    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidTexture2D = typeof(ID3D11Texture2D).GUID;

    private const int PoolBuffers = 2;

    private readonly GpuDevice _gpu;
    private readonly IDirect3DDevice _winrtDevice;
    private readonly GraphicsCaptureItem _item;                 // fields keep the WinRT objects alive; if the GC
    private readonly Direct3D11CaptureFramePool _pool;          // finalises them, capture stops without an error
    private readonly GraphicsCaptureSession _session;
    private readonly AutoResetEvent _frameSignal = new(false);
    private readonly Lock _callbackGate = new();
    private SizeInt32 _poolSize;
    private bool _dirtyRegions;
    private long _arrived;
    private volatile bool _closed;

    public nint Window { get; }

    /// <summary>Signalled whenever the pool has a new frame; wait on it, then drain with <see cref="TryAcquire"/>.</summary>
    public WaitHandle FrameSignal => _frameSignal;

    /// <summary>The captured window was closed.</summary>
    public bool IsClosed => _closed;

    public long FramesArrived => Interlocked.Read(ref _arrived);
    public bool BorderRemoved { get; }
    public bool UpdateIntervalLifted { get; }
    public bool DirtyRegionsAvailable => _dirtyRegions;

    /// <summary>Frames come as 16-bit floating point scRGB (for a display in HDR) instead of 8-bit BGRA.</summary>
    public bool HighDynamicRange { get; private set; }

    private DirectXPixelFormat PixelFormat => HighDynamicRange
        ? DirectXPixelFormat.R16G16B16A16Float : DirectXPixelFormat.B8G8R8A8UIntNormalized;

    public WgcCapture(GpuDevice gpu, nint hwnd, bool highDynamicRange = false)
    {
        HighDynamicRange = highDynamicRange;
        if (!GraphicsCaptureSession.IsSupported())
            throw new NotSupportedException("Windows.Graphics.Capture is not supported on this system.");
        _gpu = gpu;
        Window = hwnd;

        GraphicsCaptureItem? item = null;
        Direct3D11CaptureFramePool? pool = null;
        GraphicsCaptureSession? session = null;
        try
        {
            using (var dxgiDevice = gpu.Device.QueryInterface<IDXGIDevice>())
            {
                Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out nint inspectable));
                try { _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable); }
                finally { Marshal.Release(inspectable); }
            }

            var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
            nint itemPointer;
            try
            {
                itemPointer = interop.CreateForWindow(hwnd, in IidGraphicsCaptureItem);
            }
            catch (Exception e) when (e is UnauthorizedAccessException || (e is COMException com && com.HResult == unchecked((int)0x80070005)))
            {
                throw new InvalidOperationException(
                    "Access denied capturing the game window (it likely runs as administrator or is protected by anti-cheat). " +
                    "Close the app and run AIVideoFrameGeneration.exe as Administrator.", e);
            }
            try { item = GraphicsCaptureItem.FromAbi(itemPointer); }
            finally { Marshal.Release(itemPointer); }
            item.Closed += OnClosed;
            _item = item;

            // A minimised, protected or locked-desktop window reports an empty size. The frame pool would throw
            // a bare ArgumentException ("The parameter is incorrect.") for it; fail with a reason the caller can
            // show, before anything is created at that size.
            _poolSize = _item.Size;
            if (_poolSize.Width <= 0 || _poolSize.Height <= 0)
                throw new InvalidOperationException(
                    "The target window cannot be captured right now (it has no visible capture surface; " +
                    "it may be minimised, protected, or the desktop is locked).");

            pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrtDevice, PixelFormat, PoolBuffers, _poolSize);
            _pool = pool;
            _pool.FrameArrived += OnFrameArrived;

            session = _pool.CreateCaptureSession(_item);
            _session = session;
            _session.IsCursorCaptureEnabled = false;    // the real cursor stays crisp above the click-through overlay
            BorderRemoved = Try(() =>
            {
                // Unpackaged apps are granted this without a prompt; the call just has to have happened.
                GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless).AsTask().Wait(2000);
                _session.IsBorderRequired = false;
            });
            // Since Windows 11 24H2 the default update interval caps capture near 60 fps; 1 ms lifts the cap.
            UpdateIntervalLifted = Try(() => _session.MinUpdateInterval = TimeSpan.FromMilliseconds(1));
            _dirtyRegions = Try(() => _session.DirtyRegionMode = GraphicsCaptureDirtyRegionMode.ReportOnly);
            // IncludeSecondaryWindows stays false: the overlay is an owned popup of the target and would be captured.
            _session.StartCapture();
        }
        catch
        {
            // A half-built capture must not leave the item handler, the frame signal or the WinRT objects behind.
            if (item is not null) item.Closed -= OnClosed;
            if (pool is not null) pool.FrameArrived -= OnFrameArrived;
            // Close the callback gate before the signal goes: a WinRT callback already in flight must finish
            // before we tear down, and any later one sees _closed and never touches the disposed signal.
            lock (_callbackGate) _closed = true;
            try { session?.Dispose(); } catch (COMException) { }
            try { pool?.Dispose(); } catch (COMException) { }
            try { _winrtDevice?.Dispose(); } catch (COMException) { }
            _frameSignal.Dispose();
            throw;
        }
    }

    private static bool Try(Action action)
    {
        try { action(); return true; }
        catch (Exception e) when (e is COMException or InvalidCastException or NotSupportedException
                                      or UnauthorizedAccessException or AggregateException or MissingMethodException
                                      or TypeLoadException or TypeInitializationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Takes the next frame from the pool, or returns false when it is empty. Recreates the pool when the window
    /// has changed size (the frame that reports the new size is still returned; the next one has the new size).
    /// </summary>
    public bool TryAcquire(out CapturedFrame? captured)
    {
        captured = null;
        if (_closed) return false;
        Direct3D11CaptureFrame? frame;
        try { frame = _pool.TryGetNextFrame(); }
        catch (Exception e) when (e is COMException or ObjectDisposedException) { return false; }
        if (frame is null) return false;

        ID3D11Texture2D? texture = null;
        try
        {
            var size = frame.ContentSize;
            if (size.Width > 0 && size.Height > 0 && (size.Width != _poolSize.Width || size.Height != _poolSize.Height))
            {
                _poolSize = size;
                Recreate(size);         // a failed recreate keeps the frames of the old pool; nothing is lost
            }

            int dirtyCount = -1;
            long dirtyArea = 0;
            if (_dirtyRegions)
            {
                try
                {
                    var regions = frame.DirtyRegions;
                    dirtyCount = regions.Count;
                    foreach (var r in regions) dirtyArea += (long)r.Width * r.Height;
                }
                catch (Exception e) when (e is COMException or InvalidCastException or NotSupportedException or MissingMethodException)
                {
                    _dirtyRegions = false;
                }
            }

            var access = frame.Surface.As<IDirect3DDxgiInterfaceAccess>();
            nint texturePointer = access.GetInterface(in IidTexture2D);
            try { texture = new ID3D11Texture2D(texturePointer); }
            catch
            {
                Marshal.Release(texturePointer);     // the interface was ours until the wrapper took it
                throw;
            }

            captured = new CapturedFrame(frame, texture!, dirtyCount, dirtyArea);
            return true;
        }
        catch (Exception e)
        {
            // A frame taken from a two-buffer pool must never be leaked, whatever the system did here.
            try { texture?.Dispose(); } catch (COMException) { }
            try { frame.Dispose(); } catch (COMException) { }
            if (e is COMException or SharpGen.Runtime.SharpGenException or InvalidCastException
                or NotSupportedException or ObjectDisposedException or ArgumentException)
                return false;
            throw;
        }
    }

    /// <summary>
    /// Drains the pool and keeps only the newest frame: for a game, an older frame that is still waiting is
    /// history. Every superseded frame is disposed at once, so the two-buffer pool never stalls.
    /// </summary>
    /// <param name="latest">The newest frame, or null when the pool was empty.</param>
    /// <param name="dropped">Frames that were superseded by a newer one and disposed.</param>
    public bool TryAcquireLatest(out CapturedFrame? latest, out int dropped)
    {
        latest = null;
        dropped = 0;
        try
        {
            while (!_closed && TryAcquire(out CapturedFrame? next) && next is not null)
            {
                if (latest is not null)
                {
                    latest.Dispose();
                    dropped++;
                }
                latest = next;
            }
        }
        catch
        {
            // The caller never sees the frame if we leave by an exception: give it back to the pool here.
            try { latest?.Dispose(); } catch (COMException) { }
            latest = null;
            throw;
        }
        return latest is not null;
    }

    /// <summary>Recreates the pool at <paramref name="size"/>, ignoring a failure (capture keeps running).</summary>
    private void Recreate(SizeInt32 size)
    {
        try { _pool.Recreate(_winrtDevice, PixelFormat, PoolBuffers, size); }
        catch (Exception e) when (e is COMException or ObjectDisposedException) { }
    }

    /// <summary>Switches between 8-bit and 16-bit frames (HDR switched on or off). Frames already in the pool keep
    /// their format: look at each frame's texture.</summary>
    public void SetHighDynamicRange(bool on)
    {
        if (on == HighDynamicRange || _closed) return;
        HighDynamicRange = on;
        Recreate(_poolSize);
    }

    public void Dispose()
    {
        lock (_callbackGate) _closed = true;
        _item.Closed -= OnClosed;
        _pool.FrameArrived -= OnFrameArrived;
        try { _session.Dispose(); } catch (COMException) { }
        try { _pool.Dispose(); } catch (COMException) { }
        _winrtDevice.Dispose();
        _frameSignal.Set();
        _frameSignal.Dispose();
    }

    private void OnClosed(GraphicsCaptureItem sender, object args)
    {
        lock (_callbackGate)
        {
            if (_closed) return;
            _closed = true;
            _frameSignal.Set();
        }
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        lock (_callbackGate)
        {
            if (_closed) return;
            Interlocked.Increment(ref _arrived);
            _frameSignal.Set();
        }
    }
}
