using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using AlphaMode = Vortice.DXGI.AlphaMode;
using InterpolationMode = Vortice.Direct2D1.InterpolationMode;

namespace OledShield.Rendering;

/// <summary>
/// Manages the single compact DirectComposition surface, visual, and opacity effect group for Baked Runtime mode.
/// </summary>
internal sealed class DCompBakedSurfacePresenter : IDisposable {
  private IDCompositionSurface? _surface;
  private IDCompositionVisual? _visual;
  private IDCompositionEffectGroup? _effectGroup;
  private float _lastCommittedOpacity = 1.0f;

  public bool HasSurface => _surface is not null;
  public IDCompositionVisual? Visual => _visual;
  public int RegionX { get; private set; }
  public int RegionY { get; private set; }
  public int RegionWidth { get; private set; }
  public int RegionHeight { get; private set; }
  public long VramBytesEstimate => _surface is not null ? (long)RegionWidth * RegionHeight * 4L : 0;

  public void UploadBitmap(
      IDCompositionDevice dCompDevice,
      ID2D1DeviceContext d2dContext,
      ID2D1Bitmap1 sourceBitmap,
      int regionX,
      int regionY,
      int regionW,
      int regionH) {
    dCompDevice.CreateSurface(
        (uint)regionW,
        (uint)regionH,
        Format.B8G8R8A8_UNorm,
        AlphaMode.Premultiplied,
        out IDCompositionSurface surface).CheckError();

    bool begun = false;
    try {
      using IDXGISurface dxgiSurface = surface.BeginDraw<IDXGISurface>(null, out Int2 updateOffset);
      begun = true;

      var targetProps = new BitmapProperties1(
          new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
          96f,
          96f,
          BitmapOptions.Target | BitmapOptions.CannotDraw);

      using ID2D1Bitmap1 surfTarget = d2dContext.CreateBitmapFromDxgiSurface(dxgiSurface, targetProps);
      d2dContext.Target = surfTarget;
      d2dContext.BeginDraw();
      d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));

      var destRect = new Rect(updateOffset.X, updateOffset.Y, regionW, regionH);
      d2dContext.DrawBitmap(sourceBitmap, destRect, 1f, InterpolationMode.NearestNeighbor, null, null);

      Result hr = d2dContext.EndDraw();
      d2dContext.Target = null;
      hr.CheckError();

      surface.EndDraw().CheckError();
      begun = false;

      if (_visual is null || _effectGroup is null) {
        DCompDeviceHost.DisposeAndNull(ref _effectGroup);
        DCompDeviceHost.DisposeAndNull(ref _visual);

        dCompDevice.CreateVisual(out IDCompositionVisual visual).CheckError();
        dCompDevice.CreateEffectGroup(out IDCompositionEffectGroup effectGroup).CheckError();
        effectGroup.SetOpacity(1.0f).CheckError();
        visual.SetEffect(effectGroup).CheckError();

        _visual = visual;
        _effectGroup = effectGroup;
        _lastCommittedOpacity = 1.0f;
      } else if (MathF.Abs(_lastCommittedOpacity - 1.0f) > 0.0005f) {
        _effectGroup.SetOpacity(1.0f).CheckError();
        _lastCommittedOpacity = 1.0f;
      }

      _visual.SetOffsetX(regionX).CheckError();
      _visual.SetOffsetY(regionY).CheckError();
      _visual.SetContent(surface).CheckError();

      IDCompositionSurface? oldSurface = _surface;
      _surface = surface;
      oldSurface?.Dispose();

      RegionX = regionX;
      RegionY = regionY;
      RegionWidth = regionW;
      RegionHeight = regionH;
    } catch {
      d2dContext.Target = null;
      if (begun) {
        try { surface.EndDraw(); } catch { /* Best effort */ }
      }
      surface.Dispose();
      throw;
    }
  }

  public bool SetOpacityIfChanged(float opacity) {
    if (_surface is null || _effectGroup is null) {
      return false;
    }

    float clamped = Math.Clamp(opacity, 0f, 1f);
    if (MathF.Abs(clamped - _lastCommittedOpacity) <= 0.0005f) {
      return false;
    }

    _effectGroup.SetOpacity(clamped).CheckError();
    _lastCommittedOpacity = clamped;
    return true;
  }

  public void Clear() {
    if (_visual is not null) {
      try {
        _visual.SetEffect(null);
        _visual.SetContent(null);
      } catch {
        // Ignore teardown errors
      }
    }

    DCompDeviceHost.DisposeAndNull(ref _effectGroup);
    DCompDeviceHost.DisposeAndNull(ref _visual);
    DCompDeviceHost.DisposeAndNull(ref _surface);
    _lastCommittedOpacity = 1.0f;
    RegionX = 0;
    RegionY = 0;
    RegionWidth = 0;
    RegionHeight = 0;
  }

  public void Dispose() => Clear();
}
