using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace InterpolatIt.Core.Inference;

/// <summary>
/// Calls the C++ interfaces of TensorRT 10.14.1 without a native wrapper. The public classes hold a pointer to an
/// implementation object (after their own vtable pointer) whose virtual functions do the work. The slot numbers
/// come from NVIDIA's Apache-2.0 headers at tag v10.14, laid out as MSVC does (overloads are grouped at the first
/// declaration, last one first). They are valid for this version only, so the libraries are checked by hash when
/// installed and by version when loaded.
/// </summary>
internal static unsafe class TensorRtApi
{
    private const int InferVersion = 101401, ParserVersion = 100;
    private static readonly Lock Gate = new();
    private static nint _infer, _parser;
    private static string? _builderLibrary;
    private static nint* _logger;

    [ThreadStatic] private static string? _lastError;
    private static volatile string? _anyError;

    internal static string LastError => _lastError ?? _anyError ?? "no details were reported";

    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct Dims
    {
        [FieldOffset(0)] public int Count;
        [FieldOffset(8)] public fixed long Size[8];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceInfo { public byte* Kind; public int Major, Minor; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Monitor { public nint* Table; public int Cancelled; }

    private static nint* Virtual(nint instance) => *(nint**)instance;
    private static nint Implementation(nint wrapper) => *(nint*)(wrapper + sizeof(nint));

    internal static void Delete(nint wrapper)
    {
        if (wrapper != 0) ((delegate* unmanaged<nint, uint, nint>)Virtual(wrapper)[0])(wrapper, 1);
    }

    /// <summary>Loads the runtime once per process from a folder checked by <see cref="TensorRtInstallation"/>.</summary>
    internal static void Load(string directory)
    {
        lock (Gate)
        {
            if (_infer != 0) return;
            nint infer = NativeLibrary.Load(Path.Combine(directory, "nvinfer_10.dll"));
            int Version(string part) => ((delegate* unmanaged<int>)NativeLibrary.GetExport(infer, $"getInferLib{part}Version"))();
            if (Version("Major") * 10000 + Version("Minor") * 100 + Version("Patch") != InferVersion)
                throw new InvalidOperationException("The TensorRT library has an unexpected version.");

            var table = (nint*)NativeMemory.Alloc(2, (nuint)sizeof(nint));
            table[0] = (nint)(delegate* unmanaged<nint, int, byte*, void>)&Log;
            table[1] = (nint)(delegate* unmanaged<nint, uint, nint>)&KeepAlive;
            _logger = (nint*)NativeMemory.Alloc((nuint)sizeof(nint));
            *_logger = (nint)table;
            _infer = infer;
        }
    }

    private static void LoadBuilder(string directory, string builderLibrary)
    {
        lock (Gate)
        {
            // TensorRT looks its kernels up by file name, which finds a library that is already loaded.
            if (_builderLibrary != builderLibrary) NativeLibrary.Load(Path.Combine(directory, builderLibrary));
            _builderLibrary = builderLibrary;
            if (_parser == 0) _parser = NativeLibrary.Load(Path.Combine(directory, "nvonnxparser_10.dll"));
        }
    }

    [UnmanagedCallersOnly]
    private static void Log(nint self, int severity, byte* message)
    {
        if (severity > 1) return;
        _anyError = _lastError = Marshal.PtrToStringUTF8((nint)message)?.Trim();
    }

    [UnmanagedCallersOnly] private static nint KeepAlive(nint self, uint flags) => self;
    [UnmanagedCallersOnly] private static int Language(nint self) => 0;
    [UnmanagedCallersOnly] private static void PhaseStart(nint self, byte* phase, byte* parent, int steps) { }
    [UnmanagedCallersOnly] private static void PhaseFinish(nint self, byte* phase) { }
    [UnmanagedCallersOnly] private static byte StepComplete(nint self, byte* phase, int step)
        => (byte)(Volatile.Read(ref ((Monitor*)self)->Cancelled) == 0 ? 1 : 0);

    [UnmanagedCallersOnly]
    private static InterfaceInfo* Describe(nint self, InterfaceInfo* result)
    {
        fixed (byte* kind = "IProgressMonitor"u8) *result = new InterfaceInfo { Kind = kind, Major = 1, Minor = 0 };
        return result;      // a UTF-8 literal lives in the module's data and never moves
    }

    /// <summary>Compiles an ONNX network for the current CUDA device with fixed picture size.</summary>
    internal static byte[] Build(string directory, string builderLibrary, byte[] model, int width, int height,
        int optimization, CancellationToken cancel)
    {
        LoadBuilder(directory, builderLibrary);
        _lastError = _anyError = null;
        nint builder = 0, network = 0, config = 0, parser = 0, plan = 0;
        nint* table = stackalloc nint[6];
        table[0] = (nint)(delegate* unmanaged<nint, int>)&Language;
        table[1] = (nint)(delegate* unmanaged<nint, InterfaceInfo*, InterfaceInfo*>)&Describe;
        table[2] = (nint)(delegate* unmanaged<nint, uint, nint>)&KeepAlive;
        table[3] = (nint)(delegate* unmanaged<nint, byte*, byte*, int, void>)&PhaseStart;
        table[4] = (nint)(delegate* unmanaged<nint, byte*, int, byte>)&StepComplete;
        table[5] = (nint)(delegate* unmanaged<nint, byte*, void>)&PhaseFinish;
        var monitor = (Monitor*)NativeMemory.AllocZeroed((nuint)sizeof(Monitor));
        monitor->Table = table;
        var registration = cancel.Register(() => Volatile.Write(ref monitor->Cancelled, 1));
        try
        {
            builder = ((delegate* unmanaged<nint*, int, nint>)NativeLibrary.GetExport(_infer, "createInferBuilder_INTERNAL"))(_logger, InferVersion);
            Require(builder, "create a builder");
            nint b = Implementation(builder);
            config = ((delegate* unmanaged<nint, nint>)Virtual(b)[6])(b);
            Require(config, "create a configuration");
            // Strongly typed: every layer keeps the precision the ONNX file gives it. The warp is fp32 on purpose, and with
            // the old FP16 flag TensorRT was free to lower it, which some GPU generations did (garbage on an RTX 5070 Ti).
            network = ((delegate* unmanaged<nint, uint, nint>)Virtual(b)[7])(b, 1u << 1);
            Require(network, "create a network");
            parser = ((delegate* unmanaged<nint, nint*, int, nint>)NativeLibrary.GetExport(_parser, "createNvOnnxParser_INTERNAL"))(network, _logger, ParserVersion);
            Require(parser, "create the ONNX parser");
            fixed (byte* bytes = model)
                if (((delegate* unmanaged<nint, byte*, nuint, byte*, byte>)Virtual(parser)[0])(parser, bytes, (nuint)model.Length, null) == 0)
                    throw new InvalidOperationException($"TensorRT could not read the network: {LastError}");

            nint n = Implementation(network);
            int inputs = ((delegate* unmanaged<nint, int>)Virtual(n)[13])(n);
            for (int i = 0; i < inputs; i++)
            {
                nint t = Implementation(((delegate* unmanaged<nint, int, nint>)Virtual(n)[14])(n, i));
                string? name = Marshal.PtrToStringUTF8(((delegate* unmanaged<nint, nint>)Virtual(t)[2])(t));
                if (name is not ("img0" or "img1")) continue;
                var dims = new Dims { Count = 4 };
                dims.Size[0] = 1; dims.Size[1] = 3; dims.Size[2] = height; dims.Size[3] = width;
                ((delegate* unmanaged<nint, Dims*, void>)Virtual(t)[3])(t, &dims);
            }

            nint c = Implementation(config);
            ((delegate* unmanaged<nint, int, nuint, void>)Virtual(c)[42])(c, 0, (nuint)1 << 30);       // workspace limit
            ((delegate* unmanaged<nint, int, void>)Virtual(c)[46])(c, optimization);
            ((delegate* unmanaged<nint, int, void>)Virtual(c)[53])(c, 0);                              // one stream
            ((delegate* unmanaged<nint, Monitor*, void>)Virtual(c)[55])(c, monitor);

            plan = ((delegate* unmanaged<nint, nint, nint, nint>)Virtual(b)[13])(b, network, config);
            cancel.ThrowIfCancellationRequested();
            Require(plan, "compile the network");
            nint p = Implementation(plan);
            void* data = ((delegate* unmanaged<nint, void*>)Virtual(p)[1])(p);
            nuint size = ((delegate* unmanaged<nint, nuint>)Virtual(p)[2])(p);
            return new ReadOnlySpan<byte>(data, checked((int)size)).ToArray();
        }
        finally
        {
            registration.Dispose();
            Delete(plan);
            if (parser != 0) ((delegate* unmanaged<nint, uint, nint>)Virtual(parser)[8])(parser, 1);
            Delete(config);
            Delete(network);
            Delete(builder);
            NativeMemory.Free(monitor);
        }
    }

    internal static nint CreateRuntime()
    {
        nint runtime = ((delegate* unmanaged<nint*, int, nint>)NativeLibrary.GetExport(_infer, "createInferRuntime_INTERNAL"))(_logger, InferVersion);
        Require(runtime, "create a runtime");
        return runtime;
    }

    internal static nint CreateEngine(nint runtime, byte[] plan)
    {
        nint r = Implementation(runtime), engine;
        fixed (byte* bytes = plan)
            engine = ((delegate* unmanaged<nint, byte*, nuint, nint>)Virtual(r)[3])(r, bytes, (nuint)plan.Length);
        Require(engine, "load the compiled network");
        return engine;
    }

    internal static nint CreateContext(nint engine)
    {
        nint e = Implementation(engine);
        nint context = ((delegate* unmanaged<nint, int, nint>)Virtual(e)[4])(e, 0);
        Require(context, "create an execution context");
        return context;
    }

    internal static void Bind(nint context, ReadOnlySpan<byte> name, ulong memory)
    {
        nint x = Implementation(context);
        fixed (byte* text = name)
            if (((delegate* unmanaged<nint, byte*, ulong, byte>)Virtual(x)[23])(x, text, memory) == 0)
                throw new InvalidOperationException($"TensorRT could not bind a tensor: {LastError}");
    }

    internal static void Enqueue(nint context, nint stream)
    {
        nint x = Implementation(context);
        if (((delegate* unmanaged<nint, nint, byte>)Virtual(x)[36])(x, stream) == 0)
            throw new InvalidOperationException($"TensorRT could not start the network: {LastError}");
    }

    private static void Require(nint value, string action)
    {
        if (value == 0) throw new InvalidOperationException($"TensorRT could not {action}: {LastError}");
    }
}
