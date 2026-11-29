using OledHelper.Models;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D11;

namespace OledHelper.Abstractions;

/// <summary>
/// Result of baking a <see cref="DimmingProfile"/> into a cropped offscreen GPU texture.
/// </summary>
public readonly record struct OffscreenBakeResult(
    ID3D11Texture2D? Texture,
    PixelRect CroppedBounds,
    Result DrawResult,
    bool HasContent);

/// <summary>
/// Isolates offscreen mask composition, outward edge feathering, multi-monitor proportional scaling,
/// and GPU WIC PNG encoding from DirectComposition visual presentation and UI state.
/// </summary>
public interface IOverlayBakePipeline : IDisposable
{
    /// <summary>
    /// Number of unbaked per-layer editing bitmaps currently resident in GPU memory (must be 0 in Baked Mode).
    /// </summary>
    int LoadedEditLayerBitmapCount { get; }

    /// <summary>
    /// Attaches the underlying D3D11/D2D device handles owned by the presenter.
    /// </summary>
    void AttachDevices(ID3D11Device d3dDevice, ID2D1Device d2dDevice, ID2D1DeviceContext d2dContext);

    /// <summary>
    /// Detaches device pointers and disposes all cached GPU bitmaps and Direct2D effects.
    /// </summary>
    void DetachDevices();

    /// <summary>
    /// Flattens all enabled layers of <paramref name="profile"/> into a single cropped offscreen GPU texture,
    /// optionally encodes <paramref name="outputBakedPngPath"/> on the GPU, and deterministically releases
    /// all per-layer intermediate bitmaps and effects before returning.
    /// </summary>
    OffscreenBakeResult BakeToOffscreenTexture(
        DimmingProfile profile,
        int monitorWidth,
        int monitorHeight,
        IMaskSource maskSource,
        Func<string, string>? resolveMaskPath,
        string? outputBakedPngPath,
        List<string> warnings);

    /// <summary>
    /// Composites unbaked Edit Mode layers onto the currently bound target bitmap on the D2D context,
    /// reusing cached GPU layer bitmaps and D2D effect chains for zero per-frame COM churn.
    /// </summary>
    Result ComposeEditPreviewOntoTarget(
        ID2D1Bitmap1 targetBitmap,
        DimmingProfile workingProfile,
        int monitorWidth,
        int monitorHeight,
        IMaskSource maskSource,
        Func<string, string>? resolveMaskPath,
        float masterOpacityMultiplier,
        List<string> warnings);

    /// <summary>
    /// Renders a single layer's pure-black alpha + outward feathering graph onto <paramref name="targetBitmap"/>
    /// using a reusable temporary effect chain.
    /// </summary>
    Result RenderSingleLayerOntoTarget(
        ID2D1Bitmap1 targetBitmap,
        ID2D1Bitmap1 sourceBitmap,
        float scaleX,
        float scaleY,
        float drawOffsetX,
        float drawOffsetY,
        MaskChannelMode channelMode,
        float effectiveDimming,
        int scaledFeatherSizePx,
        float featherStrength);

    /// <summary>
    /// Invalidates a specific cached Edit Mode layer bitmap if its backing file was explicitly reloaded.
    /// </summary>
    void InvalidateLayerBitmap(Guid layerId);

    /// <summary>
    /// Deterministically disposes all per-layer <see cref="ID2D1Bitmap1"/>s, cached <see cref="ID2D1Effect"/> graphs,
    /// and scratch resources so zero intermediate buffers remain after baking or leaving Edit Mode.
    /// </summary>
    void ReleaseIntermediateResources();
}
