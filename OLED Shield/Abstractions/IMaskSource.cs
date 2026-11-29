using OledShield.Models;
using Vortice.Direct2D1;

namespace OledShield.Abstractions;

/// <summary>
/// Header metadata read from an image file via WIC without decoding pixel arrays on the CPU.
/// </summary>
public readonly record struct MaskImageInfo(
    string FullPath,
    int Width,
    int Height,
    bool HasAlphaChannel);

/// <summary>
/// GPU-native WIC mask loader. Decodes image frames directly into GPU <see cref="ID2D1Bitmap1"/> textures
/// with zero CPU pixel iteration.
/// </summary>
public interface IMaskSource : IDisposable
{
    MaskImageInfo InspectImage(string filePath);

    ID2D1Bitmap1 LoadGpuBitmap(
        ID2D1DeviceContext d2dContext,
        string filePath,
        out MaskImageInfo imageInfo);

    /// <summary>
    /// Single-pass fast path: opens the image once, verifies exact pixel dimensions against
    /// <paramref name="expectedWidth"/> and <paramref name="expectedHeight"/> before GPU upload,
    /// and streams directly into an <see cref="ID2D1Bitmap1"/> when matched.
    /// </summary>
    ID2D1Bitmap1? TryLoadGpuBitmapWithExpectedSize(
        ID2D1DeviceContext d2dContext,
        string filePath,
        int expectedWidth,
        int expectedHeight,
        out MaskImageInfo imageInfo);

    /// <summary>
    /// Builds a compact downscaled alpha hit-map via WIC scaler for O(1) cursor hover hit-testing
    /// strictly against the mask's actual alpha contour.
    /// </summary>
    LayerAlphaHitMap BuildAlphaHitMap(
        string filePath,
        int monitorOffsetX,
        int monitorOffsetY,
        int scaledWidthPx,
        int scaledHeightPx,
        int maxGridDimension = 256);

    /// <summary>
    /// Releases any transient decoder/factory caches once baking or profile loading completes.
    /// </summary>
    void TrimCache();
}
