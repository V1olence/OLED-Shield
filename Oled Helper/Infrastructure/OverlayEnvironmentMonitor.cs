using OledHelper.Abstractions;
using OledHelper.Models;
using OledHelper.Rendering;

namespace OledHelper.Infrastructure;

/// <summary>
/// Isolated environment monitor combining event-driven Win32 foreground window hooks (<see cref="IActiveWindowMonitor"/>)
/// and bounded adaptive cursor tracking (<see cref="ICursorTracker"/>).
/// </summary>
public sealed class OverlayEnvironmentMonitor : IOverlayEnvironmentMonitor
{
    private readonly IActiveWindowMonitor _windowMonitor;
    private readonly ICursorTracker? _cursorTracker;
    private bool _isRunning;
    private bool _disposed;

    public OverlayEnvironmentMonitor(IActiveWindowMonitor windowMonitor, ICursorTracker? cursorTracker = null)
    {
        _windowMonitor = windowMonitor ?? throw new ArgumentNullException(nameof(windowMonitor));
        _cursorTracker = cursorTracker;

        _windowMonitor.ForegroundWindowChanged += OnWindowChanged;
        if (_cursorTracker is not null)
        {
            _cursorTracker.HoverStateChanged += OnHoverChanged;
        }
    }

    public event EventHandler<ForegroundWindowInfo>? ForegroundWindowChanged;
    public event EventHandler<HoverRevealState>? HoverStateChanged;

    public bool IsRunning => _isRunning;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _isRunning = true;
        _windowMonitor.Start();
        _cursorTracker?.Start();
    }

    public void Stop()
    {
        _isRunning = false;
        _cursorTracker?.Stop();
        _windowMonitor.Stop();
    }

    public void UpdateCursorTrackingRegion(
        MonitorDescriptor monitor,
        PixelRect dimmedUnionBounds,
        int fadeOutDelayMs,
        int fadeInDelayMs,
        int fadeDurationMs)
    {
        if (_cursorTracker is not AdaptiveBakedCursorTracker adaptive)
        {
            return;
        }

        if (dimmedUnionBounds.IsEmpty)
        {
            adaptive.ConfigureRegions(monitor, ReadOnlySpan<PixelRect>.Empty, fadeOutDelayMs, fadeInDelayMs, fadeDurationMs);
            return;
        }

        Span<PixelRect> singleRegion = stackalloc PixelRect[1];
        singleRegion[0] = dimmedUnionBounds;
        adaptive.ConfigureRegions(monitor, singleRegion, fadeOutDelayMs, fadeInDelayMs, fadeDurationMs);
    }

    private void OnWindowChanged(object? sender, ForegroundWindowInfo e) => ForegroundWindowChanged?.Invoke(this, e);
    private void OnHoverChanged(object? sender, HoverRevealState e) => HoverStateChanged?.Invoke(this, e);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isRunning = false;

        _windowMonitor.ForegroundWindowChanged -= OnWindowChanged;
        if (_cursorTracker is not null)
        {
            _cursorTracker.HoverStateChanged -= OnHoverChanged;
            _cursorTracker.Dispose();
        }
        _windowMonitor.Dispose();
    }
}
