using OledShield.Abstractions;
using OledShield.Models;
using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using AlphaMode = Vortice.DCommon.AlphaMode;

namespace OledShield.Rendering;

/// <summary>
/// Dedicated offscreen GPU composition and outward edge-feathering bake pipeline.
/// Coordinates <see cref="D2DLayerBitmapCache"/>, <see cref="D2DLayerEffectRenderer"/>, and <see cref="D2DPngExporter"/>.
/// </summary>
public sealed class D2DOverlayBakePipeline : IOverlayBakePipeline {
  private readonly D2DLayerBitmapCache _layerCache = new();
  private LayerEffectChain? _singleLayerScratchChain;

  private ID3D11Device? _d3dDevice;
  private ID2D1Device? _d2dDevice;
  private ID2D1DeviceContext? _d2dContext;
  private bool _disposed;

  public int LoadedEditLayerBitmapCount => _layerCache.Count;

  public void AttachDevices(ID3D11Device d3dDevice, ID2D1Device d2dDevice, ID2D1DeviceContext d2dContext) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    ReleaseIntermediateResources();
    _d3dDevice = d3dDevice ?? throw new ArgumentNullException(nameof(d3dDevice));
    _d2dDevice = d2dDevice ?? throw new ArgumentNullException(nameof(d2dDevice));
    _d2dContext = d2dContext ?? throw new ArgumentNullException(nameof(d2dContext));
  }

  public void DetachDevices() {
    ReleaseIntermediateResources();
    _d2dContext = null;
    _d2dDevice = null;
    _d3dDevice = null;
  }

  public void InvalidateLayerBitmap(Guid layerId) => _layerCache.Invalidate(layerId);

  public void ReleaseIntermediateResources() {
    if (_d2dContext is not null) {
      _d2dContext.Target = null;
    }

    _singleLayerScratchChain?.Dispose();
    _singleLayerScratchChain = null;
    _layerCache.Clear();
  }

  public OffscreenBakeResult BakeToOffscreenTexture(
      DimmingProfile profile,
      int monitorWidth,
      int monitorHeight,
      IMaskSource maskSource,
      Func<string, string>? resolveMaskPath,
      string? outputBakedPngPath,
      List<string> warnings) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    ArgumentNullException.ThrowIfNull(profile);
    ArgumentNullException.ThrowIfNull(maskSource);

    if (_d3dDevice is null || _d2dDevice is null || _d2dContext is null) {
      return new OffscreenBakeResult(null, PixelRect.Empty, Result.Ok, HasContent: false);
    }

    if (!LayerBoundsCalculator.HasAnyEnabledLayer(profile.Layers)) {
      ReleaseIntermediateResources();
      maskSource.TrimCache();
      return new OffscreenBakeResult(null, PixelRect.Empty, Result.Ok, HasContent: false);
    }

    ID3D11Texture2D? bakedTex = null;
    try {
      _layerCache.Preload(_d2dContext, profile.Layers, maskSource, resolveMaskPath, warnings, verifyDiskTimestamp: true);

      if (!TryComputeUnionBounds(profile, monitorWidth, monitorHeight, out PixelRect unionBounds)) {
        return new OffscreenBakeResult(null, PixelRect.Empty, Result.Ok, HasContent: false);
      }

      var texDesc = new Texture2DDescription {
        Width = (uint)unionBounds.Width,
        Height = (uint)unionBounds.Height,
        MipLevels = 1,
        ArraySize = 1,
        Format = Format.B8G8R8A8_UNorm,
        SampleDescription = new SampleDescription(1, 0),
        Usage = ResourceUsage.Default,
        BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        CPUAccessFlags = CpuAccessFlags.None,
        MiscFlags = ResourceOptionFlags.None
      };

      bakedTex = _d3dDevice.CreateTexture2D(texDesc);
      using IDXGISurface tempDxgi = bakedTex.QueryInterface<IDXGISurface>();
      var targetProps = new BitmapProperties1(
          new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
          96f,
          96f,
          BitmapOptions.Target);

      using ID2D1Bitmap1 tempTargetBmp = _d2dContext.CreateBitmapFromDxgiSurface(tempDxgi, targetProps);
      _d2dContext.Target = tempTargetBmp;
      _d2dContext.BeginDraw();
      _d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));

      ComposeLayersCore(
          profile,
          monitorWidth,
          monitorHeight,
          masterMultiplier: 1f,
          originOffsetX: -unionBounds.Left,
          originOffsetY: -unionBounds.Top);

      Result hr = _d2dContext.EndDraw();
      _d2dContext.Target = null;
      if (hr.Failure) {
        bakedTex.Dispose();
        bakedTex = null;
        return new OffscreenBakeResult(null, PixelRect.Empty, hr, HasContent: false);
      }

      if (!string.IsNullOrWhiteSpace(outputBakedPngPath)) {
        D2DPngExporter.SaveBitmapToPng(_d2dDevice, tempTargetBmp, unionBounds.Width, unionBounds.Height, outputBakedPngPath, warnings);
      }

      ID3D11Texture2D resultTex = bakedTex;
      bakedTex = null;
      return new OffscreenBakeResult(resultTex, unionBounds, Result.Ok, HasContent: true);
    } finally {
      if (_d2dContext is not null) {
        _d2dContext.Target = null;
      }
      bakedTex?.Dispose();
      ReleaseIntermediateResources();
      maskSource.TrimCache();
    }
  }

  public Result ComposeEditPreviewOntoTarget(
      ID2D1Bitmap1 targetBitmap,
      DimmingProfile workingProfile,
      int monitorWidth,
      int monitorHeight,
      IMaskSource maskSource,
      Func<string, string>? resolveMaskPath,
      float masterOpacityMultiplier,
      List<string> warnings) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    if (_d2dContext is null) {
      return Result.Ok;
    }

    _layerCache.PruneStaleEntries(workingProfile.Layers);

    bool hasEnabled = masterOpacityMultiplier > 0.0001f && LayerBoundsCalculator.HasAnyEnabledLayer(workingProfile.Layers);
    if (hasEnabled) {
      _layerCache.Preload(_d2dContext, workingProfile.Layers, maskSource, resolveMaskPath, warnings, verifyDiskTimestamp: false);
    }

    _d2dContext.Target = targetBitmap;
    _d2dContext.BeginDraw();
    _d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));

    if (hasEnabled) {
      ComposeLayersCore(
          workingProfile,
          monitorWidth,
          monitorHeight,
          masterOpacityMultiplier,
          originOffsetX: 0,
          originOffsetY: 0);
    }

    Result endHr = _d2dContext.EndDraw();
    _d2dContext.Target = null;
    return endHr;
  }

  public Result RenderSingleLayerOntoTarget(
      ID2D1Bitmap1 targetBitmap,
      ID2D1Bitmap1 sourceBitmap,
      float scaleX,
      float scaleY,
      float drawOffsetX,
      float drawOffsetY,
      MaskChannelMode channelMode,
      float effectiveDimming,
      int scaledFeatherSizePx,
      float featherStrength) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    if (_d2dContext is null) {
      return Result.Ok;
    }

    _singleLayerScratchChain ??= new LayerEffectChain(_d2dContext);

    _d2dContext.Target = targetBitmap;
    _d2dContext.BeginDraw();
    _d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));

    D2DLayerEffectRenderer.DrawLayer(
        _d2dContext,
        _singleLayerScratchChain,
        sourceBitmap,
        scaleX,
        scaleY,
        drawOffsetX,
        drawOffsetY,
        channelMode,
        effectiveDimming,
        scaledFeatherSizePx,
        featherStrength,
        overwriteLowerLayers: false);

    Result drawHr = _d2dContext.EndDraw();
    _d2dContext.Target = null;
    _singleLayerScratchChain.ClearBitmapBinding();
    return drawHr;
  }

  private bool TryComputeUnionBounds(
      DimmingProfile profile,
      int monitorWidth,
      int monitorHeight,
      out PixelRect unionBounds) {
    PixelRect acc = PixelRect.Empty;
    List<MaskRegionLayer> layers = profile.Layers;

    for (int i = 0; i < layers.Count; i++) {
      MaskRegionLayer layer = layers[i];
      if (!layer.IsEnabled || string.IsNullOrWhiteSpace(layer.PngFilePath)) {
        continue;
      }

      float effDim = (float)layer.ResolveEffectiveDimming(profile.GlobalDimmingStrength);
      if (effDim <= 0.0005f || !_layerCache.TryGet(layer.Id, out D2DLayerBitmapCache.CachedEntry? gpuLayer)) {
        continue;
      }

      LayerBoundsCalculator.ScaledLayerMetrics metrics = LayerBoundsCalculator.ComputeMetrics(
          layer, profile, monitorWidth, monitorHeight, gpuLayer.ImageInfo.Width, gpuLayer.ImageInfo.Height);

      if (!metrics.ClampedSurfaceBounds.IsEmpty) {
        acc = acc.Union(metrics.ClampedSurfaceBounds);
      }
    }

    unionBounds = acc;
    return !acc.IsEmpty;
  }

  private void ComposeLayersCore(
      DimmingProfile profile,
      int monitorWidth,
      int monitorHeight,
      float masterMultiplier,
      int originOffsetX,
      int originOffsetY) {
    if (_d2dContext is null) {
      return;
    }

    List<MaskRegionLayer> layers = profile.Layers;
    bool hasAnyLayerBelow = false;

    for (int i = layers.Count - 1; i >= 0; i--) {
      MaskRegionLayer layer = layers[i];
      if (!layer.IsEnabled || string.IsNullOrWhiteSpace(layer.PngFilePath)) {
        continue;
      }

      float effectiveDimming = (float)layer.ResolveEffectiveDimming(profile.GlobalDimmingStrength) * masterMultiplier;
      if (!hasAnyLayerBelow && effectiveDimming <= 0.0005f) {
        continue;
      }

      if (!_layerCache.TryGet(layer.Id, out D2DLayerBitmapCache.CachedEntry? gpuLayer)) {
        continue;
      }

      layer.CachedImageWidth = gpuLayer.ImageInfo.Width;
      layer.CachedImageHeight = gpuLayer.ImageInfo.Height;

      MaskChannelMode resolvedChannelMode = layer.ChannelMode == MaskChannelMode.Auto
          ? gpuLayer.AutoResolvedChannelMode
          : layer.ChannelMode;

      LayerBoundsCalculator.ScaledLayerMetrics metrics = LayerBoundsCalculator.ComputeMetrics(
          layer, profile, monitorWidth, monitorHeight, gpuLayer.ImageInfo.Width, gpuLayer.ImageInfo.Height);

      D2DLayerEffectRenderer.DrawLayer(
          _d2dContext,
          gpuLayer.Effects,
          gpuLayer.Bitmap,
          metrics.ScaleX,
          metrics.ScaleY,
          metrics.ScaledOffsetX + originOffsetX,
          metrics.ScaledOffsetY + originOffsetY,
          resolvedChannelMode,
          effectiveDimming,
          metrics.ScaledFeatherSizePx,
          metrics.FeatherStrength,
          overwriteLowerLayers: hasAnyLayerBelow);

      if (effectiveDimming > 0.0005f) {
        hasAnyLayerBelow = true;
      }
    }
  }

  public void Dispose() {
    if (_disposed) {
      return;
    }

    _disposed = true;
    DetachDevices();
  }
}
