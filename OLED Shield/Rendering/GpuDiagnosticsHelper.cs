using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using AlphaMode = Vortice.DCommon.AlphaMode;
using InterpolationMode = Vortice.Direct2D1.InterpolationMode;
using MapFlags = Vortice.Direct3D11.MapFlags;

namespace OledShield.Rendering;

/// <summary>
/// GPU diagnostics &amp; test-readback helpers (VRAM queries and single-pixel staging readbacks).
/// </summary>
internal static class GpuDiagnosticsHelper {
  public static long QueryProcessVramBytes(ID3D11Device? d3dDevice, long fallbackEstimate) {
    if (d3dDevice is null) {
      return 0;
    }

    try {
      using IDXGIDevice dxgiDevice = d3dDevice.QueryInterface<IDXGIDevice>();
      using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
      using IDXGIAdapter3? adapter3 = adapter.QueryInterfaceOrNull<IDXGIAdapter3>();
      if (adapter3 is not null) {
        QueryVideoMemoryInfo memInfo = adapter3.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
        return (long)memInfo.CurrentUsage;
      }
    } catch {
      // Fallback on software/WARP adapters
    }

    return fallbackEstimate;
  }

  public static ID3D11Texture2D? CreateReadbackTextureFromBitmap(
      ID3D11Device? d3dDevice,
      ID2D1DeviceContext? d2dContext,
      ID2D1Bitmap1 bitmap,
      int width,
      int height) {
    if (d3dDevice is null || d2dContext is null) {
      return null;
    }

    var desc = new Texture2DDescription {
      Width = (uint)width,
      Height = (uint)height,
      MipLevels = 1,
      ArraySize = 1,
      Format = Format.B8G8R8A8_UNorm,
      SampleDescription = new SampleDescription(1, 0),
      Usage = ResourceUsage.Default,
      BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
      CPUAccessFlags = CpuAccessFlags.None,
      MiscFlags = ResourceOptionFlags.None
    };

    ID3D11Texture2D texture = d3dDevice.CreateTexture2D(desc);
    try {
      using IDXGISurface dxgi = texture.QueryInterface<IDXGISurface>();
      var targetProps = new BitmapProperties1(
          new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
          96f,
          96f,
          BitmapOptions.Target);
      using ID2D1Bitmap1 targetBmp = d2dContext.CreateBitmapFromDxgiSurface(dxgi, targetProps);
      d2dContext.Target = targetBmp;
      d2dContext.BeginDraw();
      d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));
      d2dContext.DrawBitmap(bitmap, new Rect(0f, 0f, width, height), 1f, InterpolationMode.NearestNeighbor, null, null);
      d2dContext.EndDraw();
      d2dContext.Target = null;
      return texture;
    } catch {
      d2dContext.Target = null;
      texture.Dispose();
      throw;
    }
  }

  public static unsafe (float R, float G, float B, float A) ReadPixel(
      ID3D11Device? d3dDevice,
      ID3D11DeviceContext? d3dContext,
      ID3D11Texture2D? readbackTexture,
      int regionX,
      int regionY,
      int regionW,
      int regionH,
      int x,
      int y) {
    if (d3dDevice is null || d3dContext is null || readbackTexture is null) {
      throw new InvalidOperationException("Self-test readback texture is not available (set RetainSelfTestReadbackTexture = true).");
    }

    int rx = x - regionX;
    int ry = y - regionY;
    if (rx < 0 || ry < 0 || rx >= regionW || ry >= regionH) {
      return (0f, 0f, 0f, 0f);
    }

    var stagingDesc = new Texture2DDescription {
      Width = 1,
      Height = 1,
      MipLevels = 1,
      ArraySize = 1,
      Format = Format.B8G8R8A8_UNorm,
      SampleDescription = new SampleDescription(1, 0),
      Usage = ResourceUsage.Staging,
      BindFlags = BindFlags.None,
      CPUAccessFlags = CpuAccessFlags.Read,
      MiscFlags = ResourceOptionFlags.None
    };

    using ID3D11Texture2D staging = d3dDevice.CreateTexture2D(stagingDesc);
    var srcBox = new Box(rx, ry, 0, rx + 1, ry + 1, 1);
    d3dContext.CopySubresourceRegion(staging, 0, 0, 0, 0, readbackTexture, 0, srcBox);

    MappedSubresource mapped = d3dContext.Map(staging, 0, MapMode.Read, MapFlags.None);
    try {
      byte* bytePtr = (byte*)mapped.DataPointer;
      return (bytePtr[2] / 255f, bytePtr[1] / 255f, bytePtr[0] / 255f, bytePtr[3] / 255f);
    } finally {
      d3dContext.Unmap(staging, 0);
    }
  }
}
