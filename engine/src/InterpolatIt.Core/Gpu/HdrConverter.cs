using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace InterpolatIt.Core.Gpu;

/// <summary>
/// Turns a 16-bit scRGB frame (captured from a display in HDR) into the 8-bit sRGB picture the rest of the engine
/// works with, scaled so that the window's white is white again (see <see cref="Capture.DisplayColor"/>).
/// </summary>
public sealed unsafe class HdrConverter : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Settings
    {
        public float Scale;
        public Vector3 Padding;
    }

    private readonly GpuDevice _gpu;
    private readonly ID3D11VertexShader _vertex;
    private readonly ID3D11PixelShader _pixel;
    private readonly ID3D11Buffer _constants;
    private ID3D11Texture2D? _source;           // the capture pool's textures are copied here to be read by the shader
    private ID3D11ShaderResourceView? _sourceView;
    private int _width, _height;

    public HdrConverter(GpuDevice gpu)
    {
        _gpu = gpu;
        _vertex = gpu.Device.CreateVertexShader(ShaderLibrary.Compile("Fullscreen.hlsl", "main", "vs_5_0"));
        _pixel = gpu.Device.CreatePixelShader(ShaderLibrary.Compile("HdrToSdr.hlsl", "main", "ps_5_0"));
        _constants = gpu.Device.CreateBuffer((uint)sizeof(Settings), BindFlags.ConstantBuffer);
    }

    /// <summary>Converts the top-left <paramref name="width"/> x <paramref name="height"/> pixels of
    /// <paramref name="captured"/> into <paramref name="target"/>.</summary>
    public void Convert(ID3D11Texture2D captured, int width, int height, ID3D11RenderTargetView target, float scale)
    {
        if (_source is null || width > _width || height > _height)
        {
            _sourceView?.Dispose();
            _source?.Dispose();
            _width = Math.Max(width, _width);
            _height = Math.Max(height, _height);
            _source = _gpu.Device.CreateTexture2D(new Texture2DDescription(Format.R16G16B16A16_Float, (uint)_width, (uint)_height,
                1, 1, BindFlags.ShaderResource));
            _sourceView = _gpu.Device.CreateShaderResourceView(_source);
        }
        var settings = new Settings { Scale = scale };
        var ctx = _gpu.Context;
        using (_gpu.UseContext())
        {
            ctx.CopySubresourceRegion(_source, 0, 0, 0, 0, captured, 0, new Vortice.Mathematics.Box(0, 0, 0, width, height, 1));
            ctx.UpdateSubresource(in settings, _constants);
            ctx.OMSetRenderTargets(target);
            ctx.RSSetViewport(0, 0, width, height);
            ctx.IASetInputLayout(null);
            ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            ctx.VSSetShader(_vertex);
            ctx.PSSetShader(_pixel);
            ctx.PSSetConstantBuffer(0, _constants);
            ctx.PSSetShaderResource(0, _sourceView!);
            ctx.Draw(3, 0);
            ctx.PSUnsetShaderResources(0, 1);
            ctx.OMSetRenderTargets(0, [], null!);
        }
    }

    public void Dispose()
    {
        _sourceView?.Dispose();
        _source?.Dispose();
        _constants.Dispose();
        _pixel.Dispose();
        _vertex.Dispose();
    }
}
