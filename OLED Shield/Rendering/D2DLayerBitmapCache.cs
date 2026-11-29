using System.Diagnostics.CodeAnalysis;
using System.IO;
using OledShield.Abstractions;
using OledShield.Models;
using Vortice.Direct2D1;

namespace OledShield.Rendering;

/// <summary>
/// Manages cached per-layer GPU <see cref="ID2D1Bitmap1"/> and <see cref="LayerEffectChain"/> instances
/// during Edit Mode and offscreen baking.
/// </summary>
internal sealed class D2DLayerBitmapCache : IDisposable {
  internal sealed class CachedEntry : IDisposable {
    public required string StoredPathKey { get; init; }
    public required string FullPath { get; init; }
    public required DateTime LastWriteUtc { get; init; }
    public required MaskImageInfo ImageInfo { get; init; }
    public required MaskChannelMode AutoResolvedChannelMode { get; init; }
    public required ID2D1Bitmap1 Bitmap { get; init; }
    public required LayerEffectChain Effects { get; init; }

    public void Dispose() {
      Effects.Dispose();
      Bitmap.Dispose();
    }
  }

  private readonly Dictionary<Guid, CachedEntry> _entries = [];

  public int Count => _entries.Count;

  public bool TryGet(Guid layerId, [NotNullWhen(true)] out CachedEntry? entry) =>
      _entries.TryGetValue(layerId, out entry);

  public void Invalidate(Guid layerId) {
    if (_entries.Remove(layerId, out CachedEntry? removed)) {
      removed.Dispose();
    }
  }

  public void Preload(
      ID2D1DeviceContext d2dContext,
      List<MaskRegionLayer> layers,
      IMaskSource maskSource,
      Func<string, string>? resolveMaskPath,
      List<string> warnings,
      bool verifyDiskTimestamp) {
    for (int i = 0; i < layers.Count; i++) {
      MaskRegionLayer layer = layers[i];
      if (!layer.IsEnabled || string.IsNullOrWhiteSpace(layer.PngFilePath)) {
        continue;
      }

      _ = GetOrLoad(d2dContext, layer, maskSource, resolveMaskPath, warnings, verifyDiskTimestamp);
    }
  }

  public void PruneStaleEntries(List<MaskRegionLayer> activeLayers) {
    if (_entries.Count == 0) {
      return;
    }

    Span<Guid> staleIds = _entries.Count <= 64
        ? stackalloc Guid[_entries.Count]
        : new Guid[_entries.Count];
    int staleCount = 0;

    foreach (Guid cachedId in _entries.Keys) {
      bool found = false;
      for (int i = 0; i < activeLayers.Count; i++) {
        if (activeLayers[i].Id == cachedId) {
          found = true;
          break;
        }
      }

      if (!found) {
        staleIds[staleCount++] = cachedId;
      }
    }

    for (int i = 0; i < staleCount; i++) {
      Invalidate(staleIds[i]);
    }
  }

  public void Clear() {
    foreach (CachedEntry entry in _entries.Values) {
      entry.Dispose();
    }
    _entries.Clear();
  }

  private CachedEntry? GetOrLoad(
      ID2D1DeviceContext d2dContext,
      MaskRegionLayer layer,
      IMaskSource maskSource,
      Func<string, string>? resolveMaskPath,
      List<string> warnings,
      bool verifyDiskTimestamp) {
    if (!verifyDiskTimestamp &&
        _entries.TryGetValue(layer.Id, out CachedEntry? hotEntry) &&
        string.Equals(hotEntry.StoredPathKey, layer.PngFilePath, StringComparison.Ordinal)) {
      return hotEntry;
    }

    string resolvedPath = resolveMaskPath is not null
        ? resolveMaskPath(layer.PngFilePath)
        : layer.PngFilePath;

    try {
      string fullPath = Path.GetFullPath(resolvedPath);
      if (!File.Exists(fullPath)) {
        warnings.Add($"Mask file not found: '{fullPath}'.");
        return null;
      }

      DateTime lastWrite = File.GetLastWriteTimeUtc(fullPath);
      if (_entries.TryGetValue(layer.Id, out CachedEntry? existing)) {
        if (string.Equals(existing.FullPath, fullPath, StringComparison.OrdinalIgnoreCase) &&
            existing.LastWriteUtc == lastWrite) {
          return existing;
        }

        existing.Dispose();
        _entries.Remove(layer.Id);
      }

      ID2D1Bitmap1 bitmap = maskSource.LoadGpuBitmap(d2dContext, fullPath, out MaskImageInfo info);
      MaskChannelMode autoMode = layer.ChannelMode == MaskChannelMode.Auto
          ? GpuMaskChannelDetector.DetectAutoChannelMode(d2dContext, bitmap, info.HasAlphaChannel)
          : (info.HasAlphaChannel ? MaskChannelMode.AlphaChannel : MaskChannelMode.LuminanceWhiteDims);

      var created = new CachedEntry {
        StoredPathKey = layer.PngFilePath,
        FullPath = fullPath,
        LastWriteUtc = lastWrite,
        ImageInfo = info,
        AutoResolvedChannelMode = autoMode,
        Bitmap = bitmap,
        Effects = new LayerEffectChain(d2dContext)
      };
      _entries[layer.Id] = created;
      return created;
    } catch (Exception ex) {
      warnings.Add($"Failed to load mask '{layer.Name}': {ex.Message}");
      return null;
    }
  }

  public void Dispose() => Clear();
}
