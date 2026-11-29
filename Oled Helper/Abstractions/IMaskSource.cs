using OledHelper.Models;
using Vortice.Direct2D1;

namespace OledHelper.Abstractions;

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
}
