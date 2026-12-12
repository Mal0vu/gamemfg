using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using InterpolatIt.Core.Gpu;
using InterpolatIt.Core.Native;
using InterpolatIt.Core.Presentation;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace InterpolatIt.Core.Benchmark;

/// <summary>
/// The benchmark's source: a window that plays a synthetic film at exactly 24 frames per second. Every computer
/// gets the same picture, so results from different graphics cards can be compared. The picture has what makes
/// interpolation work: a camera pan over detailed texture, an object moving against it and fine static detail.
/// It runs in a process of its own, as a real player does, and ends when its window is closed or its parent exits.
/// </summary>
public static unsafe class BenchmarkPattern
{
    public const string ClassName = "AIFrameGeneratorBenchmark";
    public const string Title = "AI Frame Generator benchmark";
    public const int Width = 1280, Height = 720;
    public const double FramesPerSecond = 24;

    /// <summary>The longest the window stays open, should its parent fail to close it.</summary>
    private const double Lifetime = 15 * 60;

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public Vector2 Size;
        public float Time, Pad;
    }

    private const string Shader =
        """
        cbuffer P : register(b0) { float2 Size; float Time; float Pad; };

        float hash(float2 p) { return frac(sin(dot(p, float2(127.1, 311.7))) * 43758.5453); }
        float noise(float2 p)
        {
            float2 i = floor(p), f = frac(p);
            float2 u = f * f * (3 - 2 * f);
            return lerp(lerp(hash(i), hash(i + float2(1, 0)), u.x), lerp(hash(i + float2(0, 1)), hash(i + 1), u.x), u.y);
        }

        float4 main(float4 pos : SV_Position) : SV_Target
        {
            float2 p = pos.xy;
            // a landscape the camera pans across at 120 pixels per second
            float2 world = p + float2(Time * 120.0, 0);
            float n = 0.55 * noise(world / 90) + 0.30 * noise(world / 23) + 0.15 * noise(world / 6);
            float3 c = lerp(float3(0.10, 0.18, 0.12), float3(0.55, 0.50, 0.35), n);
            c = lerp(float3(0.35, 0.50, 0.70), c, smoothstep(0.30, 0.36, p.y / Size.y + 0.04 * noise(world / 150)));

            // a textured object crossing the picture faster than the background, and back
            float span = Size.x - 260;
            float phase = frac(Time / 6.0) * 2;
            float2 box = float2(30 + span * (phase < 1 ? phase : 2 - phase), Size.y * 0.52 + 60 * sin(Time * 1.7));
            float2 q = p - box;
            if (q.x >= 0 && q.x < 200 && q.y >= 0 && q.y < 140)
            {
                float m = noise(q / 7) * 0.7 + noise(q / 2.5) * 0.3;
                c = float3(0.85, 0.30 + 0.5 * m, 0.15 + 0.3 * m);
            }

            // static fine detail, like subtitles or a logo: must stay sharp
            if (p.x > 40 && p.x < 330 && p.y > Size.y - 120 && p.y < Size.y - 40)
            {
                uint gx = (uint)p.x % 6, gy = (uint)p.y % 6;
                if (gx == 0 || gy == 0) c = float3(0.92, 0.92, 0.92);
            }
            return float4(c, 1);
        }
        """;

    /// <summary>
    /// Opens the window on the monitor of <paramref name="near"/> and plays until it is closed, the parent process
    /// <paramref name="parentId"/> exits, or the lifetime runs out. <paramref name="ready"/> gets the window handle.
    /// </summary>
    public static int Run(nint near, int parentId, Action<nint> ready)
    {
        User32.SetProcessDpiAwarenessContext(User32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        Process? parent = null;
        try { if (parentId > 0) parent = Process.GetProcessById(parentId); }
        catch (ArgumentException) { return 1; }        // the parent is gone already

        // The size is fixed so that results are comparable; only a screen too small for it gets a smaller window.
        int width = Width, height = Height;
        var monitor = new MONITORINFOEXW { Size = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
        bool known = User32.GetMonitorInfoW(User32.MonitorFromWindow(near, User32.MONITOR_DEFAULTTONEAREST), ref monitor);
        const uint style = 0x00C00000 | 0x00080000 | 0x00020000;       // caption, system menu, minimize box
        var frame = new RECT { Left = 0, Top = 0, Right = width, Bottom = height };
        User32.AdjustWindowRectEx(ref frame, style, false, 0);
        if (known && (frame.Width > monitor.Work.Width || frame.Height > monitor.Work.Height))
        {
            double scale = Math.Min((monitor.Work.Width - (frame.Width - width)) / (double)width,
                (monitor.Work.Height - (frame.Height - height)) / (double)height);
            width = (int)(width * scale) & ~1;
            height = (int)(height * scale) & ~1;
            frame = new RECT { Left = 0, Top = 0, Right = width, Bottom = height };
            User32.AdjustWindowRectEx(ref frame, style, false, 0);
        }
        int x = known ? monitor.Work.Left + (monitor.Work.Width - frame.Width) / 2 : 100;
        int y = known ? monitor.Work.Top + (monitor.Work.Height - frame.Height) / 2 : 100;

        bool quit = false;
        using var window = new Win32Window(ClassName, Title, style, User32.WS_EX_TOPMOST, x, y, frame.Width, frame.Height, 0,
            (hwnd, msg, wp, lp) =>
            {
                switch (msg)
                {
                    case User32.WM_DESTROY:
                        quit = true;
                        User32.PostQuitMessage(0);
                        return 0;
                    case User32.WM_ERASEBKGND:
                        return 1;
                }
                return null;
            });
        User32.ShowWindow(window.Handle, User32.SW_SHOW);
        User32.ShowWindow(window.Handle, User32.SW_SHOW);       // the first call of a process obeys STARTUPINFO instead
        User32.SetForegroundWindow(window.Handle);
        User32.GetClientRect(window.Handle, out RECT client);

        using var gpu = GpuDevice.Create();
        using var chain = new WindowSwapChain(gpu, window.Handle, client.Width, client.Height);
        using var vs = gpu.Device.CreateVertexShader(ShaderLibrary.Compile("Fullscreen.hlsl", "main", "vs_5_0"));
        using var ps = gpu.Device.CreatePixelShader(ShaderLibrary.CompileSource(Shader, "BenchmarkPattern", "main", "ps_5_0"));
        using var constants = gpu.Device.CreateBuffer((uint)sizeof(Params), BindFlags.ConstantBuffer);
        ready(window.Handle);

        double start = Qpc.Now, lastCheck = start;
        long drawn = -1;
        while (!quit)
        {
            if (!Win32Window.PumpPending()) break;
            if (!DisplayClock.WaitForTick()) continue;
            double now = Qpc.Now;
            if (now - lastCheck > 1)
            {
                lastCheck = now;
                if (now - start > Lifetime || parent is { HasExited: true }) break;
            }
            // A new film frame on the first refresh at or after its time, as a video player shows it.
            long index = (long)Math.Floor((now - start) * FramesPerSecond);
            if (index == drawn) continue;
            drawn = index;
            var p = new Params { Size = new Vector2(client.Width, client.Height), Time = (float)(index / FramesPerSecond) };
            using (gpu.UseContext())
            {
                var ctx = gpu.Context;
                ctx.UpdateSubresource(in p, constants);
                ctx.OMSetRenderTargets(chain.BackBufferTarget);
                ctx.RSSetViewport(0, 0, client.Width, client.Height);
                ctx.IASetInputLayout(null);
                ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                ctx.VSSetShader(vs);
                ctx.PSSetShader(ps);
                ctx.PSSetConstantBuffer(0, constants);
                ctx.Draw(3, 0);
                chain.Present(1);
            }
        }
        return 0;
    }
}
