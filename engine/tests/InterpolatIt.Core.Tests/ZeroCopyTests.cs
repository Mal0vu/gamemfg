using System.Runtime.InteropServices;
using InterpolatIt.Core.Gpu;
using InterpolatIt.Core.Inference;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace InterpolatIt.Core.Tests;

/// <summary>
/// The zero-copy path: the driver ABI the interop copies rely on, the planes whose contents replace the host
/// tensor, and the field texture the network writes into.
/// </summary>
public unsafe class ZeroCopyTests
{
    // The exact x64 layout of CUDA_MEMCPY2D_v2; a wrong offset silently copies the wrong rows.
    [Fact]
    public void The_copy_structure_matches_the_CUDA_ABI()
    {
        Assert.Equal(128, Marshal.SizeOf<Cuda.Memcpy2D>());
        Assert.Equal(0, Marshal.OffsetOf<Cuda.Memcpy2D>(nameof(Cuda.Memcpy2D.SrcXInBytes)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<Cuda.Memcpy2D>(nameof(Cuda.Memcpy2D.SrcY)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<Cuda.Memcpy2D>(nameof(Cuda.Memcpy2D.SrcMemoryType)).ToInt32());
        Assert.Equal(24, Marshal.OffsetOf<Cuda.Memcpy2D>(nameof(Cuda.Memcpy2D.SrcHost)).ToInt32());
        Assert.Equal(32, Marshal.OffsetOf<Cuda.Memcpy2D>(nameof(Cuda.Memcpy2D.SrcDevice)).ToInt32());
        Assert.Equal(40, Marshal.OffsetOf<Cuda.Memcpy2D>(nameof(Cuda.Memcpy2D.SrcArray)).ToInt32());
        Assert.Equal(48, Marshal.OffsetOf<Cuda.Memcpy2D>(nameof(Cuda.Memcpy2D.SrcPitch)).ToInt32());
        Assert.Equal(56, Marshal.OffsetOf<Cuda.Memcpy2D>(nameof(Cuda.Memcpy2D.DstXInBytes)).ToInt32());
        Assert.Equal(64, Marshal.OffsetOf<Cuda.Memcpy2D>(nameof(Cuda.Memcpy2D.DstY)).ToInt32());
        Assert.Equal(72, Marshal.OffsetOf<Cuda.Memcpy2D>(nameof(Cuda.Memcpy2D.DstMemoryType)).ToInt32());
        Assert.Equal(80, Marshal.OffsetOf<Cuda.Memcpy2D>(nameof(Cuda.Memcpy2D.DstHost)).ToInt32());
        Assert.Equal(88, Marshal.OffsetOf<Cuda.Memcpy2D>(nameof(Cuda.Memcpy2D.DstDevice)).ToInt32());
        Assert.Equal(96, Marshal.OffsetOf<Cuda.Memcpy2D>(nameof(Cuda.Memcpy2D.DstArray)).ToInt32());
        Assert.Equal(104, Marshal.OffsetOf<Cuda.Memcpy2D>(nameof(Cuda.Memcpy2D.DstPitch)).ToInt32());
        Assert.Equal(112, Marshal.OffsetOf<Cuda.Memcpy2D>(nameof(Cuda.Memcpy2D.WidthInBytes)).ToInt32());
        Assert.Equal(120, Marshal.OffsetOf<Cuda.Memcpy2D>(nameof(Cuda.Memcpy2D.Height)).ToInt32());
    }

    [Fact]
    public void The_memory_type_constants_match_the_driver()
    {
        Assert.Equal(1u, Cuda.MemoryTypeHost);
        Assert.Equal(2u, Cuda.MemoryTypeDevice);
        Assert.Equal(3u, Cuda.MemoryTypeArray);
        Assert.Equal(0u, Cuda.GraphicsRegisterFlagsNone);
        Assert.Equal(0u, Cuda.EventDefault);
    }

    /// <summary>The plane textures are what the network reads, so their shape and format are fixed.</summary>
    [Fact]
    public void The_analyser_planes_have_the_inference_shape()
    {
        using var gpu = TestGpu.Create();
        if (gpu is null) return;
        using var analyzer = new FrameAnalyzer(gpu);
        analyzer.Configure(64, 48);

        for (int i = 0; i < 2; i++)
        {
            var plane = analyzer.PlaneTexture(i);
            Assert.NotNull(plane);
            var desc = plane!.Description;
            Assert.Equal(Format.R16_Float, desc.Format);
            Assert.Equal(64u, desc.Width);
            Assert.Equal((uint)(3 * 48 + 48 / 16), desc.Height);        // three planes plus the tile-statistics rows
            Assert.Equal(1u, desc.ArraySize);
        }
        Assert.Null(analyzer.PlaneTexture(2));
        Assert.Null(analyzer.PlaneTexture(-1));
        Assert.Equal(-1, analyzer.LastWrittenPlaneIndex);
        Assert.Null(analyzer.CurrentPlaneTexture);
        analyzer.Dispose();
        Assert.Null(analyzer.PlaneTexture(0));
    }

    /// <summary>
    /// The statistics of the GPU-only pass must be the ones of the read-back pass: same shader, same tiles, only
    /// the tiny stats box leaves the card instead of the whole tensor.
    /// </summary>
    [Fact]
    public void The_gpu_only_pass_reports_the_same_statistics_as_the_read_back_pass()
    {
        using var gpu = TestGpu.Create();
        if (gpu is null) return;
        const int width = 64, height = 64;
        // Every 16x16 tile is one flat value, so the expected per-tile difference is known exactly.
        using var source = TestGpu.TileTexture(gpu, 4, 4, t => 64 + 8 * t);
        using var changed = TestGpu.TileTexture(gpu, 4, 4, t => 64 + 8 * (15 - t));

        using var readBack = new FrameAnalyzer(gpu);
        using var gpuOnly = new FrameAnalyzer(gpu);
        readBack.Configure(width, height);
        gpuOnly.Configure(width, height);

        ulong tensor = (ulong)(3 * width * height * sizeof(ushort));
        nint buffer = (nint)NativeMemory.Alloc((nuint)tensor);
        try
        {
            // The first frame of both paths has no predecessor: everything counts as changed.
            var first = readBack.Analyze(source, width, height, width, height, buffer);
            var firstGpu = gpuOnly.AnalyzeGpuOnly(source, width, height, width, height, readStats: true);
            Assert.Equal(first, firstGpu);
            Assert.Equal(0, gpuOnly.LastWrittenPlaneIndex);
            Assert.Same(gpuOnly.PlaneTexture(0), gpuOnly.CurrentPlaneTexture);

            // A different picture: the two paths must agree on the change statistics tile by tile.
            var second = readBack.Analyze(changed, width, height, width, height, buffer);
            var secondGpu = gpuOnly.AnalyzeGpuOnly(changed, width, height, width, height, readStats: true);
            Assert.Equal(second, secondGpu);
            Assert.True(second.HasPrevious);
            Assert.Equal(16, second.TileCount);
            // 8-bit levels of 120 difference (the brightest tile against its darkest) and 14 strongly changed tiles.
            Assert.True(Math.Abs(second.MaxTileDiff - 120f / 255f) < 1e-3f, $"max tile difference {second.MaxTileDiff}");
            Assert.Equal(16, second.ChangedTiles);
            Assert.Equal(14, second.StrongTiles);
            Assert.Equal(readBack.AcceptAndCheckCut(), gpuOnly.AcceptAndCheckCut());
            Assert.Equal(1, gpuOnly.LastWrittenPlaneIndex);
        }
        finally { NativeMemory.Free((void*)buffer); }
    }

    /// <summary>
    /// The way back to the host after a failed zero-copy submit: the plane is copied out without running the
    /// pass again and without touching the frame history.
    /// </summary>
    [Fact]
    public void A_plane_can_be_copied_to_the_host_without_analysing_again()
    {
        using var gpu = TestGpu.Create();
        if (gpu is null) return;
        const int width = 64, height = 64;
        using var source = TestGpu.TileTexture(gpu, 4, 4, t => 32 + 13 * t);

        using var readBack = new FrameAnalyzer(gpu);
        using var gpuOnly = new FrameAnalyzer(gpu);
        readBack.Configure(width, height);
        gpuOnly.Configure(width, height);

        int bytes = 3 * width * height * sizeof(ushort);
        nint expected = (nint)NativeMemory.Alloc((nuint)bytes);
        nint copied = (nint)NativeMemory.Alloc((nuint)bytes);
        try
        {
            readBack.Analyze(source, width, height, width, height, expected);
            gpuOnly.AnalyzeGpuOnly(source, width, height, width, height, readStats: false);
            int plane = gpuOnly.LastWrittenPlaneIndex;
            Assert.Equal(0, plane);

            gpuOnly.CopyPlaneToHost(plane, copied);
            Assert.True(new ReadOnlySpan<byte>((void*)expected, bytes).SequenceEqual(new ReadOnlySpan<byte>((void*)copied, bytes)));
            Assert.Equal(plane, gpuOnly.LastWrittenPlaneIndex);       // nothing moved: no analysis, no new pair
            Assert.Same(gpuOnly.PlaneTexture(plane), gpuOnly.CurrentPlaneTexture);
            Assert.Throws<ArgumentOutOfRangeException>(() => gpuOnly.CopyPlaneToHost(2, copied));

            // The next frame still ping-pongs as if the copy had never happened.
            gpuOnly.AnalyzeGpuOnly(source, width, height, width, height, readStats: false);
            Assert.Equal(1 - plane, gpuOnly.LastWrittenPlaneIndex);
        }
        finally
        {
            NativeMemory.Free((void*)copied);
            NativeMemory.Free((void*)expected);
        }
    }

    [Fact]
    public void Without_reading_the_statistics_nothing_leaves_the_graphics_card()
    {
        using var gpu = TestGpu.Create();
        if (gpu is null) return;
        using var source = TestGpu.NoiseTexture(gpu, 64, 64, seed: 3);
        using var analyzer = new FrameAnalyzer(gpu);
        analyzer.Configure(64, 64);

        var stats = analyzer.AnalyzeGpuOnly(source, 64, 64, 64, 64, readStats: false);
        Assert.Equal(default(FrameStats), stats);
        Assert.Equal(0, analyzer.LastWrittenPlaneIndex);
        Assert.Same(analyzer.PlaneTexture(0), analyzer.CurrentPlaneTexture);

        stats = analyzer.AnalyzeGpuOnly(source, 64, 64, 64, 64, readStats: false);
        Assert.Equal(default(FrameStats), stats);
        Assert.Equal(1, analyzer.LastWrittenPlaneIndex);
        Assert.Same(analyzer.PlaneTexture(1), analyzer.CurrentPlaneTexture);
    }

    /// <summary>The field texture is what CUDA writes and the synthesizer samples: five R16F slices.</summary>
    [Fact]
    public void The_synthesizer_field_is_five_float_slices()
    {
        using var gpu = TestGpu.Create();
        if (gpu is null) return;
        var synthesizer = new Synthesizer(gpu);
        Assert.Null(synthesizer.FieldTexture);
        synthesizer.Configure(64, 48);

        var field = synthesizer.FieldTexture;
        Assert.NotNull(field);
        var desc = field!.Description;
        Assert.Equal(Format.R16_Float, desc.Format);
        Assert.Equal(64u, desc.Width);
        Assert.Equal(48u, desc.Height);
        Assert.Equal(5u, desc.ArraySize);
        Assert.Equal(64, synthesizer.FieldWidth);
        Assert.Equal(48, synthesizer.FieldHeight);

        synthesizer.Dispose();
        Assert.Null(synthesizer.FieldTexture);
    }

    /// <summary>
    /// Without a working session (or with textures that are not allocated yet) the bridge must stay inactive and
    /// say why instead of throwing: the host-copy path depends on it.
    /// </summary>
    [Fact]
    public void Without_a_usable_session_the_bridge_stays_inactive()
    {
        using var gpu = TestGpu.Create();
        if (gpu is null) return;
        using var analyzer = new FrameAnalyzer(gpu);
        using var synthesizer = new Synthesizer(gpu);

        // The textures are not allocated yet and there is no session: no interop can be set up.
        using (var unconfigured = D3D11CudaBridge.TryCreate(null!, gpu, analyzer, synthesizer))
        {
            Assert.False(unconfigured.IsActive);
            Assert.False(string.IsNullOrWhiteSpace(unconfigured.FallbackReason));
            Assert.Equal(0, unconfigured.Width);
            Assert.False(unconfigured.TryGetLastInferenceMs(out _));
            unconfigured.Dispose();
        }

        analyzer.Configure(64, 64);
        synthesizer.Configure(64, 64);
        var bridge = D3D11CudaBridge.TryCreate(null!, gpu, analyzer, synthesizer);
        Assert.False(bridge.IsActive);
        Assert.False(string.IsNullOrWhiteSpace(bridge.FallbackReason));
        Assert.Throws<InvalidOperationException>(() => bridge.SubmitFromAnalyzer(null!, 0));
        Assert.Throws<InvalidOperationException>(() => bridge.RunToSynthesizer(null!, 0.5f));
        bridge.Dispose();
        bridge.Dispose();       // idempotent
        Assert.False(bridge.TryGetLastInferenceMs(out _));
    }

    /// <summary>
    /// Missing parts and mismatched sizes must be refused with a reason instead of an exception: the host-copy
    /// path depends on the bridge never blowing up.
    /// </summary>
    [Fact]
    public void An_incomplete_argument_list_is_refused_without_throwing()
    {
        using var gpu = TestGpu.Create();
        if (gpu is null) return;
        using var analyzer = new FrameAnalyzer(gpu);
        using var synthesizer = new Synthesizer(gpu);

        void Refused(D3D11CudaBridge bridge)
        {
            using (bridge)
            {
                Assert.False(bridge.IsActive);
                Assert.False(string.IsNullOrWhiteSpace(bridge.FallbackReason));
                Assert.Equal(0, bridge.Width);
                Assert.Equal(0, bridge.Height);
                bridge.Dispose();       // idempotent
            }
        }

        Refused(D3D11CudaBridge.TryCreate(null!, null!, analyzer, synthesizer));
        Refused(D3D11CudaBridge.TryCreate(null!, gpu, null!, synthesizer));
        Refused(D3D11CudaBridge.TryCreate(null!, gpu, analyzer, null!));
    }

    /// <summary>The two halves of the pipeline must have the same inference size before any interop is set up.</summary>
    [Fact]
    public void Mismatched_texture_sizes_are_refused()
    {
        using var gpu = TestGpu.Create();
        if (gpu is null) return;
        using var analyzer = new FrameAnalyzer(gpu);
        using var synthesizer = new Synthesizer(gpu);
        analyzer.Configure(64, 64);
        synthesizer.Configure(128, 128);

        using var bridge = D3D11CudaBridge.TryCreate(null!, gpu, analyzer, synthesizer);
        Assert.False(bridge.IsActive);
        Assert.Contains("size mismatch", bridge.FallbackReason);
        Assert.Contains("64x64", bridge.FallbackReason);
        Assert.Contains("128x128", bridge.FallbackReason);
        bridge.Dispose();
    }
}

/// <summary>A Direct3D 11 device for the tests, or null on a machine without a hardware adapter.</summary>
internal static unsafe class TestGpu
{
    public static GpuDevice? Create()
    {
        try { return GpuDevice.Create(); }
        catch (InvalidOperationException) { return null; }      // no hardware adapter here
    }

    /// <summary>A texture with a deterministic noise pattern, as colourful as the capture would be.</summary>
    public static ID3D11ShaderResourceView NoiseTexture(GpuDevice gpu, int width, int height, int seed)
    {
        var random = new Random(seed);
        var pixels = new uint[width * height];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = (uint)random.Next(1 << 24) | 0xFF000000u;
        return Upload(gpu, width, height, pixels);
    }

    /// <summary>One flat grey value per 16x16 tile, so the tile statistics have a known answer.</summary>
    public static ID3D11ShaderResourceView TileTexture(GpuDevice gpu, int tilesX, int tilesY, Func<int, int> level)
    {
        int width = tilesX * 16, height = tilesY * 16;
        var pixels = new uint[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte v = (byte)level(y / 16 * tilesX + x / 16);
                pixels[y * width + x] = 0xFF000000u | ((uint)v << 16) | ((uint)v << 8) | v;
            }
        }
        return Upload(gpu, width, height, pixels);
    }

    private static ID3D11ShaderResourceView Upload(GpuDevice gpu, int width, int height, uint[] pixels)
    {
        var texture = gpu.Device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)width,
            (uint)height, 1, 1, BindFlags.ShaderResource));
        fixed (uint* data = pixels)
        {
            using (gpu.UseContext())
                gpu.Context.UpdateSubresource(texture, 0, null, (nint)data, (uint)(width * 4), (uint)(width * height * 4));
        }
        var view = gpu.Device.CreateShaderResourceView(texture);
        texture.Dispose();
        return view;
    }
}
