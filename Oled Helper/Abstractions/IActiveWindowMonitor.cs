namespace OledShield.Abstractions;

/// <summary>
/// Metadata describing the foreground window detected via WinEventHook (EVENT_SYSTEM_FOREGROUND).
/// </summary>
public readonly record struct ForegroundWindowInfo(
    nint WindowHandle,
    uint ProcessId,
    string ProcessName,
    string? ExecutablePath,
    string WindowTitle);

/// <summary>
/// Phase 4 Extension Point: Event-driven foreground application tracker for automatic per-app profile switching.
/// </summary>
public interface IActiveWindowMonitor : IDisposable
{
    event EventHandler<ForegroundWindowInfo>? ForegroundWindowChanged;

    bool IsRunning { get; }
    void Start();
    void Stop();
}
