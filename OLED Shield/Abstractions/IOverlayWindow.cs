using OledShield.Models;

namespace OledShield.Abstractions;

/// <summary>
/// Abstraction over the dedicated native Win32 overlay window.
/// </summary>
public interface IOverlayWindow : IDisposable {
  nint Handle { get; }
  MonitorDescriptor? CurrentMonitor { get; }
  bool IsVisible { get; }
  bool ExcludeFromCapture { get; }

  /// <summary>
  /// Raised when OS display resolution, HDR state, monitor topology, or DPI changes.
  /// </summary>
  event EventHandler? DisplayEnvironmentChanged;

  void MoveToMonitor(MonitorDescriptor monitor);
  void ShowNoActivate();
  void Hide();
  void EnsureTopmost();

  /// <summary>
  /// Controls whether the overlay window is excluded from screenshots and screen capture via SetWindowDisplayAffinity.
  /// </summary>
  void SetExcludeFromCapture(bool excludeFromCapture);
}
