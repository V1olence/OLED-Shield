using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OledShield.UI.Preview;

internal readonly record struct FeatheredProxyEntry(
    BitmapSource Bitmap,
    double OffsetMonitorX,
    double OffsetMonitorY,
    double WidthMonitor,
    double HeightMonitor,
    bool HasVisiblePixels);

/// <summary>
/// Manages preview background bitmaps, downscaled layer thumbnails, feathered proxy bitmaps,
/// frozen <see cref="ImageBrush"/> instances, and instance-owned exact-size scratch buffers
/// (DEC-028: zero ArrayPool retention, deterministic release on <see cref="Dispose"/>).
/// </summary>
internal sealed class PreviewAssetCache : IDisposable {
  private readonly record struct FeatheredProxyKey(
      string Path,
      DateTime LastWriteUtc,
      int ScaledWidth,
      int ScaledHeight,
      int FeatherSizePx,
      int FeatherStrengthBucket);

  private readonly record struct LayerBrushKey(
      BitmapSource Bitmap,
      byte OpacityByte);

  private readonly Dictionary<string, (DateTime LastWriteUtc, BitmapSource Bitmap)> _proxyThumbnailCache =
      new(StringComparer.OrdinalIgnoreCase);
  private readonly Dictionary<FeatheredProxyKey, FeatheredProxyEntry> _featheredProxyCache = new();
  private readonly Dictionary<LayerBrushKey, ImageBrush> _layerBrushCache = new();

  private string? _loadedBackgroundPath;
  private DateTime _loadedBackgroundWriteUtc;
  private BitmapSource? _loadedBackgroundBitmap;

  // Instance-owned reusable feathering scratch buffers: zero per-scrub LOH churn while editing,
  // and 100% deterministically released to GC on Dispose() (unlike static ArrayPool<T>.Shared).
  private byte[]? _scratchSrcBytes;
  private byte[]? _scratchOutBytes;
  private float[]? _scratchCoreAlpha;
  private float[]? _scratchDilated;
  private float[]? _scratchTemp;
  private float[]? _scratchBlurAlt;

  public bool HasLoadedBackgroundInMemory => _loadedBackgroundBitmap is not null;

  public bool SyncBackground(string? rawPath, Func<string, string>? pathResolver) {
    if (string.IsNullOrWhiteSpace(rawPath)) {
      bool changed = _loadedBackgroundBitmap is not null || _loadedBackgroundPath is not null;
      ClearBackground();
      return changed;
    }

    try {
      string resolvedBg = pathResolver?.Invoke(rawPath) ?? rawPath;
      string fullPath = Path.GetFullPath(resolvedBg);
      if (!File.Exists(fullPath)) {
        ClearBackground();
        return false;
      }

      DateTime writeUtc = File.GetLastWriteTimeUtc(fullPath);
      if (_loadedBackgroundBitmap is not null &&
          string.Equals(_loadedBackgroundPath, fullPath, StringComparison.OrdinalIgnoreCase) &&
          _loadedBackgroundWriteUtc == writeUtc) {
        return false;
      }

      BitmapSource bmp = LoadFrozenBitmap(fullPath, decodePixelWidth: null, decodePixelHeight: null, convertToPbgra32: false);
      _loadedBackgroundPath = fullPath;
      _loadedBackgroundWriteUtc = writeUtc;
      _loadedBackgroundBitmap = bmp;
      return true;
    } catch {
      ClearBackground();
      return false;
    }
  }

  public BitmapSource? ResolveBackground(string? rawPath, Func<string, string>? pathResolver) {
    if (string.IsNullOrWhiteSpace(rawPath)) {
      ClearBackground();
      return null;
    }

    if (_loadedBackgroundBitmap is not null) {
      return _loadedBackgroundBitmap;
    }

    SyncBackground(rawPath, pathResolver);
    return _loadedBackgroundBitmap;
  }

  public void InvalidateStaleProxies(IEnumerable<LayerItemViewModel> layers, Func<string, string>? pathResolver) {
    if (_proxyThumbnailCache.Count == 0) {
      return;
    }

    foreach (LayerItemViewModel layer in layers) {
      if (string.IsNullOrWhiteSpace(layer.PngFilePath)) {
        continue;
      }

      try {
        string raw = pathResolver?.Invoke(layer.PngFilePath) ?? layer.PngFilePath;
        string fullPath = Path.GetFullPath(raw);
        if (_proxyThumbnailCache.TryGetValue(fullPath, out (DateTime LastWriteUtc, BitmapSource Bitmap) entry)) {
          if (!File.Exists(fullPath) || File.GetLastWriteTimeUtc(fullPath) != entry.LastWriteUtc) {
            RemoveProxyEntriesForPath(fullPath);
          }
        }
      } catch {
        // Ignore invalid paths during stale check.
      }
    }
  }

  public (int Width, int Height, BitmapSource? Thumbnail, string? ResolvedPath, DateTime LastWriteUtc) ResolveLayerProxy(
      LayerItemViewModel layer,
      Func<string, string>? pathResolver,
      bool verifyTimestamp = false) {
    int scaledW = layer.ScaledImageWidth;
    int scaledH = layer.ScaledImageHeight;

    if (string.IsNullOrWhiteSpace(layer.PngFilePath)) {
      return (scaledW, scaledH, null, null, default);
    }

    try {
      string raw = pathResolver?.Invoke(layer.PngFilePath) ?? layer.PngFilePath;
      string fullPath = Path.GetFullPath(raw);

      if (_proxyThumbnailCache.TryGetValue(fullPath, out (DateTime LastWriteUtc, BitmapSource Bitmap) fastHit)) {
        if (!verifyTimestamp || (File.Exists(fullPath) && File.GetLastWriteTimeUtc(fullPath) == fastHit.LastWriteUtc)) {
          return (scaledW, scaledH, fastHit.Bitmap, fullPath, fastHit.LastWriteUtc);
        }

        RemoveProxyEntriesForPath(fullPath);
      }

      if (!File.Exists(fullPath)) {
        return (scaledW, scaledH, null, null, default);
      }

      DateTime lastWriteUtc = File.GetLastWriteTimeUtc(fullPath);
      (int? decodeW, int? decodeH) = ResolveProxyDecodeBounds(fullPath, layer.ImageWidth, layer.ImageHeight);
      BitmapSource bmp = LoadFrozenBitmap(fullPath, decodeW, decodeH, convertToPbgra32: true);

      _proxyThumbnailCache[fullPath] = (lastWriteUtc, bmp);
      return (scaledW, scaledH, bmp, fullPath, lastWriteUtc);
    } catch {
      return (scaledW, scaledH, null, null, default);
    }
  }

  public unsafe FeatheredProxyEntry ResolveFeatheredMaskProxy(
      string resolvedPath,
      DateTime lastWriteUtc,
      BitmapSource sourceThumb,
      int scaledW,
      int scaledH,
      int featherSizePx,
      double featherStrength) {
    int strengthBucket = Math.Clamp((int)Math.Round(featherStrength * 100.0), 0, 100);
    int effectiveSize = strengthBucket <= 0 ? 0 : Math.Max(0, featherSizePx);
    var key = new FeatheredProxyKey(resolvedPath, lastWriteUtc, scaledW, scaledH, effectiveSize, strengthBucket);

    if (_featheredProxyCache.TryGetValue(key, out FeatheredProxyEntry cached)) {
      return cached;
    }

    if (_featheredProxyCache.Count > 24) {
      _featheredProxyCache.Clear();
      _layerBrushCache.Clear();
    }

    BitmapSource pbgra = sourceThumb.Format == PixelFormats.Pbgra32
        ? sourceThumb
        : new FormatConvertedBitmap(sourceThumb, PixelFormats.Pbgra32, null, 0);

    int srcW = Math.Max(1, pbgra.PixelWidth);
    int srcH = Math.Max(1, pbgra.PixelHeight);
    int srcStride = srcW * 4;
    int srcByteLen = srcStride * srcH;

    double proxyScaleX = srcW / (double)Math.Max(1, scaledW);
    double proxyScaleY = srcH / (double)Math.Max(1, scaledH);
    double uniformProxyScale = Math.Min(proxyScaleX, proxyScaleY);
    double spreadProxyPx = effectiveSize * uniformProxyScale;

    bool useFeather = spreadProxyPx >= 0.4 && featherStrength > 0.005;
    int padPx = useFeather
        ? Math.Clamp((int)Math.Ceiling(spreadProxyPx * 2.2) + 2, 1, 96)
        : 0;

    int dstW = srcW + (padPx * 2);
    int dstH = srcH + (padPx * 2);
    int pixelCount = dstW * dstH;
    int dstStride = dstW * 4;
    int dstByteLen = dstStride * dstH;

    byte[] srcBytes = EnsureScratchBuffer(ref _scratchSrcBytes, srcByteLen);
    float[] coreAlpha = EnsureScratchBuffer(ref _scratchCoreAlpha, pixelCount);
    byte[] outBytes = EnsureScratchBuffer(ref _scratchOutBytes, dstByteLen);

    fixed (byte* pSrc = srcBytes) {
      pbgra.CopyPixels(Int32Rect.Empty, (nint)pSrc, srcByteLen, srcStride);
    }

    coreAlpha.AsSpan(0, pixelCount).Clear();
    outBytes.AsSpan(0, dstByteLen).Clear();

    for (int y = 0; y < srcH; y++) {
      int srcRow = y * srcStride;
      int dstRow = ((y + padPx) * dstW) + padPx;
      for (int x = 0; x < srcW; x++) {
        coreAlpha[dstRow + x] = srcBytes[srcRow + (x * 4) + 3] / 255.0f;
      }
    }

    if (!useFeather) {
      for (int i = 0; i < pixelCount; i++) {
        outBytes[(i * 4) + 3] = (byte)Math.Clamp((int)Math.Round(coreAlpha[i] * 255.0f), 0, 255);
      }
    } else {
      // Mirror D2DLayerEffectRenderer.DrawLayer:
      // Dilate -> GaussianBlur -> GammaTransfer -> SourceOver(core) directly on the mask's alpha silhouette.
      int dilateRadius = Math.Clamp((int)Math.Round(spreadProxyPx * (0.12 + (0.30 * featherStrength))), 1, 24);
      float[] dilated = EnsureScratchBuffer(ref _scratchDilated, pixelCount);
      float[] scratch = EnsureScratchBuffer(ref _scratchTemp, pixelCount);
      float[] blurAlt = EnsureScratchBuffer(ref _scratchBlurAlt, pixelCount);

      PreviewAlphaFeatherer.ApplySeparableDilate(coreAlpha, scratch, dilated, dstW, dstH, dilateRadius);

      double sigma = Math.Max(0.6, spreadProxyPx / 2.5);
      float[] blurred = PreviewAlphaFeatherer.ApplyGaussianApproxBlur(dilated, scratch, blurAlt, dstW, dstH, sigma);

      double alphaAmplitude = 0.20 + (1.40 * featherStrength);
      double alphaExponent = Math.Clamp(1.85 - (1.30 * featherStrength), 0.35, 2.20);

      for (int i = 0; i < pixelCount; i++) {
        float c = coreAlpha[i];
        double b = blurred[i];
        double featherA = b > 0.0001
            ? Math.Clamp(alphaAmplitude * Math.Pow(b, alphaExponent), 0.0, 1.0)
            : 0.0;
        double combined = Math.Clamp(c + (featherA * (1.0 - c)), 0.0, 1.0);
        outBytes[(i * 4) + 3] = (byte)Math.Clamp((int)Math.Round(combined * 255.0), 0, 255);
      }
    }

    int minX = dstW;
    int minY = dstH;
    int maxX = -1;
    int maxY = -1;
    for (int y = 0; y < dstH; y++) {
      int rowBase = y * dstStride;
      for (int x = 0; x < dstW; x++) {
        if (outBytes[rowBase + (x * 4) + 3] != 0) {
          if (x < minX) minX = x;
          if (x > maxX) maxX = x;
          if (y < minY) minY = y;
          if (y > maxY) maxY = y;
        }
      }
    }

    double invScaleX = 1.0 / Math.Max(0.0001, proxyScaleX);
    double invScaleY = 1.0 / Math.Max(0.0001, proxyScaleY);

    BitmapSource resultBmp;
    if (maxX < minX || maxY < minY) {
      byte[] emptyPixel = new byte[4];
      resultBmp = BitmapSource.Create(1, 1, 96.0, 96.0, PixelFormats.Pbgra32, null, emptyPixel, 4);
      resultBmp.Freeze();
      var emptyEntry = new FeatheredProxyEntry(resultBmp, 0, 0, 0, 0, HasVisiblePixels: false);
      _featheredProxyCache[key] = emptyEntry;
      return emptyEntry;
    }

    int cropW = (maxX - minX) + 1;
    int cropH = (maxY - minY) + 1;
    bool useCrop = (long)cropW * cropH < ((long)dstW * dstH * 9) / 10;

    if (useCrop) {
      int cropStride = cropW * 4;
      int cropByteLen = cropStride * cropH;
      // Compact rows in-place inside outBytes (dstOff <= srcOff always holds) to avoid LOH allocation.
      for (int y = 0; y < cropH; y++) {
        int srcOff = ((minY + y) * dstStride) + (minX * 4);
        int dstOff = y * cropStride;
        if (srcOff != dstOff) {
          Buffer.BlockCopy(outBytes, srcOff, outBytes, dstOff, cropStride);
        }
      }

      fixed (byte* pOut = outBytes) {
        resultBmp = BitmapSource.Create(
            cropW,
            cropH,
            96.0,
            96.0,
            PixelFormats.Pbgra32,
            null,
            (nint)pOut,
            cropByteLen,
            cropStride);
      }
      resultBmp.Freeze();

      double offsetMonX = (minX - padPx) * invScaleX;
      double offsetMonY = (minY - padPx) * invScaleY;
      double widthMon = cropW * invScaleX;
      double heightMon = cropH * invScaleY;
      var croppedEntry = new FeatheredProxyEntry(resultBmp, offsetMonX, offsetMonY, widthMon, heightMon, HasVisiblePixels: true);
      _featheredProxyCache[key] = croppedEntry;
      return croppedEntry;
    }

    fixed (byte* pOut = outBytes) {
      resultBmp = BitmapSource.Create(
          dstW,
          dstH,
          96.0,
          96.0,
          PixelFormats.Pbgra32,
          null,
          (nint)pOut,
          dstByteLen,
          dstStride);
    }
    resultBmp.Freeze();

    double padMonitorX = padPx > 0 ? padPx * invScaleX : 0.0;
    double padMonitorY = padPx > 0 ? padPx * invScaleY : 0.0;
    var entry = new FeatheredProxyEntry(
        resultBmp,
        -padMonitorX,
        -padMonitorY,
        dstW * invScaleX,
        dstH * invScaleY,
        HasVisiblePixels: true);
    _featheredProxyCache[key] = entry;
    return entry;
  }

  public ImageBrush GetCachedLayerBrush(BitmapSource bitmap, double opacity) {
    byte opacityByte = (byte)Math.Clamp((int)Math.Round(opacity * 255.0), 0, 255);
    var key = new LayerBrushKey(bitmap, opacityByte);
    if (_layerBrushCache.TryGetValue(key, out ImageBrush? cached)) {
      return cached;
    }

    if (_layerBrushCache.Count > 48) {
      _layerBrushCache.Clear();
    }

    var brush = new ImageBrush(bitmap) {
      Opacity = opacityByte / 255.0,
      Stretch = Stretch.Fill
    };
    RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.LowQuality);
    brush.Freeze();
    _layerBrushCache[key] = brush;
    return brush;
  }

  public void Dispose() {
    ClearBackground();
    _proxyThumbnailCache.Clear();
    _featheredProxyCache.Clear();
    _layerBrushCache.Clear();
    _scratchSrcBytes = null;
    _scratchOutBytes = null;
    _scratchCoreAlpha = null;
    _scratchDilated = null;
    _scratchTemp = null;
    _scratchBlurAlt = null;
  }

  private void ClearBackground() {
    _loadedBackgroundBitmap = null;
    _loadedBackgroundPath = null;
    _loadedBackgroundWriteUtc = default;
  }

  private void RemoveProxyEntriesForPath(string fullPath) {
    _proxyThumbnailCache.Remove(fullPath);

    List<FeatheredProxyKey>? staleFeatherKeys = null;
    foreach (FeatheredProxyKey key in _featheredProxyCache.Keys) {
      if (string.Equals(key.Path, fullPath, StringComparison.OrdinalIgnoreCase)) {
        staleFeatherKeys ??= [];
        staleFeatherKeys.Add(key);
      }
    }

    if (staleFeatherKeys is not null) {
      foreach (FeatheredProxyKey key in staleFeatherKeys) {
        if (_featheredProxyCache.Remove(key, out FeatheredProxyEntry removed)) {
          RemoveBrushEntriesForBitmap(removed.Bitmap);
        }
      }
    }
  }

  private void RemoveBrushEntriesForBitmap(BitmapSource bitmap) {
    List<LayerBrushKey>? staleBrushKeys = null;
    foreach (LayerBrushKey key in _layerBrushCache.Keys) {
      if (ReferenceEquals(key.Bitmap, bitmap)) {
        staleBrushKeys ??= [];
        staleBrushKeys.Add(key);
      }
    }

    if (staleBrushKeys is not null) {
      foreach (LayerBrushKey key in staleBrushKeys) {
        _layerBrushCache.Remove(key);
      }
    }
  }

  private static (int? DecodePixelWidth, int? DecodePixelHeight) ResolveProxyDecodeBounds(
      string fullPath,
      int knownWidth,
      int knownHeight) {
    int w = knownWidth;
    int h = knownHeight;

    if (w <= 0 || h <= 0) {
      using var headerStream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      BitmapDecoder decoder = BitmapDecoder.Create(
          headerStream,
          BitmapCreateOptions.DelayCreation,
          BitmapCacheOption.None);
      if (decoder.Frames.Count > 0) {
        w = decoder.Frames[0].PixelWidth;
        h = decoder.Frames[0].PixelHeight;
      }
    }

    if (w >= h && w > 512) {
      return (512, null);
    }
    if (h > 512) {
      return (null, 512);
    }
    return (null, null);
  }

  private static BitmapSource LoadFrozenBitmap(
      string fullPath,
      int? decodePixelWidth,
      int? decodePixelHeight,
      bool convertToPbgra32) {
    using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    var bmp = new BitmapImage();
    bmp.BeginInit();
    bmp.CacheOption = BitmapCacheOption.OnLoad;
    bmp.StreamSource = fs;
    if (decodePixelWidth.HasValue) {
      bmp.DecodePixelWidth = decodePixelWidth.Value;
    }
    if (decodePixelHeight.HasValue) {
      bmp.DecodePixelHeight = decodePixelHeight.Value;
    }
    bmp.EndInit();
    bmp.Freeze();

    if (convertToPbgra32 && bmp.Format != PixelFormats.Pbgra32) {
      var converted = new FormatConvertedBitmap(bmp, PixelFormats.Pbgra32, null, 0);
      converted.Freeze();
      return converted;
    }

    return bmp;
  }

  private static T[] EnsureScratchBuffer<T>(ref T[]? buffer, int minLength) {
    if (buffer is null || buffer.Length < minLength) {
      buffer = new T[minLength];
    }
    return buffer;
  }
}
