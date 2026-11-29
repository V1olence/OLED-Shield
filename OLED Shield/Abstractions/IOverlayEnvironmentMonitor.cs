namespace OledShield.Abstractions;

/// <summary>
/// Coordinates OS environment signals (foreground application hooks)
/// decoupled from DirectComposition rendering and WPF UI logic.
/// </summary>
public interface IOverlayEnvironmentMonitor : IDisposable {
  event EventHandler<ForegroundWindowInfo>? ForegroundWindowChanged;

  bool IsRunning { get; }

  void Start();
  void Stop();
}
