using InterpolatIt.Core.Gpu;
using Vortice.Direct3D11;

namespace InterpolatIt.Core.Inference;

/// <summary>
/// Feeds a TensorRT network from the analyser's plane texture and writes its result into the synthesizer's field
/// texture through CUDA's Direct3D 11 interop: the picture never travels through the host, so a run costs no copy
/// and no wait. Every step is merely enqueued on the session's stream; only the caller decides when to look at the
/// result. When anything about the interop does not work on this driver or format, <see cref="TryCreate"/> returns
/// an inactive bridge and the host-copy path stays in charge.
/// </summary>
public sealed unsafe class D3D11CudaBridge : IDisposable
{
    private readonly GpuDevice? _gpu;
    private readonly Cuda.Context? _context;
    private readonly Cuda.GraphicsResource?[] _planeResources = new Cuda.GraphicsResource?[2];
    private readonly Cuda.GraphicsResource? _fieldResource;
    private readonly Cuda.Event? _inferStart, _inferEnd;
    private bool _hasTiming;
    private bool _disposed;

    /// <summary>True when the textures are registered and the zero-copy path can be used.</summary>
    public bool IsActive { get; }

    /// <summary>Why the bridge is inactive, in the user's terms, or null when it is active.</summary>
    public string? FallbackReason { get; }

    /// <summary>Inference size the registered textures have (0 when inactive).</summary>
    public int Width { get; }

    public int Height { get; }

    private D3D11CudaBridge(bool isActive, string? fallbackReason, int width, int height, GpuDevice? gpu,
        Cuda.Context? context, Cuda.GraphicsResource? plane0, Cuda.GraphicsResource? plane1,
        Cuda.GraphicsResource? field, Cuda.Event? inferStart, Cuda.Event? inferEnd)
    {
        IsActive = isActive;
        FallbackReason = fallbackReason;
        Width = width;
        Height = height;
        _gpu = gpu;
        _context = context;
        _planeResources[0] = plane0;
        _planeResources[1] = plane1;
        _fieldResource = field;
        _inferStart = inferStart;
        _inferEnd = inferEnd;
    }

    private static D3D11CudaBridge Inactive(string reason)
        => new(false, reason, 0, 0, null, null, null, null, null, null, null);

    /// <summary>
    /// Registers the analyser's two plane textures and the synthesizer's field texture with CUDA, or explains why
    /// that is not possible here. Never throws: a missing driver entry point, an unsupported texture or a size
    /// mismatch only means the host copy is used.
    /// </summary>
    public static D3D11CudaBridge TryCreate(TensorRtSession session, GpuDevice gpu, FrameAnalyzer analyzer, Synthesizer synthesizer)
    {
        if (gpu is null || analyzer is null || synthesizer is null)
            return Inactive("the zero-copy pipeline needs a graphics device, an analyser and a synthesizer");

        var plane0 = analyzer.PlaneTexture(0);
        var plane1 = analyzer.PlaneTexture(1);
        var field = synthesizer.FieldTexture;
        if (plane0 is null || plane1 is null || field is null)
            return Inactive("the analyser and synthesizer textures are not allocated yet");
        // The two halves of the pipeline must already agree, even before a network exists.
        if (analyzer.Width != synthesizer.FieldWidth || analyzer.Height != synthesizer.FieldHeight)
            return Inactive($"size mismatch: the analyser is {analyzer.Width}x{analyzer.Height}, the synthesizer "
                            + $"{synthesizer.FieldWidth}x{synthesizer.FieldHeight}");
        if (session is null)
            return Inactive("there is no TensorRT session to run the network");
        if (session.Width != analyzer.Width || session.Height != analyzer.Height)
            return Inactive($"size mismatch: the network is {session.Width}x{session.Height}, the analyser "
                            + $"{analyzer.Width}x{analyzer.Height}");

        Cuda.GraphicsResource? registered0 = null, registered1 = null, registeredField = null;
        Cuda.Event? inferStart = null, inferEnd = null;
        try
        {
            session.Context.MakeCurrent();
            registered0 = new Cuda.GraphicsResource(plane0.NativePointer, session.Context);
            registered1 = new Cuda.GraphicsResource(plane1.NativePointer, session.Context);
            registeredField = new Cuda.GraphicsResource(field.NativePointer, session.Context);
            inferStart = new Cuda.Event();
            inferEnd = new Cuda.Event();
            return new D3D11CudaBridge(true, null, session.Width, session.Height, gpu, session.Context,
                registered0, registered1, registeredField, inferStart, inferEnd);
        }
        catch (Exception e)
        {
            // Whatever went wrong (missing entry point, refused format, no memory) the host copy still works.
            SafeDispose(registeredField);
            SafeDispose(registered1);
            SafeDispose(registered0);
            SafeDispose(inferStart);
            SafeDispose(inferEnd);
            return Inactive(e.Message);
        }
    }

    /// <summary>
    /// Hands the plane texture written by <see cref="FrameAnalyzer.AnalyzeGpuOnly"/> to the network's newest frame
    /// buffer. Enqueues only: the caller may keep running and check the result later. The pair of frames shifts
    /// only after the copy has been enqueued, so a throw from here leaves the session as it was.
    /// </summary>
    public void SubmitFromAnalyzer(TensorRtSession session, int planeIndex)
    {
        if (!IsActive) throw new InvalidOperationException(FallbackReason ?? "The zero-copy bridge is not active.");
        if (planeIndex is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(planeIndex));
        var plane = _planeResources[planeIndex] ?? throw new InvalidOperationException("The plane texture is not registered.");

        session.Context.MakeCurrent();
        FlushDirect3D();        // the compute pass that wrote the plane must reach the GPU before CUDA maps it
        using (plane.Map(session.Stream))
        {
            int widthBytes = Width * sizeof(ushort);
            // The frame goes into the older buffer; the pair is shifted only once the copy is on its way, so a
            // failure here leaves the session exactly as it was (a host-copy retry then swaps once).
            Cuda.CopyArrayToDeviceAsync(plane.GetMappedArray(0, 0), session.OlderDevice, widthBytes, 3 * Height, session.Stream);
        }
        session.SwapAndBindFrames();
    }

    /// <summary>
    /// Runs the network at <paramref name="t"/> and writes the flow and mask it computes into the field texture the
    /// synthesizer samples. Enqueues only: no read-back, no wait, so nothing on the CPU blocks for the GPU.
    /// </summary>
    public void RunToSynthesizer(TensorRtSession session, float t)
    {
        if (!IsActive) throw new InvalidOperationException(FallbackReason ?? "The zero-copy bridge is not active.");
        var field = _fieldResource ?? throw new InvalidOperationException("The field texture is not registered.");
        if (_inferStart is null || _inferEnd is null) throw new InvalidOperationException("The timing events are not created.");

        session.Context.MakeCurrent();
        _inferStart.Record(session.Stream);
        session.EnqueueRun(t);
        _inferEnd.Record(session.Stream);

        FlushDirect3D();        // the synthesizer's reads of the field must be done before CUDA overwrites it
        using (field.Map(session.Stream))
        {
            int widthBytes = Width * sizeof(ushort);
            ulong sliceBytes = (ulong)widthBytes * (ulong)Height;
            for (uint slice = 0; slice < 4; slice++)
                Cuda.CopyDeviceToArrayAsync(session.FlowDevice + slice * sliceBytes, field.GetMappedArray(slice, 0),
                    widthBytes, Height, session.Stream);
            Cuda.CopyDeviceToArrayAsync(session.MaskDevice, field.GetMappedArray(4, 0), widthBytes, Height, session.Stream);
        }
        _hasTiming = true;
    }

    /// <summary>
    /// How long the last <see cref="RunToSynthesizer"/> took on the GPU, from the events recorded around it, or
    /// false while it is still running. Never blocks.
    /// </summary>
    public bool TryGetLastInferenceMs(out double ms)
    {
        ms = 0;
        if (!IsActive || !_hasTiming || _inferStart is null || _inferEnd is null) return false;
        try
        {
            _context?.MakeCurrent();
            if (!_inferEnd.IsComplete()) return false;
            ms = Cuda.Event.ElapsedMs(_inferStart, _inferEnd);
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException
                                      or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private void FlushDirect3D()
    {
        if (_gpu is null) return;
        using (_gpu.UseContext()) _gpu.Context.Flush();
    }

    private static void SafeDispose(IDisposable? item)
    {
        try { item?.Dispose(); }
        catch (Exception e) when (e is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException) { }
    }

    /// <summary>Unregisters everything. Safe to call twice, and on an inactive bridge.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _context?.MakeCurrent(); }
        catch (Exception e) when (e is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException) { }
        SafeDispose(_fieldResource);
        SafeDispose(_planeResources[0]);
        SafeDispose(_planeResources[1]);
        SafeDispose(_inferStart);
        SafeDispose(_inferEnd);
        _hasTiming = false;
    }
}
