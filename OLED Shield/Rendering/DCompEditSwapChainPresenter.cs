using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using AlphaMode = Vortice.DXGI.AlphaMode;

namespace OledShield.Rendering;

/// <summary>
/// Manages the lazily allocated DXGI composition swap chain used exclusively during unbaked Edit Mode preview.
/// </summary>
internal sealed class DCompEditSwapChainPresenter : IDisposable {
  private IDXGISwapChain1? _swapChain;
  private ID2D1Bitmap1? _targetBitmap;

  public bool IsAllocated => _swapChain is not null;
  public IDXGISwapChain1? SwapChain => _swapChain;
  public ID2D1Bitmap1? TargetBitmap => _targetBitmap;

  public void EnsureAllocated(ID3D11Device d3dDevice, ID2D1DeviceContext d2dContext, int width, int height) {
    if (_swapChain is not null && _targetBitmap is not null) {
      return;
    }

    Release(d2dContext);

    using IDXGIDevice dxgiDevice = d3dDevice.QueryInterface<IDXGIDevice>();
    using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
    using IDXGIFactory2 dxgiFactory = adapter.GetParent<IDXGIFactory2>();

    var swapChainDesc = new SwapChainDescription1 {
      Width = (uint)width,
      Height = (uint)height,
      Format = Format.B8G8R8A8_UNorm,
      Stereo = false,
      SampleDescription = new SampleDescription(1, 0),
      BufferUsage = Usage.RenderTargetOutput,
      BufferCount = 2,
      Scaling = Scaling.Stretch,
      SwapEffect = SwapEffect.FlipSequential,
      AlphaMode = AlphaMode.Premultiplied,
      Flags = SwapChainFlags.None
    };

    _swapChain = dxgiFactory.CreateSwapChainForComposition(d3dDevice, swapChainDesc);
    using IDXGISurface backBuffer = _swapChain.GetBuffer<IDXGISurface>(0);
    var targetProps = new BitmapProperties1(
        new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
        96f,
        96f,
        BitmapOptions.Target | BitmapOptions.CannotDraw);

    _targetBitmap = d2dContext.CreateBitmapFromDxgiSurface(backBuffer, targetProps);
  }

  public Result Present() => _swapChain?.Present(0, PresentFlags.None) ?? Result.Ok;

  public void Release(ID2D1DeviceContext? d2dContext) {
    if (d2dContext is not null) {
      d2dContext.Target = null;
    }

    DCompDeviceHost.DisposeAndNull(ref _targetBitmap);
    DCompDeviceHost.DisposeAndNull(ref _swapChain);
  }

  public void Dispose() => Release(null);
}
