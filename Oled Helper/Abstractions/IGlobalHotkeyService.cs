using OledHelper.Models;

namespace OledHelper.Abstractions;

/// <summary>
/// Manages system-wide Win32 hotkeys decoupled from any WPF window handle.
/// </summary>
public interface IGlobalHotkeyService : IDisposable
{
    event EventHandler<int>? HotkeyPressed;

    bool Register(int id, HotkeyBinding binding, out string? errorMessage);
    void Unregister(int id);
    void UnregisterAll();
}
