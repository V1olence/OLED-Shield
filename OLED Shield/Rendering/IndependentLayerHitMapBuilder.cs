using System.IO;
using OledShield.Abstractions;
using OledShield.Models;

namespace OledShield.Rendering;

/// <summary>
/// Builds per-layer <see cref="LayerAlphaHitMap"/> descriptors for hover-tracked layers in Independent Layers Mode.
/// </summary>
internal static class IndependentLayerHitMapBuilder {
  public static List<IndependentLayerHoverController.TrackedLayer> BuildTrackedLayers(
      DimmingProfile profile,
      MonitorDescriptor monitor,
      IMaskSource maskSource,
      IProfileRepository profileRepository) {
    var trackedLayers = new List<IndependentLayerHoverController.TrackedLayer>(profile.Layers.Count);

    for (int i = 0; i < profile.Layers.Count; i++) {
      MaskRegionLayer layer = profile.Layers[i];
      if (!layer.IsEnabled || layer.IgnoreHover || string.IsNullOrWhiteSpace(layer.PngFilePath)) {
        continue;
      }

      if (layer.ResolveEffectiveDimming(profile.GlobalDimmingStrength) <= 0.0005) {
        continue;
      }

      string resolvedPath = profileRepository.ResolveLayerMaskPath(profile.Name, layer.PngFilePath);
      if (!File.Exists(resolvedPath)) {
        continue;
      }

      try {
        (float sx, float sy, _) = layer.ComputeScaleForMonitor(monitor.Width, monitor.Height);
        int scaledX = (int)MathF.Round(layer.OffsetX * sx);
        int scaledY = (int)MathF.Round(layer.OffsetY * sy);
        int scaledW = Math.Max(1, (int)MathF.Round((layer.CachedImageWidth > 0 ? layer.CachedImageWidth : 1) * sx * layer.EffectiveScaleX));
        int scaledH = Math.Max(1, (int)MathF.Round((layer.CachedImageHeight > 0 ? layer.CachedImageHeight : 1) * sy * layer.EffectiveScaleY));

        LayerAlphaHitMap hitMap = maskSource.BuildAlphaHitMap(resolvedPath, scaledX, scaledY, scaledW, scaledH);
        trackedLayers.Add(new IndependentLayerHoverController.TrackedLayer(layer.Id, hitMap));
      } catch {
        // Ignore hit-map load error; layer warning already captured by renderer.
      }
    }

    return trackedLayers;
  }
}
