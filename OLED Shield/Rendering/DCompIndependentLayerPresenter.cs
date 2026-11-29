using System.IO;
using OledShield.Abstractions;
using OledShield.Models;
using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using AlphaMode = Vortice.DXGI.AlphaMode;

namespace OledShield.Rendering;

/// <summary>
/// Manages per-layer DirectComposition surfaces, visuals, and hardware cubic opacity animations
/// for Independent Layers Mode.
/// </summary>
internal sealed class DCompIndependentLayerPresenter : IDisposable {
  private sealed class VisualNode : IDisposable {
    public required Guid LayerId { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required IDCompositionSurface Surface { get; init; }
    public required IDCompositionVisual Visual { get; init; }
    public required IDCompositionEffectGroup EffectGroup { get; init; }
    public float LastStaticOpacity { get; set; } = 1.0f;
    public bool HasActiveAnimation { get; set; }

    public void Dispose() {
      try {
        Visual.SetEffect(null);
        Visual.SetContent(null);
      } catch {
        // Best effort during teardown or device reset
      }
      EffectGroup.Dispose();
      Visual.Dispose();
      Surface.Dispose();
    }
  }

  private readonly List<VisualNode> _nodes = [];
  private readonly Dictionary<Guid, VisualNode> _byId = [];

  public bool HasLayers => _nodes.Count > 0;
  public int Count => _nodes.Count;

  public long VramBytesEstimate {
    get {
      long bytes = 0;
      for (int i = 0; i < _nodes.Count; i++) {
        bytes += (long)_nodes[i].Width * _nodes[i].Height * 4L;
      }
      return bytes;
    }
  }

  public bool LoadLayers(
      IDCompositionDevice dCompDevice,
      ID2D1DeviceContext d2dContext,
      IOverlayBakePipeline bakePipeline,
      DimmingProfile profile,
      int monitorWidth,
      int monitorHeight,
      IMaskSource maskSource,
      Func<string, string>? resolveMaskPath,
      List<string> warnings) {
    Clear();

    List<MaskRegionLayer> allLayers = profile.Layers;
    if (!LayerBoundsCalculator.HasAnyEnabledLayer(allLayers)) {
      return true;
    }

    for (int i = allLayers.Count - 1; i >= 0; i--) {
      MaskRegionLayer layer = allLayers[i];
      if (!layer.IsEnabled || string.IsNullOrWhiteSpace(layer.PngFilePath)) {
        continue;
      }

      float effectiveDimming = (float)layer.ResolveEffectiveDimming(profile.GlobalDimmingStrength);
      if (effectiveDimming <= 0.0005f) {
        continue;
      }

      string resolvedPath = resolveMaskPath is not null ? resolveMaskPath(layer.PngFilePath) : layer.PngFilePath;
      if (!File.Exists(resolvedPath)) {
        warnings.Add($"Layer '{layer.Name}' mask missing: {layer.PngFilePath}");
        continue;
      }

      try {
        using ID2D1Bitmap1 gpuBmp = maskSource.LoadGpuBitmap(d2dContext, resolvedPath, out MaskImageInfo imageInfo);
        layer.CachedImageWidth = imageInfo.Width;
        layer.CachedImageHeight = imageInfo.Height;

        LayerBoundsCalculator.ScaledLayerMetrics metrics = LayerBoundsCalculator.ComputeMetrics(
            layer, profile, monitorWidth, monitorHeight, imageInfo.Width, imageInfo.Height);
        PixelRect surfBounds = metrics.ClampedSurfaceBounds;
        if (surfBounds.IsEmpty) {
          continue;
        }

        dCompDevice.CreateSurface(
            (uint)surfBounds.Width,
            (uint)surfBounds.Height,
            Format.B8G8R8A8_UNorm,
            AlphaMode.Premultiplied,
            out IDCompositionSurface surface).CheckError();

        bool begun = false;
        IDCompositionVisual? visual = null;
        IDCompositionEffectGroup? effectGroup = null;
        try {
          using IDXGISurface dxgiSurface = surface.BeginDraw<IDXGISurface>(null, out Int2 updateOffset);
          begun = true;

          var targetProps = new BitmapProperties1(
              new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
              96f,
              96f,
              BitmapOptions.Target | BitmapOptions.CannotDraw);

          using ID2D1Bitmap1 surfTargetBmp = d2dContext.CreateBitmapFromDxgiSurface(dxgiSurface, targetProps);
          Result drawHr = bakePipeline.RenderSingleLayerOntoTarget(
              surfTargetBmp,
              gpuBmp,
              metrics.ScaleX,
              metrics.ScaleY,
              metrics.ScaledOffsetX - surfBounds.Left + updateOffset.X,
              metrics.ScaledOffsetY - surfBounds.Top + updateOffset.Y,
              MaskChannelMode.AlphaChannel,
              effectiveDimming,
              metrics.ScaledFeatherSizePx,
              metrics.FeatherStrength);

          if (DCompDeviceHost.IsDeviceLost(drawHr)) {
            surface.EndDraw();
            begun = false;
            surface.Dispose();
            return false;
          }
          drawHr.CheckError();

          surface.EndDraw().CheckError();
          begun = false;

          dCompDevice.CreateVisual(out visual).CheckError();
          dCompDevice.CreateEffectGroup(out effectGroup).CheckError();

          visual.SetOffsetX(surfBounds.Left).CheckError();
          visual.SetOffsetY(surfBounds.Top).CheckError();
          visual.SetContent(surface).CheckError();
          effectGroup.SetOpacity(1.0f).CheckError();
          visual.SetEffect(effectGroup).CheckError();

          var node = new VisualNode {
            LayerId = layer.Id,
            Width = surfBounds.Width,
            Height = surfBounds.Height,
            Surface = surface,
            Visual = visual,
            EffectGroup = effectGroup
          };
          _nodes.Add(node);
          _byId[layer.Id] = node;
        } catch {
          d2dContext.Target = null;
          if (begun) {
            try { surface.EndDraw(); } catch { /* Best effort */ }
          }
          effectGroup?.Dispose();
          visual?.Dispose();
          surface.Dispose();
          throw;
        }
      } catch (Exception ex) {
        warnings.Add($"Layer '{layer.Name}' failed to load: {ex.Message}");
      }
    }

    return true;
  }

  public void AttachToRoot(IDCompositionVisual rootVisual) {
    rootVisual.SetContent(null).CheckError();
    rootVisual.RemoveAllVisuals().CheckError();
    for (int i = 0; i < _nodes.Count; i++) {
      rootVisual.AddVisual(_nodes[i].Visual, false, null).CheckError();
    }
  }

  public bool SetOpacity(Guid layerId, float opacity) {
    if (!_byId.TryGetValue(layerId, out VisualNode? node)) {
      return false;
    }

    float clamped = Math.Clamp(opacity, 0f, 1f);
    if (!node.HasActiveAnimation && MathF.Abs(clamped - node.LastStaticOpacity) <= 0.0005f) {
      return false;
    }

    node.EffectGroup.SetOpacity(clamped).CheckError();
    node.LastStaticOpacity = clamped;
    node.HasActiveAnimation = false;
    return true;
  }

  public bool AnimateOpacity(IDCompositionDevice dCompDevice, Guid layerId, float fromOpacity, float toOpacity, double durationSeconds) {
    if (!_byId.TryGetValue(layerId, out VisualNode? node)) {
      return false;
    }

    float clampedFrom = Math.Clamp(fromOpacity, 0f, 1f);
    float clampedTo = Math.Clamp(toOpacity, 0f, 1f);

    if (durationSeconds <= 0.005 || MathF.Abs(clampedTo - clampedFrom) < 0.001f) {
      if (!node.HasActiveAnimation && MathF.Abs(clampedTo - node.LastStaticOpacity) <= 0.0005f) {
        return false;
      }

      node.EffectGroup.SetOpacity(clampedTo).CheckError();
      node.LastStaticOpacity = clampedTo;
      node.HasActiveAnimation = false;
      return true;
    }

    double d = durationSeconds;
    float delta = clampedTo - clampedFrom;
    float c2 = (float)(3.0 * delta / (d * d));
    float c3 = (float)(-2.0 * delta / (d * d * d));

    dCompDevice.CreateAnimation(out IDCompositionAnimation anim).CheckError();
    using (anim) {
      anim.AddCubic(0.0, clampedFrom, 0f, c2, c3).CheckError();
      anim.End(d, clampedTo).CheckError();
      node.EffectGroup.SetOpacity(anim).CheckError();
    }

    node.LastStaticOpacity = clampedTo;
    node.HasActiveAnimation = true;
    return true;
  }

  public void Clear() {
    for (int i = 0; i < _nodes.Count; i++) {
      _nodes[i].Dispose();
    }
    _nodes.Clear();
    _byId.Clear();
  }

  public void Dispose() => Clear();
}
