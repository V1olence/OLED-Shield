using OledHelper.Models;

namespace OledHelper.Abstractions;

/// <summary>
/// Event-driven Direct3D 11 + Direct2D + DirectComposition scRGB/HDR-safe rendering contract
/// supporting Two-State execution:
/// 1) Baked Runtime State: holds only 1 flattened FP16 GPU texture (0 layer bitmaps or effects in memory).
/// 2) Edit Mode Workspace: caches per-layer GPU bitmaps for real-time alignment, then flattens &amp; unloads on Bake.
/// </summary>
public interface IOverlayRenderer : IDisposable
{
    bool IsInitialized { get; }
    bool IsHdrColorSpaceActive { get; }
    bool HasBakedTexture { get; }
    int LoadedEditLayerBitmapCount { get; }

    /// <summary>
    /// Raised if the GPU device is reset/removed and re-initialized so the host can re-bake resources.
    /// </summary>
    event EventHandler? DeviceRecreated;

    void Initialize(nint hwnd, int width, int height);
    void Resize(int width, int height);

    /// <summary>
    /// Loads/updates per-layer GPU bitmaps, flattens all enabled layers + outward GPU feathering into a single
    /// <c>DXGI_FORMAT_R16G16B16A16_FLOAT</c> texture, unloads all individual layer bitmaps and Direct2D effects,
    /// and presents if visible.
    /// </summary>
    IReadOnlyList<string> BakeProfileAndUnloadLayers(DimmingProfile profile, IMaskSource maskSource);

    /// <summary>
    /// Renders an unbaked Edit Mode preview directly to the swap chain using cached GPU layer bitmaps
    /// without overwriting the previously baked texture.
    /// </summary>
    IReadOnlyList<string> RenderUnbakedEditPreview(DimmingProfile workingProfile, IMaskSource maskSource, HoverRevealState hoverState);

    /// <summary>
    /// Releases all individual per-layer GPU editing bitmaps and scratch surfaces, leaving only the single baked texture.
    /// </summary>
    void UnloadEditWorkspace();

    /// <summary>
    /// Presents the single flattened baked GPU texture to the DirectComposition swap chain.
    /// </summary>
    void RenderBaked(HoverRevealState hoverState);

    void SetVisible(bool visible);
}
