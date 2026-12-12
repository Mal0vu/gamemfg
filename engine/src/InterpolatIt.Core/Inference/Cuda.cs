using System.Runtime.InteropServices;

namespace InterpolatIt.Core.Inference;

/// <summary>The few CUDA driver calls TensorRT needs around it. nvcuda.dll is part of the NVIDIA display driver.</summary>
internal static unsafe partial class Cuda
{
    private const string Library = "nvcuda.dll";

    [LibraryImport(Library)] private static partial int cuInit(uint flags);
    [LibraryImport(Library)] private static partial int cuDeviceGetCount(out int count);
    [LibraryImport(Library)] private static partial int cuDeviceGet(out int device, int ordinal);
    [LibraryImport(Library)] private static partial int cuDeviceGetLuid(byte* luid, out uint nodeMask, int device);
    [LibraryImport(Library)] private static partial int cuDeviceGetAttribute(out int value, int attribute, int device);
    [LibraryImport(Library)] private static partial int cuDevicePrimaryCtxSetFlags_v2(int device, uint flags);
    [LibraryImport(Library)] private static partial int cuDevicePrimaryCtxRetain(out nint context, int device);
    [LibraryImport(Library)] private static partial int cuDevicePrimaryCtxRelease_v2(int device);
    [LibraryImport(Library)] private static partial int cuCtxSetCurrent(nint context);
    [LibraryImport(Library)] private static partial int cuStreamCreate(out nint stream, uint flags);
    [LibraryImport(Library)] private static partial int cuStreamDestroy_v2(nint stream);
    [LibraryImport(Library)] private static partial int cuStreamSynchronize(nint stream);
    [LibraryImport(Library)] private static partial int cuMemAlloc_v2(out ulong memory, nuint bytes);
    [LibraryImport(Library)] private static partial int cuMemFree_v2(ulong memory);
    [LibraryImport(Library)] private static partial int cuMemHostAlloc(out nint memory, nuint bytes, uint flags);
    [LibraryImport(Library)] private static partial int cuMemFreeHost(nint memory);
    [LibraryImport(Library)] private static partial int cuMemcpyHtoDAsync_v2(ulong to, nint from, nuint bytes, nint stream);
    [LibraryImport(Library)] private static partial int cuMemcpyDtoHAsync_v2(nint to, ulong from, nuint bytes, nint stream);

    // Direct3D 11 interop: a texture the two APIs share, so the frame never leaves the graphics card.
    [LibraryImport(Library)] private static partial int cuGraphicsD3D11RegisterResource(out nint resource, nint d3dResource, uint flags);
    [LibraryImport(Library)] private static partial int cuGraphicsUnregisterResource(nint resource);
    [LibraryImport(Library)] private static partial int cuGraphicsMapResources(uint count, nint* resources, nint stream);
    [LibraryImport(Library)] private static partial int cuGraphicsUnmapResources(uint count, nint* resources, nint stream);
    [LibraryImport(Library)] private static partial int cuGraphicsSubResourceGetMappedArray(out nint array, nint resource, uint arrayIndex, uint mipLevel);
    [LibraryImport(Library)] private static partial int cuMemcpy2DAsync_v2(in Memcpy2D copy, nint stream);

    // Timing events: the inference takes CUDA milliseconds that no managed stopwatch can see, because nothing
    // blocks on it.
    [LibraryImport(Library)] private static partial int cuEventCreate(out nint evt, uint flags);
    [LibraryImport(Library)] private static partial int cuEventDestroy_v2(nint evt);
    [LibraryImport(Library)] private static partial int cuEventRecord(nint evt, nint stream);
    [LibraryImport(Library)] private static partial int cuEventElapsedTime(out float ms, nint start, nint end);
    [LibraryImport(Library)] private static partial int cuEventQuery(nint evt);

    internal const uint MemoryTypeHost = 1u;
    internal const uint MemoryTypeDevice = 2u;
    internal const uint MemoryTypeArray = 3u;
    internal const uint GraphicsRegisterFlagsNone = 0u;
    internal const uint EventDefault = 0u;

    private const int CudaSuccess = 0;
    private const int CudaErrorNotReady = 600;

    /// <summary>
    /// CUDA_MEMCPY2D_v2 exactly: one pitched 2D copy between host, device and array memory. The x64 offsets are
    /// fixed by the driver ABI (two size_t, a 4-byte type and four bytes of padding, then pointers and sizes).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Memcpy2D
    {
        public nuint SrcXInBytes, SrcY;
        public uint SrcMemoryType;
        public nint SrcHost;
        public ulong SrcDevice;
        public nint SrcArray;
        public nuint SrcPitch;
        public nuint DstXInBytes, DstY;
        public uint DstMemoryType;
        public nint DstHost;
        public ulong DstDevice;
        public nint DstArray;
        public nuint DstPitch;
        public nuint WidthInBytes, Height;
    }

    internal static void Check(int result, string operation)
    {
        if (result != 0) throw new InvalidOperationException($"CUDA {operation} failed with error {result}.");
    }

    /// <summary>
    /// Copies a mapped Direct3D array (a plane texture, tightly packed rows) into a CUDA device buffer, on a
    /// stream: the caller only has to wait when it reads the result back.
    /// </summary>
    internal static void CopyArrayToDeviceAsync(nint srcArray, ulong dstDevice, int widthBytes, int height, Stream stream)
    {
        var copy = new Memcpy2D
        {
            SrcMemoryType = MemoryTypeArray,
            SrcArray = srcArray,
            DstMemoryType = MemoryTypeDevice,
            DstDevice = dstDevice,
            DstPitch = (nuint)widthBytes,
            WidthInBytes = (nuint)widthBytes,
            Height = (nuint)height,
        };
        Check(cuMemcpy2DAsync_v2(in copy, stream.Handle), "array copy to the device");
    }

    /// <summary>The same copy the other way: device buffer into a mapped Direct3D array, on a stream.</summary>
    internal static void CopyDeviceToArrayAsync(ulong srcDevice, nint dstArray, int widthBytes, int height, Stream stream)
    {
        var copy = new Memcpy2D
        {
            SrcMemoryType = MemoryTypeDevice,
            SrcDevice = srcDevice,
            SrcPitch = (nuint)widthBytes,
            DstMemoryType = MemoryTypeArray,
            DstArray = dstArray,
            WidthInBytes = (nuint)widthBytes,
            Height = (nuint)height,
        };
        Check(cuMemcpy2DAsync_v2(in copy, stream.Handle), "array copy from the device");
    }

    /// <summary>The CUDA device behind a Direct3D adapter and its compute capability, such as 75 for Turing.</summary>
    internal static (int Device, int Capability)? FindDevice(long adapterLuid)
    {
        try
        {
            if (cuInit(0) != 0 || cuDeviceGetCount(out int count) != 0) return null;
            for (int i = 0; i < count; i++)
            {
                long luid = 0;
                if (cuDeviceGet(out int device, i) != 0 || cuDeviceGetLuid((byte*)&luid, out _, device) != 0 || luid != adapterLuid) continue;
                Check(cuDeviceGetAttribute(out int major, 75, device), "capability query");
                Check(cuDeviceGetAttribute(out int minor, 76, device), "capability query");
                return (device, 10 * major + minor);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return null;
    }

    /// <summary>The device's primary context, retained until disposed. Make it current on each thread that uses it.</summary>
    internal sealed class Context : IDisposable
    {
        private readonly int _device;
        private nint _context;

        public Context(int device)
        {
            _device = device;
            cuDevicePrimaryCtxSetFlags_v2(device, 4);       // sleep instead of spinning while the GPU works
            Check(cuDevicePrimaryCtxRetain(out _context, device), "context creation");
        }

        public void MakeCurrent() => Check(cuCtxSetCurrent(_context), "context switch");

        public void Dispose()
        {
            if (_context == 0) return;
            _context = 0;
            cuCtxSetCurrent(0);
            cuDevicePrimaryCtxRelease_v2(_device);
        }
    }

    internal sealed class Stream : IDisposable
    {
        public nint Handle { get; private set; }

        public Stream() { Check(cuStreamCreate(out nint handle, 0), "stream creation"); Handle = handle; }
        public void Synchronize() => Check(cuStreamSynchronize(Handle), "execution");

        public void Dispose()
        {
            if (Handle != 0) cuStreamDestroy_v2(Handle);
            Handle = 0;
        }
    }

    /// <summary>Device memory with a page-locked host copy for fast transfers.</summary>
    internal sealed class Tensor : IDisposable
    {
        public ulong Device { get; private set; }
        public nint Host { get; private set; }
        public nuint Bytes { get; }

        public Tensor(long bytes)
        {
            Bytes = (nuint)bytes;
            Check(cuMemAlloc_v2(out ulong device, Bytes), "memory allocation");
            Device = device;
            int result = cuMemHostAlloc(out nint host, Bytes, 0);
            if (result != 0) { Dispose(); Check(result, "host allocation"); }
            Host = host;
            NativeMemory.Clear((void*)Host, Bytes);
        }

        public void Upload(Stream stream) => Check(cuMemcpyHtoDAsync_v2(Device, Host, Bytes, stream.Handle), "upload");
        public void Download(Stream stream) => Check(cuMemcpyDtoHAsync_v2(Host, Device, Bytes, stream.Handle), "download");

        public void Dispose()
        {
            if (Device != 0) cuMemFree_v2(Device);
            if (Host != 0) cuMemFreeHost(Host);
            Device = 0;
            Host = 0;
        }
    }

    /// <summary>
    /// A Direct3D resource registered for CUDA, so that both APIs use the same memory. Mapping it lets a stream
    /// read or write the sub-resources; unmapping hands the memory back to Direct3D.
    /// </summary>
    internal sealed class GraphicsResource : IDisposable
    {
        private readonly Context? _context;
        private nint _resource;

        /// <param name="d3dResource">The <c>ID3D11Resource</c> pointer (<c>.NativePointer</c> of a texture).</param>
        /// <param name="context">Made current before mapping, unmapping and unregistering when given.</param>
        public GraphicsResource(nint d3dResource, Context? context = null, uint flags = GraphicsRegisterFlagsNone)
        {
            if (d3dResource == 0)
                throw new ArgumentOutOfRangeException(nameof(d3dResource), "A null Direct3D resource cannot be registered with CUDA.");
            _context = context;
            context?.MakeCurrent();
            Check(cuGraphicsD3D11RegisterResource(out nint resource, d3dResource, flags), "graphics resource registration");
            _resource = resource;
        }

        public nint Handle => _resource;

        /// <summary>Maps the resource for <paramref name="stream"/>; dispose the result to unmap it.</summary>
        public MapScope Map(Stream stream)
        {
            if (_resource == 0) throw new ObjectDisposedException(nameof(GraphicsResource));
            nint handle = _resource;
            Check(cuGraphicsMapResources(1, &handle, stream.Handle), "resource mapping");
            return new MapScope(this, stream);
        }

        /// <summary>The mip 0 array of a mapped resource, to pass to the 2D copies. Only valid while mapped.</summary>
        public nint GetMappedArray(uint arrayIndex = 0, uint mipLevel = 0)
        {
            if (_resource == 0) throw new ObjectDisposedException(nameof(GraphicsResource));
            Check(cuGraphicsSubResourceGetMappedArray(out nint array, _resource, arrayIndex, mipLevel), "array mapping");
            return array;
        }

        /// <summary>Unmaps, then unregisters. Safe to call twice, and after a failed registration.</summary>
        public void Dispose()
        {
            if (_resource == 0) return;
            nint handle = _resource;
            _resource = 0;
            try { _context?.MakeCurrent(); }
            catch (InvalidOperationException) { }       // the driver is gone: unregistering cannot work either
            cuGraphicsUnregisterResource(handle);
        }

        /// <summary>Unmaps on dispose; a failed unmap has no useful recovery and must not mask the caller's own error.</summary>
        public readonly struct MapScope : IDisposable
        {
            private readonly GraphicsResource _owner;
            private readonly Stream _stream;

            internal MapScope(GraphicsResource owner, Stream stream)
            {
                _owner = owner;
                _stream = stream;
            }

            public void Dispose()
            {
                nint handle = _owner._resource;
                if (handle != 0) cuGraphicsUnmapResources(1, &handle, _stream.Handle);
            }
        }
    }

    /// <summary>A CUDA event on a stream: records when the stream reaches it, so GPU time can be measured and
    /// completion can be checked without blocking the calling thread.</summary>
    internal sealed class Event : IDisposable
    {
        private nint _event;

        public Event(uint flags = EventDefault)
        {
            Check(cuEventCreate(out nint evt, flags), "event creation");
            _event = evt;
        }

        public nint Handle => _event;

        public void Record(Stream stream)
        {
            if (_event == 0) throw new ObjectDisposedException(nameof(Event));
            Check(cuEventRecord(_event, stream.Handle), "event record");
        }

        /// <summary>Milliseconds between two events of the same context; both must have completed.</summary>
        public static double ElapsedMs(Event start, Event end)
        {
            if (start._event == 0 || end._event == 0) throw new ObjectDisposedException(nameof(Event));
            Check(cuEventElapsedTime(out float ms, start._event, end._event), "event timing");
            return ms;
        }

        /// <summary>True once everything the event was recorded after has executed. Never blocks.</summary>
        public bool IsComplete()
        {
            if (_event == 0) return false;
            int result = cuEventQuery(_event);
            if (result == CudaSuccess) return true;
            if (result == CudaErrorNotReady) return false;
            Check(result, "event query");
            return false;
        }

        public void Dispose()
        {
            if (_event == 0) return;
            nint evt = _event;
            _event = 0;
            cuEventDestroy_v2(evt);
        }
    }
}
