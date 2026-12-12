using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using JeekPhoto.Client.Imaging;
using JeekTools;
using Microsoft.Extensions.Logging;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using ZLogger;
using AvaloniaMatrix = Avalonia.Matrix;

namespace JeekPhoto.Client.Controls;

/// <summary>An Ultra HDR picture as decoded: the SDR base (also what the zoom control draws) and its gain map.</summary>
public sealed record HdrPicture(Bitmap Base, Bitmap GainMap, GainMapParams Params, bool DisplayP3);

/// <summary>
/// Shows the photo of a <see cref="ZoomImage"/> in HDR: Direct3D 11 draws into a native window
/// with a 16-bit float swap chain in scRGB (linear light, 1.0 = 80 nits), applying the Ultra HDR
/// gain map per pixel, weighted by how much brighter than SDR white the screen can go. It
/// follows the zoom control under it (which keeps handling the mouse) frame by frame, using the
/// same transform. Until the gain map is there it draws the zoom control's bitmap as plain SDR,
/// at the brightness Windows gives SDR white, so swapping in the HDR picture does not flash.
/// </summary>
public sealed class HdrPhotoView : UserControl
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(HdrPhotoView));

    public static readonly StyledProperty<ZoomImage?> TargetProperty =
        AvaloniaProperty.Register<HdrPhotoView, ZoomImage?>(nameof(Target));

    public static readonly StyledProperty<HdrPicture?> PictureProperty =
        AvaloniaProperty.Register<HdrPhotoView, HdrPicture?>(nameof(Picture));

    public static readonly StyledProperty<HdrDisplayInfo?> DisplayProperty =
        AvaloniaProperty.Register<HdrPhotoView, HdrDisplayInfo?>(nameof(Display));

    private readonly NativeSurface _surface = new() { Name = "HdrSurface" };
    private Renderer? _renderer;
    private bool _failed;

    public HdrPhotoView()
    {
        Content = _surface;
        IsHitTestVisible = false;
        _surface.HandleChanged += _ =>
        {
            _renderer?.Dispose();
            _renderer = null;
            Draw();
        };
    }

    public ZoomImage? Target
    {
        get => GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    public HdrPicture? Picture
    {
        get => GetValue(PictureProperty);
        set => SetValue(PictureProperty, value);
    }

    public HdrDisplayInfo? Display
    {
        get => GetValue(DisplayProperty);
        set => SetValue(DisplayProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TargetProperty)
        {
            if (change.OldValue is ZoomImage old)
                old.ViewChanged -= Draw;
            if (change.NewValue is ZoomImage target)
                target.ViewChanged += Draw;
        }

        if (change.Property == TargetProperty || change.Property == PictureProperty || change.Property == DisplayProperty || change.Property == IsVisibleProperty)
            Draw();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Draw();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _renderer?.Dispose();
        _renderer = null;
    }

    /// <summary>Draws the target's current view; called whenever it renders (zoom, pan, turn, new bitmap).</summary>
    private void Draw()
    {
        if (_failed || !IsVisible || _surface.Handle == IntPtr.Zero || Target is not { } target || Display is not { } display)
            return;
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var width = (int)Math.Ceiling(Bounds.Width * scaling);
        var height = (int)Math.Ceiling(Bounds.Height * scaling);
        if (width <= 0 || height <= 0)
            return;
        try
        {
            _renderer ??= new Renderer(_surface.Handle);
            _renderer.Draw(width, height, target.Source, target.ViewMatrix * AvaloniaMatrix.CreateScale(scaling, scaling), Picture, display);
        }
        catch (Exception ex)
        {
            // Without Direct3D the zoom control's SDR picture shows: hide this view.
            Log.ZLogWarning(ex, $"HDR rendering failed; showing SDR");
            _failed = true;
            IsVisible = false;
            target.SuppressDraw = false;
            _renderer?.Dispose();
            _renderer = null;
        }
    }

    /// <summary>The Direct3D side: device, swap chain, shaders and the textures of the bitmaps shown.</summary>
    private sealed class Renderer : IDisposable
    {
        private const string Shader = """
            cbuffer View : register(b0)
            {
                float4 RowX;      // device pixel -> base texture u: dot(RowX.xyz, float3(p, 1))
                float4 RowY;      // ... v
                float4 GainMin;   // log2 per channel; w: weight of the gain map (0 without one)
                float4 GainMax;   // log2 per channel; w: scRGB value of SDR white
                float4 Gamma;     // per channel; w: 1 when the base is Display P3
                float4 OffsetSdr; // per channel
                float4 OffsetHdr; // per channel
            };
            Texture2D BaseTexture : register(t0);
            Texture2D GainTexture : register(t1);
            SamplerState Linear : register(s0);

            float4 VS(uint id : SV_VertexID) : SV_Position
            {
                float2 corner = float2((id << 1) & 2, id & 2);
                return float4(corner * float2(2, -2) + float2(-1, 1), 0, 1);
            }

            float3 SrgbToLinear(float3 c)
            {
                return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4);
            }

            static const float3x3 P3ToRec709 =
            {
                 1.2249, -0.2247,  0.0000,
                -0.0420,  1.0419,  0.0000,
                -0.0197, -0.0786,  1.0979,
            };

            float4 PS(float4 position : SV_Position) : SV_Target
            {
                float3 p = float3(position.xy, 1);
                float2 uv = float2(dot(RowX.xyz, p), dot(RowY.xyz, p));
                if (any(uv < 0) || any(uv > 1))
                    return float4(0, 0, 0, 1);
                float3 sdr = SrgbToLinear(BaseTexture.Sample(Linear, uv).rgb);
                float3 hdr = sdr;
                if (GainMin.w > 0)
                {
                    float3 gain = pow(saturate(GainTexture.Sample(Linear, uv).rgb), 1 / Gamma.xyz);
                    float3 logBoost = lerp(GainMin.xyz, GainMax.xyz, gain);
                    hdr = (sdr + OffsetSdr.xyz) * exp2(logBoost * GainMin.w) - OffsetHdr.xyz;
                }
                if (Gamma.w > 0)
                    hdr = mul(P3ToRec709, hdr);
                return float4(hdr * GainMax.w, 1);
            }
            """;

        private readonly ID3D11Device _device;
        private readonly ID3D11DeviceContext _context;
        private readonly IDXGISwapChain1 _swapChain;
        private readonly ID3D11VertexShader _vertexShader;
        private readonly ID3D11PixelShader _pixelShader;
        private readonly ID3D11SamplerState _sampler;
        private readonly ID3D11Buffer _constants;
        private readonly float[] _constantData = new float[28];
        private ID3D11RenderTargetView? _target;
        private int _width;
        private int _height;
        private (Bitmap Bitmap, ID3D11ShaderResourceView View)? _base;
        private (Bitmap Bitmap, ID3D11ShaderResourceView View)? _gain;

        public Renderer(IntPtr window)
        {
            D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_0], out _device, out _context).CheckError();
            using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            using var factory = adapter.GetParent<IDXGIFactory2>();
            _swapChain = factory.CreateSwapChainForHwnd(_device, window, new SwapChainDescription1
            {
                Width = 16,
                Height = 16,
                Format = Format.R16G16B16A16_Float,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2,
                SwapEffect = SwapEffect.FlipDiscard,
                AlphaMode = AlphaMode.Ignore,
            });
            factory.MakeWindowAssociation(window, WindowAssociationFlags.IgnoreAll);
            using (var swapChain3 = _swapChain.QueryInterface<IDXGISwapChain3>())
                swapChain3.SetColorSpace1(ColorSpaceType.RgbFullG10NoneP709);
            _width = _height = 16;

            var vertexCode = Compiler.Compile(Shader, "VS", "HdrPhoto", "vs_5_0");
            var pixelCode = Compiler.Compile(Shader, "PS", "HdrPhoto", "ps_5_0");
            _vertexShader = _device.CreateVertexShader(vertexCode.Span);
            _pixelShader = _device.CreatePixelShader(pixelCode.Span);
            _sampler = _device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Clamp, TextureAddressMode.Clamp,
                TextureAddressMode.Clamp));
            _constants = _device.CreateBuffer(new BufferDescription(7 * 16, BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));
        }

        public void Draw(int width, int height, Bitmap? source, AvaloniaMatrix toDevice, HdrPicture? picture, HdrDisplayInfo display)
        {
            if (width != _width || height != _height || _target is null)
            {
                _context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
                _target?.Dispose();
                _target = null;
                _swapChain.ResizeBuffers(2, (uint)width, (uint)height, Format.R16G16B16A16_Float, SwapChainFlags.None).CheckError();
                using var buffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
                _target = _device.CreateRenderTargetView(buffer);
                _width = width;
                _height = height;
            }

            var sdrWhite = display.SdrWhiteNits / 80f;
            _context.ClearRenderTargetView(_target, new Color4(0, 0, 0, 1));
            if (source is not null && toDevice.TryInvert(out var toImage))
            {
                var baseView = Texture(ref _base, source);
                var hdr = picture is not null && ReferenceEquals(picture.Base, source) ? picture : null;
                var gainView = hdr is null ? baseView : Texture(ref _gain, hdr.GainMap);
                var p = hdr?.Params;
                // Full weight once the screen has all the headroom the photo was made for.
                var weight = p is null ? 0 : p.CapacityMax <= p.CapacityMin ? 1
                    : Math.Clamp((display.HeadroomLog2 - p.CapacityMin) / (p.CapacityMax - p.CapacityMin), 0, 1);
                float w = source.PixelSize.Width, h = source.PixelSize.Height;
                // Avalonia matrices map row vectors: x' = x*M11 + y*M21 + M31.
                var data = _constantData;
                data[0] = (float)toImage.M11 / w; data[1] = (float)toImage.M21 / w; data[2] = (float)toImage.M31 / w; data[3] = 0;
                data[4] = (float)toImage.M12 / h; data[5] = (float)toImage.M22 / h; data[6] = (float)toImage.M32 / h; data[7] = 0;
                data[8] = p?.Min[0] ?? 0; data[9] = p?.Min[1] ?? 0; data[10] = p?.Min[2] ?? 0; data[11] = hdr is null ? 0 : Math.Max(weight, 1e-6f);
                data[12] = p?.Max[0] ?? 0; data[13] = p?.Max[1] ?? 0; data[14] = p?.Max[2] ?? 0; data[15] = sdrWhite;
                data[16] = p?.Gamma[0] ?? 1; data[17] = p?.Gamma[1] ?? 1; data[18] = p?.Gamma[2] ?? 1; data[19] = hdr?.DisplayP3 == true ? 1 : 0;
                data[20] = p?.OffsetSdr[0] ?? 0; data[21] = p?.OffsetSdr[1] ?? 0; data[22] = p?.OffsetSdr[2] ?? 0; data[23] = 0;
                data[24] = p?.OffsetHdr[0] ?? 0; data[25] = p?.OffsetHdr[1] ?? 0; data[26] = p?.OffsetHdr[2] ?? 0; data[27] = 0;
                var mapped = _context.Map(_constants, 0, MapMode.WriteDiscard);
                Marshal.Copy(data, 0, mapped.DataPointer, data.Length);
                _context.Unmap(_constants, 0);

                _context.OMSetRenderTargets(_target);
                _context.RSSetViewport(new Viewport(0, 0, width, height));
                _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                _context.VSSetShader(_vertexShader);
                _context.PSSetShader(_pixelShader);
                _context.PSSetConstantBuffer(0, _constants);
                _context.PSSetShaderResources(0, [baseView, gainView]);
                _context.PSSetSampler(0, _sampler);
                _context.Draw(3, 0);
            }

            // Non-blocking present: under DWM FlipDiscard, sync interval 0 avoids stalling the UI thread on VSync.
            _swapChain.Present(0, PresentFlags.None);
        }

        /// <summary>The bitmap as a mipmapped texture, uploaded once while it stays the same.</summary>
        private ID3D11ShaderResourceView Texture(ref (Bitmap Bitmap, ID3D11ShaderResourceView View)? cache, Bitmap bitmap)
        {
            if (cache is { } cached && ReferenceEquals(cached.Bitmap, bitmap))
                return cached.View;
            var oldView = cache?.View;
            cache = null;
            oldView?.Dispose();
            int width = bitmap.PixelSize.Width, height = bitmap.PixelSize.Height;
            // Through a BGRA copy, whatever the bitmap's own format.
            using var bgra = new WriteableBitmap(bitmap.PixelSize, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using var locked = bgra.Lock();
            bitmap.CopyPixels(locked);
            using var texture = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 0,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                MiscFlags = ResourceOptionFlags.GenerateMips,
            });
            _context.UpdateSubresource(texture, 0, null, locked.Address, (uint)locked.RowBytes, 0);
            var view = _device.CreateShaderResourceView(texture);
            _context.GenerateMips(view);
            cache = (bitmap, view);
            return view;
        }

        public void Dispose()
        {
            _base?.View.Dispose();
            _gain?.View.Dispose();
            _target?.Dispose();
            _constants.Dispose();
            _sampler.Dispose();
            _pixelShader.Dispose();
            _vertexShader.Dispose();
            _swapChain.Dispose();
            _context.Dispose();
            _device.Dispose();
        }
    }
}
