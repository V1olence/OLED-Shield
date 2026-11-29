using OledShield.Abstractions;

namespace OledShield.Infrastructure;

/// <summary>
/// Environment monitor wrapping event-driven Win32 foreground window hooks (<see cref="IActiveWindowMonitor"/>).
/// </summary>
public sealed class OverlayEnvironmentMonitor : IOverlayEnvironmentMonitor {
  private readonly IActiveWindowMonitor _windowMonitor;
  private bool _isRunning;
  private bool _disposed;

  public OverlayEnvironmentMonitor(IActiveWindowMonitor windowMonitor) {
    _windowMonitor = windowMonitor ?? throw new ArgumentNullException(nameof(windowMonitor));
    _windowMonitor.ForegroundWindowChanged += OnWindowChanged;
  }

  public event EventHandler<ForegroundWindowInfo>? ForegroundWindowChanged;

  public bool IsRunning => _isRunning;

  public void Start() {
    ObjectDisposedException.ThrowIf(_disposed, this);
    _isRunning = true;
    _windowMonitor.Start();
  }

  public void Stop() {
    _isRunning = false;
    _windowMonitor.Stop();
  }

  private void OnWindowChanged(object? sender, ForegroundWindowInfo e) =>
      ForegroundWindowChanged?.Invoke(this, e);

  public void Dispose() {
    if (_disposed) {
      return;
    }

    _disposed = true;
    _isRunning = false;
    _windowMonitor.ForegroundWindowChanged -= OnWindowChanged;
    _windowMonitor.Dispose();
  }
}
