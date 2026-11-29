using OledHelper.Models;

namespace OledHelper.Abstractions;

/// <summary>
/// Event-driven Direct3D 11 + Direct2D + DirectComposition rendering contract:
/// - Runtime (Baked or Independent Layers): Zero <c>IDXGISwapChain</c> allocated; uses compact <c>B8G8R8A8_UNorm</c>
///   <c>IDCompositionSurface</c>(s) cropped strictly to active mask regions + <c>IDXGIDevice3.Trim()</c>.
/// - Edit Mode Workspace: Lazily allocates an interactive swap chain only while live-previewing unbaked edits,
///   then destroys it and trims driver caches immediately upon Save or Cancel.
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
    /// Flattens enabled layers into a compact cropped <c>IDCompositionSurface</c> (and optional cropped <c>baked_overlay.png</c>),
    /// destroys any Edit Mode swap chain/bitmaps, and trims D2D/DXGI driver caches.
    /// </summary>
    IReadOnlyList<string> BakeProfileAndUnloadLayers(
        DimmingProfile profile,
        IMaskSource maskSource,
        Func<string, string>? resolveMaskPath = null,
        string? outputBakedPngPath = null);

    /// <summary>
    /// Fast-path profile load: streams a pre-baked cropped <c>baked_overlay.png</c> directly into a compact
    /// <c>IDCompositionSurface</c> without loading individual layer masks or allocating a swap chain.
    /// </summary>
    bool TryLoadBakedOverlayFromFile(
        string bakedPngPath,
        IMaskSource maskSource,
        int regionX,
        int regionY,
        int expectedRegionWidth,
        int expectedRegionHeight);

    /// <summary>
    /// Releases the current baked DirectComposition surface.
    /// </summary>
    void ClearBakedOverlay();

    /// <summary>
    /// Renders an unbaked Edit Mode preview to a lazily-allocated swap chain without overwriting the saved overlay.
    /// </summary>
    IReadOnlyList<string> RenderUnbakedEditPreview(
        DimmingProfile workingProfile,
        IMaskSource maskSource,
        HoverRevealState hoverState,
        Func<string, string>? resolveMaskPath = null);

    /// <summary>
    /// Releases all individual per-layer GPU editing bitmaps, destroys the lazy Edit Mode swap chain, and trims GPU memory.
    /// </summary>
    void UnloadEditWorkspace();

    /// <summary>
    /// Ensures the compact baked DirectComposition visual is attached to the root visual.
    /// </summary>
    void RenderBaked(HoverRevealState hoverState);

    /// <summary>
    /// Renders each enabled layer into its own compact DirectComposition surface + visual + opacity effect group
    /// so individual layers fade smoothly via native GPU animations without SwapChain.Present() (VRR/OLED flicker-free).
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
    /// Starts a native hardware-accelerated DirectComposition cubic opacity animation for a single layer.
    /// </summary>
    void AnimateIndependentLayerOpacity(Guid layerId, float fromOpacity, float toOpacity, double durationSeconds, bool commit = true);

    /// <summary>
    /// Commits any pending DirectComposition opacity/animation updates in a single batch.
    /// </summary>
    void CommitComposition();

    /// <summary>
    /// Clears D2D cached resources, flushes D3D state, and invokes <c>IDXGIDevice3.Trim()</c>.
    /// </summary>
    void TrimGpuResources();

    void SetVisible(bool visible);
}
