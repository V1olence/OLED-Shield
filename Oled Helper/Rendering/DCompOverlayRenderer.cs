using System.Numerics;
using OledHelper.Abstractions;
using OledHelper.Models;
using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using AlphaMode = Vortice.DXGI.AlphaMode;
using FeatureLevel = Vortice.Direct3D.FeatureLevel;
using InterpolationMode = Vortice.Direct2D1.InterpolationMode;

namespace OledHelper.Rendering;

/// <summary>
/// Event-driven Direct3D 11 + Direct2D + DirectComposition overlay renderer.
/// Uses a DXGI_FORMAT_R16G16B16A16_FLOAT premultiplied swap chain in scRGB linear space
/// (DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709) so 0.0f alpha leaves SDR/HDR pixels 100% untouched
/// while pure-black alpha masks attenuate static UI regions smoothly without clipping HDR highlights.
/// </summary>
public sealed class DCompOverlayRenderer : IOverlayRenderer
{
    private static readonly FeatureLevel[] SupportedFeatureLevels =
    [
        FeatureLevel.Level_11_1,
        FeatureLevel.Level_11_0
    ];

    private nint _hwnd;
    private int _width;
    private int _height;
    private bool _isRootAttached;
    private bool _disposed;

    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private ID2D1Factory1? _d2dFactory;
    private ID2D1Device? _d2dDevice;
    private ID2D1DeviceContext? _d2dContext;
    private IDXGISwapChain1? _swapChain;
    private ID2D1Bitmap1? _targetBitmap;
    private ID2D1Bitmap1? _maskBitmap;
    private IDCompositionDevice? _dCompDevice;
    private IDCompositionTarget? _dCompTarget;
    private IDCompositionVisual? _rootVisual;

    private MaskBuffer? _retainedMaskBuffer;

    public bool IsInitialized => _d3dDevice is not null && _swapChain is not null && _dCompDevice is not null;
    public bool IsHdrColorSpaceActive { get; private set; }

    public event EventHandler? DeviceRecreated;

    public void Initialize(nint hwnd, int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (hwnd == 0)
        {
            throw new ArgumentException("Overlay HWND cannot be null.", nameof(hwnd));
        }

        _hwnd = hwnd;
        _width = Math.Max(1, width);
        _height = Math.Max(1, height);

        CreateDevicePipeline();
    }

    public void Resize(int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int clampedWidth = Math.Max(1, width);
        int clampedHeight = Math.Max(1, height);

        if (!IsInitialized)
        {
            return;
        }

        if (clampedWidth == _width && clampedHeight == _height)
        {
            return;
        }

        _width = clampedWidth;
        _height = clampedHeight;

        if (_d2dContext is not null)
        {
            _d2dContext.Target = null;
        }

        DisposeAndNull(ref _targetBitmap);

        Result hr = _swapChain!.ResizeBuffers(
            2,
            (uint)_width,
            (uint)_height,
            Format.R16G16B16A16_Float,
            SwapChainFlags.None);

        if (IsDeviceLost(hr))
        {
            HandleDeviceLost();
            return;
        }

        hr.CheckError();
        BindSwapChainBackBufferToD2D();
    }

    public void SetMask(MaskBuffer? mask)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _retainedMaskBuffer = mask;
        UploadMaskBitmap();
    }

    public void SetVisible(bool visible)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_dCompTarget is null || _dCompDevice is null || _rootVisual is null)
        {
            return;
        }

        if (visible && !_isRootAttached)
        {
            _dCompTarget.SetRoot(_rootVisual).CheckError();
            _dCompDevice.Commit().CheckError();
            _isRootAttached = true;
        }
        else if (!visible && _isRootAttached)
        {
            _dCompTarget.SetRoot(null).CheckError();
            _dCompDevice.Commit().CheckError();
            _isRootAttached = false;
        }
    }

    public void Render(OverlayRenderParams renderParams)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsInitialized || _d2dContext is null || _swapChain is null)
        {
            return;
        }

        float effectiveOpacity = Math.Clamp(renderParams.MasterOpacity, 0f, 1f);
        if (renderParams.HoverState.IsActive)
        {
            effectiveOpacity *= Math.Clamp(renderParams.HoverState.RevealOpacityMultiplier, 0f, 1f);
        }

        _d2dContext.BeginDraw();
        // 0.0f alpha in premultiplied scRGB FP16 leaves underlying game/desktop pixels completely untouched.
        _d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));

        if (_maskBitmap is not null && effectiveOpacity > 0.0001f && _retainedMaskBuffer is not null)
        {
            Rect destRect = ComputeDestinationRect(
                _retainedMaskBuffer.Width,
                _retainedMaskBuffer.Height,
                _width,
                _height,
                renderParams.ScaleMode);

            _d2dContext.DrawBitmap(
                _maskBitmap,
                destRect,
                effectiveOpacity,
                InterpolationMode.HighQualityCubic,
                null,
                null);
        }

        Result endDrawHr = _d2dContext.EndDraw();
        if (IsDeviceLost(endDrawHr))
        {
            HandleDeviceLost();
            return;
        }
        endDrawHr.CheckError();

        // SyncInterval = 0 ensures composition flip never blocks on VBlank or disrupts VRR / G-Sync cadence.
        Result presentHr = _swapChain.Present(0, PresentFlags.None);
        if (IsDeviceLost(presentHr))
        {
            HandleDeviceLost();
            return;
        }
        presentHr.CheckError();
    }

    private void CreateDevicePipeline()
    {
        ReleaseDeviceResources();

        Result hr = D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            SupportedFeatureLevels,
            out _d3dDevice,
            out _d3dContext);

        if (hr.Failure)
        {
            // Fallback to WARP if hardware adapter initialization fails in headless/virtual environments.
            D3D11.D3D11CreateDevice(
                null,
                DriverType.Warp,
                DeviceCreationFlags.BgraSupport,
                SupportedFeatureLevels,
                out _d3dDevice,
                out _d3dContext).CheckError();
        }

        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(FactoryType.SingleThreaded);

        using IDXGIDevice dxgiDevice = _d3dDevice!.QueryInterface<IDXGIDevice>();
        _d2dDevice = _d2dFactory.CreateDevice(dxgiDevice);
        _d2dContext = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
        _d2dContext.UnitMode = UnitMode.Pixels;

        using (IDXGIAdapter adapter = dxgiDevice.GetAdapter())
        using (IDXGIFactory2 dxgiFactory = adapter.GetParent<IDXGIFactory2>())
        {
            var swapChainDesc = new SwapChainDescription1
            {
                Width = (uint)_width,
                Height = (uint)_height,
                Format = Format.R16G16B16A16_Float,
                Stereo = false,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipSequential,
                AlphaMode = AlphaMode.Premultiplied,
                Flags = SwapChainFlags.None
            };

            _swapChain = dxgiFactory.CreateSwapChainForComposition(_d3dDevice, swapChainDesc);
        }

        ConfigureScRgbColorSpace();
        BindSwapChainBackBufferToD2D();

        _dCompDevice = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
        _dCompDevice.CreateTargetForHwnd(_hwnd, true, out _dCompTarget).CheckError();
        _dCompDevice.CreateVisual(out _rootVisual).CheckError();

        _rootVisual!.SetContent(_swapChain).CheckError();
        _dCompTarget!.SetRoot(_rootVisual).CheckError();
        _dCompDevice.Commit().CheckError();
        _isRootAttached = true;

        UploadMaskBitmap();
    }

    private void ConfigureScRgbColorSpace()
    {
        IsHdrColorSpaceActive = false;
        if (_swapChain is null)
        {
            return;
        }

        using IDXGISwapChain3? swapChain3 = _swapChain.QueryInterfaceOrNull<IDXGISwapChain3>();
        if (swapChain3 is null)
        {
            return;
        }

        SwapChainColorSpaceSupportFlags support = swapChain3.CheckColorSpaceSupport(ColorSpaceType.RgbFullG10NoneP709);
        if ((support & SwapChainColorSpaceSupportFlags.Present) != 0)
        {
            swapChain3.SetColorSpace1(ColorSpaceType.RgbFullG10NoneP709);
            IsHdrColorSpaceActive = true;
        }
    }

    private void BindSwapChainBackBufferToD2D()
    {
        if (_swapChain is null || _d2dContext is null)
        {
            return;
        }

        using IDXGISurface backBuffer = _swapChain.GetBuffer<IDXGISurface>(0);
        var targetProps = new BitmapProperties1(
            new Vortice.DCommon.PixelFormat(Format.R16G16B16A16_Float, Vortice.DCommon.AlphaMode.Premultiplied),
            96f,
            96f,
            BitmapOptions.Target | BitmapOptions.CannotDraw);

        _targetBitmap = _d2dContext.CreateBitmapFromDxgiSurface(backBuffer, targetProps);
        _d2dContext.Target = _targetBitmap;
    }

    private unsafe void UploadMaskBitmap()
    {
        DisposeAndNull(ref _maskBitmap);

        if (_d2dContext is null || _retainedMaskBuffer is null)
        {
            return;
        }

        var bitmapProps = new BitmapProperties1(
            new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            96f,
            96f,
            BitmapOptions.None);

        fixed (byte* dataPtr = _retainedMaskBuffer.PremultipliedBlackBgra)
        {
            _maskBitmap = _d2dContext.CreateBitmap(
                new SizeI(_retainedMaskBuffer.Width, _retainedMaskBuffer.Height),
                (nint)dataPtr,
                (uint)_retainedMaskBuffer.Stride,
                bitmapProps);
        }
    }

    private static Rect ComputeDestinationRect(
        int srcWidth,
        int srcHeight,
        int dstWidth,
        int dstHeight,
        MaskScaleMode scaleMode)
    {
        return scaleMode switch
        {
            MaskScaleMode.FitUniform => ComputeUniformFitRect(srcWidth, srcHeight, dstWidth, dstHeight),
            MaskScaleMode.CenterUnscaled => new Rect(
                (dstWidth - srcWidth) * 0.5f,
                (dstHeight - srcHeight) * 0.5f,
                srcWidth,
                srcHeight),
            _ => new Rect(0f, 0f, dstWidth, dstHeight)
        };
    }

    private static Rect ComputeUniformFitRect(int srcWidth, int srcHeight, int dstWidth, int dstHeight)
    {
        float scale = MathF.Min((float)dstWidth / srcWidth, (float)dstHeight / srcHeight);
        float drawWidth = srcWidth * scale;
        float drawHeight = srcHeight * scale;
        float offsetX = (dstWidth - drawWidth) * 0.5f;
        float offsetY = (dstHeight - drawHeight) * 0.5f;
        return new Rect(offsetX, offsetY, drawWidth, drawHeight);
    }

    private static bool IsDeviceLost(Result hr)
    {
        const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
        const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);
        const int D2DERR_RECREATE_TARGET = unchecked((int)0x8899000C);

        return hr.Code is DXGI_ERROR_DEVICE_REMOVED or DXGI_ERROR_DEVICE_RESET or D2DERR_RECREATE_TARGET;
    }

    private void HandleDeviceLost()
    {
        CreateDevicePipeline();
        DeviceRecreated?.Invoke(this, EventArgs.Empty);
    }

    private void ReleaseDeviceResources()
    {
        if (_d2dContext is not null)
        {
            _d2dContext.Target = null;
        }

        if (_dCompTarget is not null && _dCompDevice is not null && _isRootAttached)
        {
            try
            {
                _dCompTarget.SetRoot(null);
                _dCompDevice.Commit();
            }
            catch
            {
                // Ignore teardown errors during device loss or window destruction.
            }
        }

        _isRootAttached = false;

        DisposeAndNull(ref _maskBitmap);
        DisposeAndNull(ref _targetBitmap);
        DisposeAndNull(ref _rootVisual);
        DisposeAndNull(ref _dCompTarget);
        DisposeAndNull(ref _dCompDevice);
        DisposeAndNull(ref _swapChain);
        DisposeAndNull(ref _d2dContext);
        DisposeAndNull(ref _d2dDevice);
        DisposeAndNull(ref _d2dFactory);
        DisposeAndNull(ref _d3dContext);
        DisposeAndNull(ref _d3dDevice);
    }

    private static void DisposeAndNull<T>(ref T? disposable) where T : class, IDisposable
    {
        T? copy = disposable;
        disposable = null;
        copy?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _retainedMaskBuffer = null;
        ReleaseDeviceResources();
    }
}
