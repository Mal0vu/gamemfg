using System.Security.Cryptography;

namespace InterpolatIt.Core.Inference;

/// <summary>
/// TensorRT on one NVIDIA adapter. A network is compiled once per picture size and GPU, which takes a while, and
/// is loaded from the cache folder afterwards.
/// </summary>
public sealed class TensorRtBackend : IDisposable
{
    /// <summary>Compile effort (0 to 5).</summary>
    public int Optimization { get; init; } = 3;

    private readonly string _directory, _builderLibrary, _cache, _gpuKey;
    private readonly Dictionary<string, string> _modelHashes = [];

    internal Cuda.Context Context { get; }
    public string DisplayName { get; }

    private TensorRtBackend(string directory, string cache, string gpuName, int device, int capability)
    {
        _directory = directory;
        _cache = Path.Combine(cache, "tensorrt");
        _builderLibrary = TensorRtInstallation.BuilderLibrary(capability)!;
        _gpuKey = new string([.. gpuName.Where(char.IsAsciiLetterOrDigit)]) + "-sm" + capability;
        DisplayName = $"TensorRT on {gpuName}";
        TensorRtApi.Load(directory);
        Context = new Cuda.Context(device);
    }

    /// <summary>Returns null with a reason when this adapter or installation cannot run TensorRT.</summary>
    public static TensorRtBackend? TryCreate(string directory, string cache, long adapterLuid, string gpuName, out string? reason,
        int optimization = 3)
    {
        reason = null;
        if (Cuda.FindDevice(adapterLuid) is not (int device, int capability)) reason = "the selected GPU has no CUDA driver";
        else if (TensorRtInstallation.BuilderLibrary(capability) is null) reason = "TensorRT 10.14 does not support this GPU generation";
        else if (!TensorRtInstallation.IsInstalled(directory, capability)) reason = "TensorRT is not installed";
        else
        {
            try { return new TensorRtBackend(directory, cache, gpuName, device, capability) { Optimization = optimization }; }
            catch (Exception e) when (e is InvalidOperationException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                reason = e.Message;
            }
        }
        return null;
    }

    private string PlanPath(ModelInfo model, int width, int height)
    {
        string hash;
        lock (_modelHashes)
        {
            if (!_modelHashes.TryGetValue(model.Path, out hash!))
                _modelHashes[model.Path] = hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(model.Path)))[..12];
        }
        return Path.Combine(_cache, $"{model.Id}-{hash}-{width}x{height}-{_gpuKey}-{TensorRtInstallation.Version}-o{Optimization}-typed.plan");
    }

    public bool IsCompiled(ModelInfo model, int width, int height) => File.Exists(PlanPath(model, width, height));

    /// <summary>Loads the network, compiling it first when needed. Can run on any thread.</summary>
    public TensorRtSession CreateSession(ModelInfo model, int width, int height, CancellationToken cancel = default)
    {
        string path = PlanPath(model, width, height);
        Context.MakeCurrent();
        if (File.Exists(path))
        {
            try { return Checked(new TensorRtSession(this, File.ReadAllBytes(path), width, height), path); }
            catch (InvalidOperationException) { File.Delete(path); throw; }     // damaged, or a driver that refuses it: compiled afresh next time
        }
        byte[] plan = TensorRtApi.Build(_directory, _builderLibrary, File.ReadAllBytes(model.Path), width, height, Optimization, cancel);
        var session = Checked(new TensorRtSession(this, plan, width, height), null);
        Directory.CreateDirectory(_cache);
        string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(staged, plan);
        File.Move(staged, path, overwrite: true);
        return session;
    }

    /// <summary>A network that runs but computes wrong motion must never reach the screen.</summary>
    private static TensorRtSession Checked(TensorRtSession session, string? plan)
    {
        if (FlowSelfTest.Run(session) is not string problem) return session;
        session.Dispose();
        if (plan is not null) File.Delete(plan);
        throw new InvalidOperationException($"TensorRT computed wrong results on this graphics card ({problem}). DirectML is used instead.");
    }

    public void Dispose() => Context.Dispose();
}

/// <summary>One compiled flow network with its tensors. The backend must outlive it.</summary>
public sealed unsafe class TensorRtSession : IFlowEstimator
{
    private readonly TensorRtBackend _backend;
    private readonly List<IDisposable> _owned = [];
    private readonly Cuda.Stream _stream;
    private readonly Cuda.Tensor _timestep, _flow, _mask;
    private Cuda.Tensor _older, _newer;
    private nint _runtime, _engine, _context;

    public string BackendName => _backend.DisplayName;
    public int Width { get; }
    public int Height { get; }
    public nint LatestFrame => _newer.Host;
    public nint Flow => _flow.Host;
    public nint MaskLogit => _mask.Host;

    internal TensorRtSession(TensorRtBackend backend, byte[] plan, int width, int height)
    {
        _backend = backend;
        Width = width;
        Height = height;
        long pixels = (long)width * height;
        try
        {
            _owned.Add(_stream = new Cuda.Stream());
            _owned.Add(_older = new Cuda.Tensor(3 * pixels * sizeof(ushort)));
            _owned.Add(_newer = new Cuda.Tensor(3 * pixels * sizeof(ushort)));
            _owned.Add(_timestep = new Cuda.Tensor(sizeof(ushort)));
            _owned.Add(_flow = new Cuda.Tensor(4 * pixels * sizeof(ushort)));
            _owned.Add(_mask = new Cuda.Tensor(pixels * sizeof(ushort)));
            _runtime = TensorRtApi.CreateRuntime();
            _engine = TensorRtApi.CreateEngine(_runtime, plan);
            _context = TensorRtApi.CreateContext(_engine);
            TensorRtApi.Bind(_context, "timestep\0"u8, _timestep.Device);
            TensorRtApi.Bind(_context, "flow\0"u8, _flow.Device);
            TensorRtApi.Bind(_context, "mask_logit\0"u8, _mask.Device);
            _older.Upload(_stream);
            _newer.Upload(_stream);
            BindFrames();
            Run(0.5f);          // warm up before the first real frame
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void BindFrames()
    {
        TensorRtApi.Bind(_context, "img0\0"u8, _older.Device);
        TensorRtApi.Bind(_context, "img1\0"u8, _newer.Device);
    }

    public void SubmitFrame(nint tensor)
    {
        _backend.Context.MakeCurrent();
        (_older, _newer) = (_newer, _older);
        Buffer.MemoryCopy((void*)tensor, (void*)_newer.Host, (long)_newer.Bytes, (long)_newer.Bytes);
        _newer.Upload(_stream);
        _stream.Synchronize();      // the host copy is free again, also when no run follows
        BindFrames();
    }

    public void Run(float t)
    {
        _backend.Context.MakeCurrent();
        *(ushort*)_timestep.Host = BitConverter.HalfToUInt16Bits((Half)t);
        _timestep.Upload(_stream);
        TensorRtApi.Enqueue(_context, _stream.Handle);
        _flow.Download(_stream);
        _mask.Download(_stream);
        _stream.Synchronize();
    }

    // The zero-copy path (see D3D11CudaBridge): the frames and the results stay on the graphics card, so nothing
    // is copied to the host and nothing blocks. Everything below runs on the caller's thread with the context
    // current and the work merely enqueued.

    /// <summary>The CUDA context the tensors live in.</summary>
    internal Cuda.Context Context => _backend.Context;

    /// <summary>The stream the network runs on.</summary>
    internal Cuda.Stream Stream => _stream;

    /// <summary>Device memory of the newest frame (3 x H x W fp16 planar RGB), the network's second input.</summary>
    internal ulong NewerDevice => _newer.Device;

    /// <summary>Device memory of the older frame: where an incoming frame goes before the pair is shifted.</summary>
    internal ulong OlderDevice => _older.Device;

    /// <summary>Device memory of the flow output: 4 x H x W fp16.</summary>
    internal ulong FlowDevice => _flow.Device;

    /// <summary>Device memory of the mask-logit output: H x W fp16.</summary>
    internal ulong MaskDevice => _mask.Device;

    /// <summary>Makes room for a new newest frame by reusing the older buffer, and rebinds the inputs.</summary>
    internal void SwapAndBindFrames()
    {
        (_older, _newer) = (_newer, _older);
        BindFrames();
    }

    /// <summary>Runs the network at <paramref name="t"/> without downloading the outputs: they stay in device memory.</summary>
    internal void EnqueueRun(float t)
    {
        _backend.Context.MakeCurrent();
        *(ushort*)_timestep.Host = BitConverter.HalfToUInt16Bits((Half)t);
        _timestep.Upload(_stream);
        TensorRtApi.Enqueue(_context, _stream.Handle);
    }

    /// <summary>Brings the flow and mask outputs back to the host (the copy path) and waits for them.</summary>
    public void DownloadFlowToHost()
    {
        _backend.Context.MakeCurrent();
        _flow.Download(_stream);
        _mask.Download(_stream);
        _stream.Synchronize();
    }

    public void Dispose()
    {
        _backend.Context.MakeCurrent();
        TensorRtApi.Delete(_context);
        TensorRtApi.Delete(_engine);
        TensorRtApi.Delete(_runtime);
        _context = _engine = _runtime = 0;
        foreach (var item in _owned) item.Dispose();
        _owned.Clear();
    }
}
