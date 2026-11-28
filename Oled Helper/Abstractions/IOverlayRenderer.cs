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
    bool HasIndependentLayers { get; }
    int IndependentLayerCount { get; }
    int LoadedEditLayerBitmapCount { get; }

    /// <summary>
    /// Raised if the GPU device is reset/removed and re-initialized so the host can re-bake resources.
    /// </summary>
    event EventHandler? DeviceRecreated;

    void Initialize(nint hwnd, int width, int height);
    void Resize(int width, int height);

    /// <summary>
    /// Loads/updates per-layer GPU bitmaps, flattens all enabled layers + outward GPU feathering into a single
    /// <c>DXGI_FORMAT_R16G16B16A16_FLOAT</c> texture, optionally writes <c>baked_overlay.png</c> directly from GPU,
    /// and unloads all individual layer bitmaps and Direct2D effects.
    /// </summary>
    IReadOnlyList<string> BakeProfileAndUnloadLayers(
        DimmingProfile profile,
        IMaskSource maskSource,
        Func<string, string>? resolveMaskPath = null,
        string? outputBakedPngPath = null);

    /// <summary>
    /// Fast-path profile load: uploads a pre-baked <c>baked_overlay.png</c> directly into the single GPU texture
    /// without loading any individual layer masks. Returns false if missing or dimensions differ from swap chain.
    /// </summary>
    bool TryLoadBakedOverlayFromFile(string bakedPngPath, IMaskSource maskSource);

    /// <summary>
    /// Releases the current baked GPU texture when switching to an empty profile with zero enabled layers.
    /// </summary>
    void ClearBakedOverlay();

    /// <summary>
    /// Renders an unbaked Edit Mode preview directly to the swap chain using cached GPU layer bitmaps
    /// without overwriting the previously baked texture.
    /// </summary>
    IReadOnlyList<string> RenderUnbakedEditPreview(
        DimmingProfile workingProfile,
        IMaskSource maskSource,
        HoverRevealState hoverState,
        Func<string, string>? resolveMaskPath = null);

    /// <summary>
    /// Releases all individual per-layer GPU editing bitmaps and scratch surfaces, leaving only the single baked texture.
    /// </summary>
    void UnloadEditWorkspace();

    /// <summary>
    /// Presents the single flattened baked GPU texture to the DirectComposition swap chain.
    /// </summary>
    void RenderBaked(HoverRevealState hoverState);

    /// <summary>
    /// Renders each enabled layer into its own compact DirectComposition surface + visual + opacity effect group
    /// so individual layers can fade smoothly via native GPU animations without SwapChain.Present() (VRR/OLED flicker-free).
    /// </summary>
    IReadOnlyList<string> LoadIndependentLayers(
        DimmingProfile profile,
        IMaskSource maskSource,
        Func<string, string>? resolveMaskPath = null);

    /// <summary>
    /// Attaches loaded independent layer visuals to the DirectComposition root visual and commits.
    /// </summary>
    void PresentIndependentLayers();

    /// <summary>
    /// Disposes all independent DirectComposition layer surfaces, visuals, and effect groups.
    /// </summary>
    void ClearIndependentLayers();

    /// <summary>
    /// Sets an independent layer's DirectComposition opacity immediately.
    /// </summary>
    void SetIndependentLayerOpacity(Guid layerId, float opacity, bool commit = true);

    /// <summary>
    /// Starts a native hardware-accelerated DirectComposition cubic opacity animation for a single layer
    /// (zero SwapChain.Present calls, zero CPU frame loop, VRR/G-SYNC flicker-free).
    /// </summary>
    void AnimateIndependentLayerOpacity(Guid layerId, float fromOpacity, float toOpacity, double durationSeconds, bool commit = true);

    /// <summary>
    /// Commits any pending DirectComposition opacity/animation updates in a single batch.
    /// </summary>
    void CommitComposition();

    void SetVisible(bool visible);
}
