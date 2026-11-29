using System.Runtime.InteropServices;
using OledShield.Abstractions;
using OledShield.Models;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace OledShield.Infrastructure;

/// <summary>
/// Hosts a lightweight Win32 message-only window (HWND_MESSAGE) to receive global WM_HOTKEY events
/// completely decoupled from WPF windows and the DirectComposition overlay HWND.
/// </summary>
public sealed unsafe class GlobalHotkeyService : IGlobalHotkeyService
{
    private readonly HashSet<int> _registeredIds = [];
    private readonly string _className;
    private readonly HINSTANCE _hInstance;
    private readonly WNDPROC _wndProcDelegate;
    private HWND _messageHwnd;
    private bool _classRegistered;
    private bool _disposed;

    public GlobalHotkeyService()
    {
        _className = $"OledShieldHotkeySink_{Guid.NewGuid():N}";
        _hInstance = PInvoke.GetModuleHandle((PCWSTR)null);
        _wndProcDelegate = WndProc;

        fixed (char* classNamePtr = _className)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = _wndProcDelegate,
                hInstance = _hInstance,
                lpszClassName = classNamePtr
            };

            if (PInvoke.RegisterClassEx(wc) != 0)
            {
                _classRegistered = true;
            }

            _messageHwnd = PInvoke.CreateWindowEx(
                0,
                classNamePtr,
                classNamePtr,
                0,
                0,
                0,
                0,
                0,
                HWND.HWND_MESSAGE,
                HMENU.Null,
                _hInstance,
                null);
        }
    }

    public event EventHandler<int>? HotkeyPressed;

    public bool Register(int id, HotkeyBinding binding, out string? errorMessage)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Unregister(id);

        if (binding.IsEmpty)
        {
            errorMessage = null;
            return true;
        }

        if (_messageHwnd.IsNull)
        {
            errorMessage = "Hotkey message window is unavailable.";
            return false;
        }

        HOT_KEY_MODIFIERS mods = HOT_KEY_MODIFIERS.MOD_NOREPEAT;
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Alt)) mods |= HOT_KEY_MODIFIERS.MOD_ALT;
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Control)) mods |= HOT_KEY_MODIFIERS.MOD_CONTROL;
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Shift)) mods |= HOT_KEY_MODIFIERS.MOD_SHIFT;
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Win)) mods |= HOT_KEY_MODIFIERS.MOD_WIN;

        if (!PInvoke.RegisterHotKey(_messageHwnd, id, mods, binding.VirtualKey))
        {
            errorMessage = $"Unable to bind '{binding.ToDisplayString()}' (already registered by another process).";
            return false;
        }

        _registeredIds.Add(id);
        errorMessage = null;
        return true;
    }

    public void Unregister(int id)
    {
        if (!_messageHwnd.IsNull && _registeredIds.Remove(id))
        {
            PInvoke.UnregisterHotKey(_messageHwnd, id);
        }
    }

    public void UnregisterAll()
    {
        if (_messageHwnd.IsNull)
        {
            _registeredIds.Clear();
            return;
        }

        foreach (int id in _registeredIds)
        {
            PInvoke.UnregisterHotKey(_messageHwnd, id);
        }

        _registeredIds.Clear();
    }

    private LRESULT WndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        if (msg == PInvoke.WM_HOTKEY)
        {
            HotkeyPressed?.Invoke(this, (int)wParam.Value);
            return (LRESULT)0;
        }

        return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        UnregisterAll();

        if (!_messageHwnd.IsNull)
        {
            PInvoke.DestroyWindow(_messageHwnd);
            _messageHwnd = HWND.Null;
        }

        if (_classRegistered)
        {
            fixed (char* classNamePtr = _className)
            {
                PInvoke.UnregisterClass(classNamePtr, _hInstance);
            }
            _classRegistered = false;
        }
    }
}
