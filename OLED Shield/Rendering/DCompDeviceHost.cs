using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using FeatureLevel = Vortice.Direct3D.FeatureLevel;

namespace OledShield.Rendering;

/// <summary>
/// Owns the D3D11, Direct2D 1.1, and DirectComposition device graph, root visual, HDR state, and VRAM trimming.
/// </summary>
internal sealed class DCompDeviceHost : IDisposable {
  private static readonly FeatureLevel[] SupportedFeatureLevels = [
    FeatureLevel.Level_11_1,
    FeatureLevel.Level_11_0
  ];

  private nint _hwnd;

  public ID3D11Device? D3DDevice { get; private set; }
  public ID3D11DeviceContext? D3DContext { get; private set; }
  public ID2D1Factory1? D2DFactory { get; private set; }
  public ID2D1Device? D2DDevice { get; private set; }
  public ID2D1DeviceContext? D2DContext { get; private set; }
  public IDCompositionDevice? DCompDevice { get; private set; }
  public IDCompositionTarget? DCompTarget { get; private set; }
  public IDCompositionVisual? RootVisual { get; private set; }

  public bool IsInitialized => D3DDevice is not null && D2DContext is not null && DCompDevice is not null;
  public bool IsHdrColorSpaceActive { get; private set; }

  public void Create(nint hwnd) {
    Release();
    _hwnd = hwnd;

    DeviceCreationFlags creationFlags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.Singlethreaded;
    Result hr = D3D11.D3D11CreateDevice(
        null,
        DriverType.Hardware,
        creationFlags,
        SupportedFeatureLevels,
        out ID3D11Device? d3dDevice,
        out ID3D11DeviceContext? d3dContext);

    if (hr.Failure) {
      D3D11.D3D11CreateDevice(
          null,
          DriverType.Warp,
          creationFlags,
          SupportedFeatureLevels,
          out d3dDevice,
          out d3dContext).CheckError();
    }

    D3DDevice = d3dDevice;
    D3DContext = d3dContext;
    D2DFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(FactoryType.SingleThreaded);

    using IDXGIDevice dxgiDevice = D3DDevice!.QueryInterface<IDXGIDevice>();
    D2DDevice = D2DFactory.CreateDevice(dxgiDevice);
    D2DDevice.MaximumTextureMemory = 0;

    D2DContext = D2DDevice.CreateDeviceContext(DeviceContextOptions.None);
    D2DContext.UnitMode = UnitMode.Pixels;

    QueryOutputHdrState();

    DCompDevice = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
    DCompDevice.CreateTargetForHwnd(_hwnd, true, out IDCompositionTarget target).CheckError();
    DCompDevice.CreateVisual(out IDCompositionVisual rootVisual).CheckError();
    DCompTarget = target;
    RootVisual = rootVisual;
  }

  public void QueryOutputHdrState() =>
      IsHdrColorSpaceActive = DCompHdrDetector.IsOutputHdrActive(D3DDevice, _hwnd);

  public void TrimGpuResources() {
    try {
      if (D2DContext is not null) {
        D2DContext.Target = null;
      }
      D2DDevice?.ClearResources(0);

      if (D3DContext is not null) {
        D3DContext.ClearState();
        D3DContext.Flush();
      }

      if (D3DDevice is not null) {
        using IDXGIDevice3? dxgi3 = D3DDevice.QueryInterfaceOrNull<IDXGIDevice3>();
        dxgi3?.Trim();
      }
    } catch {
      // Ignore driver-specific trim errors.
    }
  }

  public void Release() {
    if (D2DContext is not null) {
      D2DContext.Target = null;
    }

    IDCompositionVisual? rootVisual = RootVisual;
    IDCompositionTarget? dCompTarget = DCompTarget;
    IDCompositionDevice? dCompDevice = DCompDevice;
    ID2D1DeviceContext? d2dContext = D2DContext;
    ID2D1Device? d2dDevice = D2DDevice;
    ID2D1Factory1? d2dFactory = D2DFactory;
    ID3D11DeviceContext? d3dContext = D3DContext;
    ID3D11Device? d3dDevice = D3DDevice;

    RootVisual = null;
    DCompTarget = null;
    DCompDevice = null;
    D2DContext = null;
    D2DDevice = null;
    D2DFactory = null;
    D3DContext = null;
    D3DDevice = null;

    rootVisual?.Dispose();
    dCompTarget?.Dispose();
    dCompDevice?.Dispose();
    d2dContext?.Dispose();
    d2dDevice?.Dispose();
    d2dFactory?.Dispose();
    d3dContext?.Dispose();
    d3dDevice?.Dispose();
  }

  public static bool IsDeviceLost(Result hr) {
    const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
    const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);
    const int D2DERR_RECREATE_TARGET = unchecked((int)0x8899000C);

    return hr.Code is DXGI_ERROR_DEVICE_REMOVED or DXGI_ERROR_DEVICE_RESET or D2DERR_RECREATE_TARGET;
  }

  public static void DisposeAndNull<T>(ref T? disposable) where T : class, IDisposable {
    T? copy = disposable;
    disposable = null;
    copy?.Dispose();
  }

  public void Dispose() => Release();
}
