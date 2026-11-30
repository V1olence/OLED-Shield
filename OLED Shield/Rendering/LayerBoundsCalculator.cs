using OledShield.Models;

namespace OledShield.Rendering;

/// <summary>
/// Single source of truth for per-layer monitor scaling, feather-padding geometry, and enabled-layer queries.
/// Shared across <see cref="D2DOverlayBakePipeline"/>, <see cref="DCompOverlayRenderer"/>, and <see cref="OverlayEngine"/>.
/// </summary>
internal static class LayerBoundsCalculator {
  public readonly record struct ScaledLayerMetrics(
      float ScaleX,
      float ScaleY,
      float UniformScale,
      float ScaledOffsetX,
      float ScaledOffsetY,
      float ScaledWidth,
      float ScaledHeight,
      int ScaledFeatherSizePx,
      float FeatherStrength,
      int FeatherPadPx,
      PixelRect ClampedSurfaceBounds);

  public static bool HasAnyEnabledLayer(List<MaskRegionLayer>? layers) =>
      CountEnabledLayers(layers) > 0;

  public static int CountEnabledLayers(List<MaskRegionLayer>? layers) {
    if (layers is null) {
      return 0;
    }

    int count = 0;
    for (int i = 0; i < layers.Count; i++) {
      MaskRegionLayer layer = layers[i];
      if (layer.IsEnabled && !string.IsNullOrWhiteSpace(layer.PngFilePath)) {
        count++;
      }
    }
    return count;
  }

  public static ScaledLayerMetrics ComputeMetrics(
      MaskRegionLayer layer,
      DimmingProfile profile,
      int monitorWidth,
      int monitorHeight,
      int imageWidth,
      int imageHeight) {
    (float monScaleX, float monScaleY, float uniformScale) = layer.ComputeScaleForMonitor(monitorWidth, monitorHeight);
    float scaleX = monScaleX * layer.EffectiveScaleX;
    float scaleY = monScaleY * layer.EffectiveScaleY;
    float scaledOffsetX = layer.OffsetX * monScaleX;
    float scaledOffsetY = layer.OffsetY * monScaleY;
    float scaledW = imageWidth * scaleX;
    float scaledH = imageHeight * scaleY;

    int baseFeatherSizePx = layer.ResolveEffectiveFeatherSize(profile.GlobalFeatherSizePx);
    int scaledFeatherSizePx = (int)MathF.Round(baseFeatherSizePx * uniformScale);
    float featherStrength = (float)layer.ResolveEffectiveFeatherStrength(profile.GlobalFeatherStrength);
    int pad = (scaledFeatherSizePx > 0 && featherStrength > 0.005f)
        ? (int)MathF.Ceiling(scaledFeatherSizePx * 2.5f) + 4
        : 0;

    PixelRect clampedBounds = new PixelRect(
        (int)MathF.Floor(scaledOffsetX) - pad,
        (int)MathF.Floor(scaledOffsetY) - pad,
        (int)MathF.Ceiling(scaledOffsetX + scaledW) + pad,
        (int)MathF.Ceiling(scaledOffsetY + scaledH) + pad).Clamp(monitorWidth, monitorHeight);

    return new ScaledLayerMetrics(
        scaleX,
        scaleY,
        uniformScale,
        scaledOffsetX,
        scaledOffsetY,
        scaledW,
        scaledH,
        scaledFeatherSizePx,
        featherStrength,
        pad,
        clampedBounds);
  }
}
