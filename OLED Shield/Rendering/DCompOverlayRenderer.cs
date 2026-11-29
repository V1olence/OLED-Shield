using OledShield.Abstractions;
using OledShield.Models;
using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using AlphaMode = Vortice.DCommon.AlphaMode;

namespace OledShield.Rendering;

/// <summary>
/// Event-driven DirectComposition presenter (<see cref="IOverlayRenderer"/>) coordinating
/// <see cref="DCompDeviceHost"/>, <see cref="DCompBakedSurfacePresenter"/>,
/// <see cref="DCompIndependentLayerPresenter"/>, and <see cref="DCompEditSwapChainPresenter"/>.
/// </summary>
public sealed class DCompOverlayRenderer : IOverlayRenderer {
  private enum VisualTreeMode {
    None,
    BakedSurface,
    IndependentSurfaces,
    EditSwapChain
  }

  private readonly IOverlayBakePipeline _bakePipeline;
  private readonly bool _ownsBakePipeline;
  private readonly DCompDeviceHost _host = new();
  private readonly DCompBakedSurfacePresenter _bakedPresenter = new();
  private readonly DCompIndependentLayerPresenter _independentPresenter = new();
  private readonly DCompEditSwapChainPresenter _editPresenter = new();

  private VisualTreeMode _visualMode = VisualTreeMode.None;
  private nint _hwnd;
  private int _width;
  private int _height;
  private bool _isRootAttached;
  private bool _isCompositionDirty;
  private bool _disposed;
  private ID3D11Texture2D? _selfTestReadbackTexture;

  public DCompOverlayRenderer(IOverlayBakePipeline? bakePipeline = null) {
    if (bakePipeline is null) {
      _bakePipeline = new D2DOverlayBakePipeline();
      _ownsBakePipeline = true;
    } else {
      _bakePipeline = bakePipeline;
      _ownsBakePipeline = false;
    }
  }

  public bool IsInitialized => _host.IsInitialized;
  public bool IsHdrColorSpaceActive => _host.IsHdrColorSpaceActive;
  public bool HasBakedTexture => _bakedPresenter.HasSurface;
  public bool HasIndependentLayers => _independentPresenter.HasLayers;
  public int IndependentLayerCount => _independentPresenter.Count;
  public int LoadedEditLayerBitmapCount => _bakePipeline.LoadedEditLayerBitmapCount;

  internal int CompositionCommitCount { get; private set; }
  internal bool RetainSelfTestReadbackTexture { get; set; }
  internal bool IsEditSwapChainAllocated => _editPresenter.IsAllocated;

  internal long QueryProcessVramBytes() =>
      GpuDiagnosticsHelper.QueryProcessVramBytes(_host.D3DDevice, ActiveRuntimeVramBytesEstimate);

  internal long ActiveRuntimeVramBytesEstimate =>
      _bakedPresenter.VramBytesEstimate +
      _independentPresenter.VramBytesEstimate +
      (_editPresenter.IsAllocated ? (long)_width * _height * 4L * 2L : 0);

  public event EventHandler? DeviceRecreated;

  public void Initialize(nint hwnd, int width, int height) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    if (hwnd == 0) {
      throw new ArgumentException("Overlay HWND cannot be null.", nameof(hwnd));
    }

    _hwnd = hwnd;
    _width = Math.Max(1, width);
    _height = Math.Max(1, height);
    CreateDevicePipeline();
  }

  public void Resize(int width, int height) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    int clampedWidth = Math.Max(1, width);
    int clampedHeight = Math.Max(1, height);

    if (!IsInitialized) {
      return;
    }

    if (clampedWidth == _width && clampedHeight == _height) {
      _host.QueryOutputHdrState();
      return;
    }

    _width = clampedWidth;
    _height = clampedHeight;

    ClearBakedOverlay();
    ClearIndependentLayers();
    ReleaseEditSwapChain();
    _host.QueryOutputHdrState();
  }

  public IReadOnlyList<string> BakeProfileAndUnloadLayers(
      DimmingProfile profile,
      IMaskSource maskSource,
      Func<string, string>? resolveMaskPath = null,
      string? outputBakedPngPath = null) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    ArgumentNullException.ThrowIfNull(profile);
    ArgumentNullException.ThrowIfNull(maskSource);

    var warnings = new List<string>();
    if (!IsInitialized || _host.D2DContext is null || _host.DCompDevice is null) {
      return warnings;
    }

    ClearIndependentLayers(commitImmediately: false);
    ReleaseEditSwapChain(commitImmediately: false);

    try {
      OffscreenBakeResult bakeResult = _bakePipeline.BakeToOffscreenTexture(
          profile, _width, _height, maskSource, resolveMaskPath, outputBakedPngPath, warnings);

      if (DCompDeviceHost.IsDeviceLost(bakeResult.DrawResult)) {
        bakeResult.Texture?.Dispose();
        HandleDeviceLost();
        return warnings;
      }
      bakeResult.DrawResult.CheckError();

      if (!bakeResult.HasContent || bakeResult.Texture is null) {
        ClearBakedOverlay();
        profile.ClearBakedMetadata();
        D2DPngExporter.DeleteFileBestEffort(outputBakedPngPath);
        return warnings;
      }

      ID3D11Texture2D? offscreenTex = bakeResult.Texture;
      PixelRect bounds = bakeResult.CroppedBounds;
      try {
        using (IDXGISurface tempDxgi = offscreenTex.QueryInterface<IDXGISurface>()) {
          var sourceProps = new BitmapProperties1(
              new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
              96f,
              96f,
              BitmapOptions.None);

          using ID2D1Bitmap1 tempSourceBmp = _host.D2DContext.CreateBitmapFromDxgiSurface(tempDxgi, sourceProps);
          _bakedPresenter.UploadBitmap(_host.DCompDevice, _host.D2DContext, tempSourceBmp, bounds.Left, bounds.Top, bounds.Width, bounds.Height);
          _isCompositionDirty = true;
        }

        profile.BakedWidth = _width;
        profile.BakedHeight = _height;
        profile.BakedRegionX = bounds.Left;
        profile.BakedRegionY = bounds.Top;
        profile.BakedRegionWidth = bounds.Width;
        profile.BakedRegionHeight = bounds.Height;

        if (RetainSelfTestReadbackTexture) {
          DCompDeviceHost.DisposeAndNull(ref _selfTestReadbackTexture);
          _selfTestReadbackTexture = offscreenTex;
          offscreenTex = null;
        }
      } finally {
        _host.D2DContext.Target = null;
        offscreenTex?.Dispose();
      }

      AttachBakedVisualTree();
      CommitIfDirty();
    } finally {
      _bakePipeline.ReleaseIntermediateResources();
      TrimGpuResources();
    }

    return warnings;
  }

  public bool TryLoadBakedOverlayFromFile(
      string bakedPngPath,
      IMaskSource maskSource,
      int regionX,
      int regionY,
      int expectedRegionWidth,
      int expectedRegionHeight) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    ArgumentNullException.ThrowIfNull(maskSource);

    if (!IsInitialized || _host.D2DContext is null || _host.DCompDevice is null ||
        string.IsNullOrWhiteSpace(bakedPngPath) || expectedRegionWidth <= 0 || expectedRegionHeight <= 0) {
      return false;
    }

    try {
      using ID2D1Bitmap1? loadedGpuBitmap = maskSource.TryLoadGpuBitmapWithExpectedSize(
          _host.D2DContext, bakedPngPath, expectedRegionWidth, expectedRegionHeight, out _);
      if (loadedGpuBitmap is null) {
        return false;
      }

      ClearIndependentLayers(commitImmediately: false);
      ReleaseEditSwapChain(commitImmediately: false);

      _bakedPresenter.UploadBitmap(_host.DCompDevice, _host.D2DContext, loadedGpuBitmap, regionX, regionY, expectedRegionWidth, expectedRegionHeight);
      _isCompositionDirty = true;

      if (RetainSelfTestReadbackTexture) {
        DCompDeviceHost.DisposeAndNull(ref _selfTestReadbackTexture);
        _selfTestReadbackTexture = GpuDiagnosticsHelper.CreateReadbackTextureFromBitmap(
            _host.D3DDevice, _host.D2DContext, loadedGpuBitmap, expectedRegionWidth, expectedRegionHeight);
      }

      AttachBakedVisualTree();
      CommitIfDirty();

      _bakePipeline.ReleaseIntermediateResources();
      maskSource.TrimCache();
      TrimGpuResources();
      return true;
    } catch {
      _host.D2DContext.Target = null;
      return false;
    }
  }

  public void ClearBakedOverlay() => ClearBakedOverlayCore(commitImmediately: true);

  public IReadOnlyList<string> RenderUnbakedEditPreview(
      DimmingProfile workingProfile,
      IMaskSource maskSource,
      HoverRevealState hoverState,
      Func<string, string>? resolveMaskPath = null) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    ArgumentNullException.ThrowIfNull(workingProfile);
    ArgumentNullException.ThrowIfNull(maskSource);

    var warnings = new List<string>();
    if (!IsInitialized || _host.D3DDevice is null || _host.D2DContext is null) {
      return warnings;
    }

    _editPresenter.EnsureAllocated(_host.D3DDevice, _host.D2DContext, _width, _height);
    if (_editPresenter.TargetBitmap is null) {
      return warnings;
    }

    AttachEditSwapChainVisualTree();
    CommitIfDirty();

    float hoverMultiplier = hoverState.IsActive ? Math.Clamp(hoverState.RevealOpacityMultiplier, 0f, 1f) : 1f;
    Result endHr = _bakePipeline.ComposeEditPreviewOntoTarget(
        _editPresenter.TargetBitmap, workingProfile, _width, _height, maskSource, resolveMaskPath, hoverMultiplier, warnings);

    if (DCompDeviceHost.IsDeviceLost(endHr)) {
      HandleDeviceLost();
      return warnings;
    }
    endHr.CheckError();

    Result presentHr = _editPresenter.Present();
    if (DCompDeviceHost.IsDeviceLost(presentHr)) {
      HandleDeviceLost();
      return warnings;
    }
    presentHr.CheckError();

    return warnings;
  }

  public void UnloadEditWorkspace() {
    _bakePipeline.ReleaseIntermediateResources();
    ReleaseEditSwapChain();
  }

  public void RenderBaked(HoverRevealState hoverState) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    if (!IsInitialized || !_bakedPresenter.HasSurface) {
      return;
    }

    AttachBakedVisualTree();

    float opacity = hoverState.IsActive ? Math.Clamp(hoverState.RevealOpacityMultiplier, 0f, 1f) : 1f;
    if (_bakedPresenter.SetOpacityIfChanged(opacity)) {
      _isCompositionDirty = true;
    }

    CommitIfDirty();
  }

  public IReadOnlyList<string> LoadIndependentLayers(
      DimmingProfile profile,
      IMaskSource maskSource,
      Func<string, string>? resolveMaskPath = null) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    ArgumentNullException.ThrowIfNull(profile);
    ArgumentNullException.ThrowIfNull(maskSource);

    var warnings = new List<string>();
    if (!IsInitialized || _host.D2DContext is null || _host.DCompDevice is null || _host.RootVisual is null) {
      return warnings;
    }

    ClearBakedOverlayCore(commitImmediately: false);
    ClearIndependentLayers(commitImmediately: false);
    _bakePipeline.ReleaseIntermediateResources();
    ReleaseEditSwapChain(commitImmediately: false);

    try {
      bool ok = _independentPresenter.LoadLayers(
          _host.DCompDevice, _host.D2DContext, _bakePipeline,
          profile, _width, _height, maskSource, resolveMaskPath, warnings);

      if (!ok) {
        HandleDeviceLost();
        return warnings;
      }

      _visualMode = VisualTreeMode.None;
      PresentIndependentLayers();
    } finally {
      _bakePipeline.ReleaseIntermediateResources();
      maskSource.TrimCache();
      TrimGpuResources();
    }

    return warnings;
  }

  public void PresentIndependentLayers() {
    ObjectDisposedException.ThrowIf(_disposed, this);
    if (!IsInitialized || _host.RootVisual is null) {
      return;
    }

    if (_visualMode != VisualTreeMode.IndependentSurfaces) {
      _independentPresenter.AttachToRoot(_host.RootVisual);
      _visualMode = VisualTreeMode.IndependentSurfaces;
      _isCompositionDirty = true;
    }

    CommitIfDirty();
  }

  public void ClearIndependentLayers() => ClearIndependentLayers(commitImmediately: true);

  public void SetIndependentLayerOpacity(Guid layerId, float opacity, bool commit = true) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    if (!IsInitialized) {
      return;
    }

    if (_independentPresenter.SetOpacity(layerId, opacity)) {
      _isCompositionDirty = true;
    }

    if (commit) {
      CommitIfDirty();
    }
  }

  public void AnimateIndependentLayerOpacity(Guid layerId, float fromOpacity, float toOpacity, double durationSeconds, bool commit = true) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    if (!IsInitialized || _host.DCompDevice is null) {
      return;
    }

    if (_independentPresenter.AnimateOpacity(_host.DCompDevice, layerId, fromOpacity, toOpacity, durationSeconds)) {
      _isCompositionDirty = true;
    }

    if (commit) {
      CommitIfDirty();
    }
  }

  public void CommitComposition() {
    ObjectDisposedException.ThrowIf(_disposed, this);
    CommitIfDirty();
  }

  public void TrimGpuResources() {
    if (!_disposed) {
      _host.TrimGpuResources();
    }
  }

  public void SetVisible(bool visible) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    if (_host.DCompTarget is null || _host.DCompDevice is null || _host.RootVisual is null) {
      return;
    }

    if (visible && !_isRootAttached) {
      _host.DCompTarget.SetRoot(_host.RootVisual).CheckError();
      _isRootAttached = true;
      _isCompositionDirty = true;
      CommitIfDirty();
    } else if (!visible && _isRootAttached) {
      _host.DCompTarget.SetRoot(null).CheckError();
      _isRootAttached = false;
      _isCompositionDirty = false;
      _host.DCompDevice.Commit().CheckError();
      CompositionCommitCount++;
    }
  }

  internal (float R, float G, float B, float A) ReadBakedPixelForSelfTest(int x, int y) =>
      GpuDiagnosticsHelper.ReadPixel(
          _host.D3DDevice, _host.D3DContext, _selfTestReadbackTexture,
          _bakedPresenter.RegionX, _bakedPresenter.RegionY, _bakedPresenter.RegionWidth, _bakedPresenter.RegionHeight, x, y);

  private void CommitIfDirty() {
    if (!_isCompositionDirty || !_isRootAttached || _host.DCompDevice is null) {
      return;
    }

    _host.DCompDevice.Commit().CheckError();
    _isCompositionDirty = false;
    CompositionCommitCount++;
  }

  private void AttachBakedVisualTree() {
    if (_host.RootVisual is null || _bakedPresenter.Visual is null || _visualMode == VisualTreeMode.BakedSurface) {
      return;
    }

    _host.RootVisual.SetContent(null).CheckError();
    _host.RootVisual.RemoveAllVisuals().CheckError();
    _host.RootVisual.AddVisual(_bakedPresenter.Visual, false, null).CheckError();
    _visualMode = VisualTreeMode.BakedSurface;
    _isCompositionDirty = true;
  }

  private void AttachEditSwapChainVisualTree() {
    if (_host.RootVisual is null || _editPresenter.SwapChain is null || _visualMode == VisualTreeMode.EditSwapChain) {
      return;
    }

    _host.RootVisual.RemoveAllVisuals().CheckError();
    _host.RootVisual.SetContent(_editPresenter.SwapChain).CheckError();
    _visualMode = VisualTreeMode.EditSwapChain;
    _isCompositionDirty = true;
  }

  private void ClearBakedOverlayCore(bool commitImmediately) {
    if (_visualMode == VisualTreeMode.BakedSurface && _host.RootVisual is not null) {
      try {
        _host.RootVisual.RemoveAllVisuals();
        _isCompositionDirty = true;
        if (commitImmediately) {
          CommitIfDirty();
        }
      } catch {
        // Ignore teardown errors
      }
      _visualMode = VisualTreeMode.None;
    }

    _bakedPresenter.Clear();
    DCompDeviceHost.DisposeAndNull(ref _selfTestReadbackTexture);
  }

  private void ClearIndependentLayers(bool commitImmediately) {
    if (_host.RootVisual is not null && _visualMode == VisualTreeMode.IndependentSurfaces) {
      try {
        _host.RootVisual.RemoveAllVisuals();
        _isCompositionDirty = true;
        if (commitImmediately) {
          CommitIfDirty();
        }
      } catch {
        // Ignore teardown errors
      }
      _visualMode = VisualTreeMode.None;
    }

    _independentPresenter.Clear();
  }

  private void ReleaseEditSwapChain(bool commitImmediately = true) {
    if (_visualMode == VisualTreeMode.EditSwapChain && _host.RootVisual is not null) {
      try {
        _host.RootVisual.SetContent(null);
        _isCompositionDirty = true;
        if (commitImmediately) {
          CommitIfDirty();
        }
      } catch {
        // Ignore teardown errors
      }
      _visualMode = VisualTreeMode.None;
    }

    _editPresenter.Release(_host.D2DContext);
  }

  private void CreateDevicePipeline() {
    ReleaseDeviceResources();
    _host.Create(_hwnd);
    _bakePipeline.AttachDevices(_host.D3DDevice!, _host.D2DDevice!, _host.D2DContext!);

    _isRootAttached = false;
    _isCompositionDirty = false;
    _visualMode = VisualTreeMode.None;
  }

  private void HandleDeviceLost() {
    CreateDevicePipeline();
    DeviceRecreated?.Invoke(this, EventArgs.Empty);
  }

  private void ReleaseDeviceResources() {
    if (_host.D2DContext is not null) {
      _host.D2DContext.Target = null;
    }

    _bakePipeline.DetachDevices();

    if (_host.DCompTarget is not null && _host.DCompDevice is not null && _isRootAttached) {
      try {
        _host.DCompTarget.SetRoot(null);
        _host.DCompDevice.Commit();
      } catch {
        // Ignore teardown errors during device loss or window destruction.
      }
    }

    _isRootAttached = false;
    _isCompositionDirty = false;
    _visualMode = VisualTreeMode.None;

    ClearIndependentLayers(commitImmediately: false);
    ClearBakedOverlayCore(commitImmediately: false);
    ReleaseEditSwapChain(commitImmediately: false);
    _host.Release();
  }

  public void Dispose() {
    if (_disposed) {
      return;
    }

    _disposed = true;
    ReleaseDeviceResources();
    if (_ownsBakePipeline) {
      _bakePipeline.Dispose();
    }
  }
}
