using OledHelper.Models;

namespace OledHelper.Abstractions;

/// <summary>
/// Immutable parameters for a single event-driven composition pass.
/// </summary>
public readonly record struct OverlayRenderParams(
    float MasterOpacity,
    MaskScaleMode ScaleMode,
    HoverRevealState HoverState);

/// <summary>
/// Event-driven Direct3D 11 + Direct2D + DirectComposition scRGB/HDR-safe rendering contract.
/// </summary>
public interface IOverlayRenderer : IDisposable
{
    bool IsInitialized { get; }
    bool IsHdrColorSpaceActive { get; }

    /// <summary>
    /// Raised if the GPU device is reset/removed and re-initialized so the host can re-bind resources.
    /// </summary>
    event EventHandler? DeviceRecreated;

    void Initialize(nint hwnd, int width, int height);
    void Resize(int width, int height);
    void SetMask(MaskBuffer? mask);
    void Render(OverlayRenderParams renderParams);
    void SetVisible(bool visible);
}
