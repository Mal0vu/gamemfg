using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace InterpolatIt.Core.Gpu;

/// <summary>Change statistics of a captured frame against the previous one, at inference resolution.</summary>
public readonly record struct FrameStats(
    bool HasPrevious,
    float MaxTileDiff,          // largest per-tile max |difference| (0..1); 0 means an exact duplicate
    int ChangedTiles,           // tiles whose max difference exceeds the duplicate threshold
    int StrongTiles,            // tiles whose max difference is clearly more than re-compression noise
    int TileCount,
    float Ssim)                 // global structural similarity of the tile-luma images (1 = identical structure)
{
    public float ChangedFraction => TileCount == 0 ? 0f : (float)ChangedTiles / TileCount;

    /// <summary>Share of the picture in which something really moved or changed (see
    /// <see cref="FrameAnalyzer.StrongThreshold"/>).</summary>
    public float StrongFraction => TileCount == 0 ? 0f : (float)StrongTiles / TileCount;
}

/// <summary>
/// Downscales a captured frame to the inference resolution as a planar fp16 RGB tensor and measures how much it
/// changed, in one compute pass and one read-back (see Shaders/DownscaleAnalyze.hlsl for the texture layout).
/// </summary>
public sealed unsafe class FrameAnalyzer : IDisposable
{
    /// <summary>A tile counts as changed above this difference: one 8-bit level after averaging is ~0.004.</summary>
    public const float DuplicateThreshold = 1.5f / 255f;

    /// <summary>A tile changed "strongly" above this difference. A video stream that sends the same picture twice
    /// does not decode to identical pixels (the second copy refines the first by a few levels); real motion
    /// moves edges and changes pixels by far more.</summary>
    public const float StrongThreshold = 12f / 255f;

    private const int Tile = 16;

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public Vector2 SrcTexSize;
        public Vector2 SrcContentSize;
        public uint DstW, DstH;
        public uint TapsX, TapsY;
        public uint HasPrev, Pad0, Pad1, Pad2;
    }

    private readonly GpuDevice _gpu;
    private readonly ID3D11ComputeShader _shader;
    private readonly ID3D11SamplerState _linearClamp;
    private readonly ID3D11Buffer _constants;

    private readonly ID3D11Texture2D?[] _planes = new ID3D11Texture2D?[2];
    private readonly ID3D11ShaderResourceView?[] _planeSrv = new ID3D11ShaderResourceView?[2];
    private readonly ID3D11UnorderedAccessView?[] _planeUav = new ID3D11UnorderedAccessView?[2];
    private ID3D11Texture2D? _staging, _statsStaging;
    private float[] _lumaCur = [], _lumaPrev = [], _lumaAccepted = [];
    private bool _hasAccepted;
    private int _current;
    private bool _hasPrevious;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int TilesX => Width / Tile;
    public int TilesY => Height / Tile;

    /// <summary>The plane texture written last, or -1 when nothing has been analysed yet.</summary>
    public int LastWrittenPlaneIndex { get; private set; } = -1;

    /// <summary>One of the two ping-pong plane textures (3 x Height x Width fp16 planar RGB plus the stats rows).</summary>
    public ID3D11Texture2D? PlaneTexture(int index) => index is 0 or 1 ? _planes[index] : null;

    /// <summary>The plane texture holding the frame analysed last: what a zero-copy network reads.</summary>
    public ID3D11Texture2D? CurrentPlaneTexture => LastWrittenPlaneIndex >= 0 ? _planes[LastWrittenPlaneIndex] : null;

    /// <summary>Bytes of one planar RGB fp16 tensor at the configured size.</summary>
    public long TensorBytes => 3L * Width * Height * sizeof(ushort);

    public FrameAnalyzer(GpuDevice gpu)
    {
        _gpu = gpu;
        _shader = gpu.Device.CreateComputeShader(ShaderLibrary.Compile("DownscaleAnalyze.hlsl", "main", "cs_5_0"));
        _linearClamp = gpu.Device.CreateSamplerState(SamplerDescription.LinearClamp);
        _constants = gpu.Device.CreateBuffer((uint)sizeof(Params), BindFlags.ConstantBuffer);
    }

    /// <summary>(Re)allocates for an inference size; both dimensions must be multiples of 16.</summary>
    public void Configure(int width, int height)
    {
        if (width % Tile != 0 || height % Tile != 0)
            throw new ArgumentException($"inference size {width}x{height} must be a multiple of {Tile}");
        if (width == Width && height == Height) return;
        ReleaseTextures();
        Width = width;
        Height = height;

        var desc = new Texture2DDescription(Format.R16_Float, (uint)width, (uint)(3 * height + TilesY), 1, 1,
            BindFlags.ShaderResource | BindFlags.UnorderedAccess);
        for (int i = 0; i < 2; i++)
        {
            _planes[i] = _gpu.Device.CreateTexture2D(desc);
            _planeSrv[i] = _gpu.Device.CreateShaderResourceView(_planes[i]!);
            _planeUav[i] = _gpu.Device.CreateUnorderedAccessView(_planes[i]!);
        }
        var stagingDesc = desc;
        stagingDesc.BindFlags = BindFlags.None;
        stagingDesc.Usage = ResourceUsage.Staging;
        stagingDesc.CPUAccessFlags = CpuAccessFlags.Read;
        _staging = _gpu.Device.CreateTexture2D(stagingDesc);
        // Only the change statistics leave the GPU when the tensor stays there: a 2 x TilesX by TilesY box.
        _statsStaging = _gpu.Device.CreateTexture2D(new Texture2DDescription(Format.R16_Float, (uint)(2 * TilesX),
            (uint)TilesY, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));

        _lumaCur = new float[TilesX * TilesY];
        _lumaPrev = new float[TilesX * TilesY];
        _lumaAccepted = new float[TilesX * TilesY];
        _hasPrevious = _hasAccepted = false;
    }

    /// <summary>Forget the previous frame (after a pause, a seek or a source change).</summary>
    public void Reset() => _hasPrevious = _hasAccepted = false;

    /// <summary>
    /// Notes that the frame analysed last is used, and returns whether a scene cut separates it from the frame used
    /// before it. Frames that were analysed and then dropped in between do not hide a cut.
    /// </summary>
    public bool AcceptAndCheckCut()
    {
        bool cut = _hasAccepted && InterpolatIt.Timing.SceneCutDetector.IsCut(_lumaAccepted, _lumaCur, TilesX, TilesY);
        _lumaCur.CopyTo(_lumaAccepted, 0);
        _hasAccepted = true;
        return cut;
    }

    /// <summary>
    /// Runs the pass on <paramref name="source"/> and blocks until the result is read back.
    /// <paramref name="tensor"/> receives 3 x Height x Width fp16 values (planar RGB in [0,1]).
    /// </summary>
    public FrameStats Analyze(ID3D11ShaderResourceView source, int textureWidth, int textureHeight,
        int contentWidth, int contentHeight, nint tensor)
    {
        if (_staging is null) throw new InvalidOperationException("Configure must be called first.");
        int cur = _current, prev = 1 - cur;
        bool hasPrev = _hasPrevious;
        var ctx = _gpu.Context;

        var p = MakeParams(textureWidth, textureHeight, contentWidth, contentHeight, hasPrev);

        using (_gpu.UseContext())
        {
            ctx.UpdateSubresource(in p, _constants);
            ctx.CSSetShader(_shader);
            ctx.CSSetConstantBuffer(0, _constants);
            ctx.CSSetSampler(0, _linearClamp);
            ctx.CSSetShaderResource(0, source);
            ctx.CSSetShaderResource(1, _planeSrv[prev]!);
            ctx.CSSetUnorderedAccessView(0, _planeUav[cur]!);
            ctx.Dispatch((uint)TilesX, (uint)TilesY, 1);
            ctx.CSUnsetUnorderedAccessView(0);
            ctx.CSUnsetShaderResources(0, 2);
            ctx.CopyResource(_staging, _planes[cur]!);
        }
        _gpu.WaitForGpu();      // so the Map below returns at once and the lock is never held across a stall

        FrameStats stats;
        using (_gpu.UseContext())
        {
            var map = ctx.Map(_staging, 0, MapMode.Read);
            try
            {
                CopyPlanes(map, tensor);
                stats = ReadStats(map, hasPrev);
            }
            finally
            {
                ctx.Unmap(_staging, 0);
            }
        }

        LastWrittenPlaneIndex = cur;
        _current = prev;
        _hasPrevious = true;
        return stats;
    }

    /// <summary>
    /// Runs the same pass but leaves the tensor on the GPU for a network that reads the plane texture directly
    /// (zero-copy Direct3D 11 - CUDA interop). Nothing is read back and nothing is waited for.
    /// </summary>
    /// <param name="readStats">When false the change statistics stay on the GPU too: no staging copy, no stall.</param>
    /// <param name="source">The captured frame.</param>
    /// <returns>The statistics, or <c>default</c> when <paramref name="readStats"/> is false.</returns>
    public FrameStats AnalyzeGpuOnly(ID3D11ShaderResourceView source, int textureWidth, int textureHeight,
        int contentWidth, int contentHeight, bool readStats)
    {
        if (_planes[0] is null || _statsStaging is null) throw new InvalidOperationException("Configure must be called first.");
        int cur = _current, prev = 1 - cur;
        bool hasPrev = _hasPrevious;
        var ctx = _gpu.Context;

        var p = MakeParams(textureWidth, textureHeight, contentWidth, contentHeight, hasPrev);

        using (_gpu.UseContext())
        {
            ctx.UpdateSubresource(in p, _constants);
            ctx.CSSetShader(_shader);
            ctx.CSSetConstantBuffer(0, _constants);
            ctx.CSSetSampler(0, _linearClamp);
            ctx.CSSetShaderResource(0, source);
            ctx.CSSetShaderResource(1, _planeSrv[prev]!);
            ctx.CSSetUnorderedAccessView(0, _planeUav[cur]!);
            ctx.Dispatch((uint)TilesX, (uint)TilesY, 1);
            ctx.CSUnsetUnorderedAccessView(0);
            ctx.CSUnsetShaderResources(0, 2);
            if (readStats)
            {
                // The statistics occupy their own rows (3H and below): copy only that box, not the three planes.
                var box = new Vortice.Mathematics.Box(0, 3 * Height, 0, 2 * TilesX, 3 * Height + TilesY, 1);
                ctx.CopySubresourceRegion(_statsStaging, 0, 0, 0, 0, _planes[cur]!, 0, box);
            }
            else
            {
                ctx.Flush();        // hand the work to the GPU without waiting for it
            }
        }

        LastWrittenPlaneIndex = cur;
        if (!readStats)
        {
            _current = prev;
            _hasPrevious = true;
            return default;
        }

        _gpu.WaitForGpu();      // so the Map below returns at once and the lock is never held across a stall
        FrameStats stats;
        using (_gpu.UseContext())
        {
            var map = ctx.Map(_statsStaging, 0, MapMode.Read);
            try
            {
                stats = ReadStatsFromBase((byte*)map.DataPointer, (int)map.RowPitch, hasPrev);
            }
            finally
            {
                ctx.Unmap(_statsStaging, 0);
            }
        }

        _current = prev;
        _hasPrevious = true;
        return stats;
    }

    /// <summary>
    /// Copies the planar RGB part (rows 0 .. 3 * Height - 1) of a plane texture into <paramref name="tensor"/>
    /// without running the pass again and without touching the frame history: the way back to the host when the
    /// zero-copy path fails after the analysis has already been done.
    /// </summary>
    public void CopyPlaneToHost(int planeIndex, nint tensor)
    {
        if (planeIndex is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(planeIndex));
        var plane = _planes[planeIndex] ?? throw new InvalidOperationException("Configure must be called first.");
        if (_staging is null) throw new InvalidOperationException("Configure must be called first.");
        var ctx = _gpu.Context;

        using (_gpu.UseContext()) ctx.CopyResource(_staging, plane);
        _gpu.WaitForGpu();
        using (_gpu.UseContext())
        {
            var map = ctx.Map(_staging, 0, MapMode.Read);
            try
            {
                CopyPlanes(map, tensor);
            }
            finally
            {
                ctx.Unmap(_staging, 0);
            }
        }
    }

    private Params MakeParams(int textureWidth, int textureHeight, int contentWidth, int contentHeight, bool hasPrev) => new()
    {
        SrcTexSize = new Vector2(textureWidth, textureHeight),
        SrcContentSize = new Vector2(contentWidth, contentHeight),
        DstW = (uint)Width,
        DstH = (uint)Height,
        TapsX = TapCount(contentWidth, Width),
        TapsY = TapCount(contentHeight, Height),
        HasPrev = hasPrev ? 1u : 0u,
    };

    private static uint TapCount(int source, int destination)
        => (uint)Math.Clamp((int)Math.Ceiling(source / (2.0 * destination) - 1e-6), 1, 8);

    private void CopyPlanes(MappedSubresource map, nint tensor)
    {
        int rowBytes = Width * sizeof(ushort);
        int rows = 3 * Height;
        byte* src = (byte*)map.DataPointer;
        byte* dst = (byte*)tensor;
        if (map.RowPitch == rowBytes)
        {
            Buffer.MemoryCopy(src, dst, (long)rows * rowBytes, (long)rows * rowBytes);
            return;
        }
        for (int y = 0; y < rows; y++)
            Buffer.MemoryCopy(src + (long)y * map.RowPitch, dst + (long)y * rowBytes, rowBytes, rowBytes);
    }

    /// <summary>Reads the statistics rows of a mapped full plane image (the tensor rows come first).</summary>
    private FrameStats ReadStats(MappedSubresource map, bool hasPrev)
        => ReadStatsFromBase((byte*)map.DataPointer + (long)(3 * Height) * map.RowPitch, (int)map.RowPitch, hasPrev);

    /// <summary>Reads the diff and luma rows of a mapped statistics image (row 0 is the first tile row).</summary>
    private FrameStats ReadStatsFromBase(byte* statsBase, int rowPitch, bool hasPrev)
    {
        int tilesX = TilesX, tilesY = TilesY;
        (_lumaCur, _lumaPrev) = (_lumaPrev, _lumaCur);
        float maxDiff = 0f;
        int changed = 0, strong = 0;
        for (int ty = 0; ty < tilesY; ty++)
        {
            ushort* row = (ushort*)(statsBase + (long)ty * rowPitch);
            for (int tx = 0; tx < tilesX; tx++)
            {
                float diff = (float)BitConverter.UInt16BitsToHalf(row[tx]);
                if (diff > maxDiff) maxDiff = diff;
                if (diff > DuplicateThreshold) changed++;
                if (diff > StrongThreshold) strong++;
                _lumaCur[ty * tilesX + tx] = (float)BitConverter.UInt16BitsToHalf(row[tilesX + tx]);
            }
        }
        float ssim = hasPrev ? GlobalSsim(_lumaCur, _lumaPrev) : 1f;
        int tiles = tilesX * tilesY;
        return new FrameStats(hasPrev, hasPrev ? maxDiff : 1f, hasPrev ? changed : tiles, hasPrev ? strong : tiles, tiles, ssim);
    }

    /// <summary>Structural similarity of two tile-luma images taken as a whole (means, variances, covariance).</summary>
    internal static float GlobalSsim(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int n = Math.Min(a.Length, b.Length);
        if (n == 0) return 1f;
        double ma = 0, mb = 0;
        for (int i = 0; i < n; i++) { ma += a[i]; mb += b[i]; }
        ma /= n; mb /= n;
        double va = 0, vb = 0, cov = 0;
        for (int i = 0; i < n; i++)
        {
            double da = a[i] - ma, db = b[i] - mb;
            va += da * da; vb += db * db; cov += da * db;
        }
        va /= n; vb /= n; cov /= n;
        const double c1 = 0.01 * 0.01, c2 = 0.03 * 0.03;
        return (float)(((2 * ma * mb + c1) * (2 * cov + c2)) / ((ma * ma + mb * mb + c1) * (va + vb + c2)));
    }

    private void ReleaseTextures()
    {
        for (int i = 0; i < 2; i++)
        {
            _planeUav[i]?.Dispose(); _planeUav[i] = null;
            _planeSrv[i]?.Dispose(); _planeSrv[i] = null;
            _planes[i]?.Dispose(); _planes[i] = null;
        }
        _staging?.Dispose();
        _staging = null;
        _statsStaging?.Dispose();
        _statsStaging = null;
        LastWrittenPlaneIndex = -1;
    }

    public void Dispose()
    {
        ReleaseTextures();
        _constants.Dispose();
        _linearClamp.Dispose();
        _shader.Dispose();
    }
}
