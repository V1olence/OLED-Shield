using OledShield.Models;

namespace OledShield.Abstractions;

/// <summary>
/// Coordinates OS environment signals (foreground application hooks and cursor tracking)
/// decoupled from DirectComposition rendering and WPF UI logic.
/// </summary>
public interface IOverlayEnvironmentMonitor : IDisposable
{
    event EventHandler<ForegroundWindowInfo>? ForegroundWindowChanged;
    event EventHandler<HoverRevealState>? HoverStateChanged;

    bool IsRunning { get; }

    void Start();
    void Stop();

    /// <summary>
    /// Updates cursor tracking bounds for the active monitor and dimmed region footprint.
    /// Passing <see cref="PixelRect.Empty"/> suspends cursor hover polling.
    /// </summary>
    void UpdateCursorTrackingRegion(MonitorDescriptor monitor, PixelRect dimmedUnionBounds, int fadeOutDelayMs, int fadeInDelayMs, int fadeDurationMs);
}
