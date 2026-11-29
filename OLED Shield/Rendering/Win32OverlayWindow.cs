using System.ComponentModel;
using System.Runtime.InteropServices;
using OledShield.Abstractions;
using OledShield.Models;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace OledShield.Rendering;

/// <summary>
/// Dedicated native Win32 popup window configured for DirectComposition hosting over borderless fullscreen games.
/// Uses WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOOLWINDOW
/// so DWM composites the swap chain directly without GDI redirection bitmaps, focus theft, or mouse interception.
/// </summary>
public sealed unsafe class Win32OverlayWindow : IOverlayWindow
{
    private const WINDOW_EX_STYLE BaseOverlayExStyle =
        WINDOW_EX_STYLE.WS_EX_TOPMOST |
        WINDOW_EX_STYLE.WS_EX_LAYERED |
        WINDOW_EX_STYLE.WS_EX_NOACTIVATE |
        WINDOW_EX_STYLE.WS_EX_NOREDIRECTIONBITMAP |
        WINDOW_EX_STYLE.WS_EX_TOOLWINDOW;

    private const WINDOW_EX_STYLE ClickThroughOverlayExStyle =
        BaseOverlayExStyle | WINDOW_EX_STYLE.WS_EX_TRANSPARENT;

    private readonly string _className;
    private readonly HINSTANCE _hInstance;
    private readonly WNDPROC _wndProcDelegate;
    private HWND _hwnd;
    private bool _classRegistered;
    private bool _isVisible;
    private bool _isClickThrough = true;
    private bool _excludeFromCapture = true;
    private bool _hasAppliedAffinityWhileVisible;
    private bool _disposed;

    public Win32OverlayWindow(MonitorDescriptor initialMonitor)
    {
        ArgumentNullException.ThrowIfNull(initialMonitor);
        CurrentMonitor = initialMonitor;

        _className = $"OledShieldDCompOverlay_{Guid.NewGuid():N}";
        _hInstance = PInvoke.GetModuleHandle((PCWSTR)null);
        _wndProcDelegate = WndProc;

        fixed (char* classNamePtr = _className)
        fixed (char* windowTitlePtr = "OLED Dynamic Dimming Overlay")
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = _wndProcDelegate,
                hInstance = _hInstance,
                lpszClassName = classNamePtr
            };

            ushort atom = PInvoke.RegisterClassEx(wc);
            if (atom == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to register Win32 overlay window class.");
            }

            _classRegistered = true;

            _hwnd = PInvoke.CreateWindowEx(
                ClickThroughOverlayExStyle,
                classNamePtr,
                windowTitlePtr,
                WINDOW_STYLE.WS_POPUP,
                initialMonitor.Left,
                initialMonitor.Top,
                Math.Max(1, initialMonitor.Width),
                Math.Max(1, initialMonitor.Height),
                HWND.Null,
                HMENU.Null,
                _hInstance,
                null);

            if (_hwnd.IsNull)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create Win32 DirectComposition overlay window.");
            }

            ApplyDisplayAffinity();
        }
    }

    public nint Handle => (nint)_hwnd.Value;
    public MonitorDescriptor? CurrentMonitor { get; private set; }
    public bool IsVisible => _isVisible;
    public bool IsClickThrough => _isClickThrough;
    public bool ExcludeFromCapture => _excludeFromCapture;

    public event EventHandler? DisplayEnvironmentChanged;

    public uint GetExtendedWindowStyles()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return (uint)PInvoke.GetWindowLong(_hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
    }

    public void MoveToMonitor(MonitorDescriptor monitor)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(monitor);

        int targetW = Math.Max(1, monitor.Width);
        int targetH = Math.Max(1, monitor.Height);
        MonitorDescriptor? prev = CurrentMonitor;
        CurrentMonitor = monitor;

        if (prev is not null &&
            prev.Left == monitor.Left &&
            prev.Top == monitor.Top &&
            Math.Max(1, prev.Width) == targetW &&
            Math.Max(1, prev.Height) == targetH)
        {
            return;
        }

        SET_WINDOW_POS_FLAGS flags =
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
            SET_WINDOW_POS_FLAGS.SWP_NOOWNERZORDER;

        PInvoke.SetWindowPos(
            _hwnd,
            HWND.HWND_TOPMOST,
            monitor.Left,
            monitor.Top,
            targetW,
            targetH,
            flags);
    }

    public void ShowNoActivate()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_isVisible)
        {
            return;
        }

        PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_SHOWNOACTIVATE);
        EnsureTopmost();
        if (!_hasAppliedAffinityWhileVisible)
        {
            ApplyDisplayAffinity();
            _hasAppliedAffinityWhileVisible = true;
        }
        _isVisible = true;
    }

    public void Hide()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_isVisible)
        {
            return;
        }

        PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_HIDE);
        _isVisible = false;
    }

    public void EnsureTopmost()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        PInvoke.SetWindowPos(
            _hwnd,
            HWND.HWND_TOPMOST,
            0,
            0,
            0,
            0,
            SET_WINDOW_POS_FLAGS.SWP_NOMOVE |
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
            SET_WINDOW_POS_FLAGS.SWP_NOOWNERZORDER);
    }

    public void SetClickThrough(bool clickThrough)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _isClickThrough = clickThrough;

        WINDOW_EX_STYLE targetStyle = clickThrough ? ClickThroughOverlayExStyle : BaseOverlayExStyle;
        PInvoke.SetWindowLong(_hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, (int)targetStyle);
        PInvoke.SetWindowPos(
            _hwnd,
            HWND.HWND_TOPMOST,
            0,
            0,
            0,
            0,
            SET_WINDOW_POS_FLAGS.SWP_NOMOVE |
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
            SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
    }

    public void SetExcludeFromCapture(bool excludeFromCapture)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_excludeFromCapture == excludeFromCapture && _hasAppliedAffinityWhileVisible)
        {
            return;
        }

        _excludeFromCapture = excludeFromCapture;
        ApplyDisplayAffinity();
        if (_isVisible)
        {
            _hasAppliedAffinityWhileVisible = true;
        }
    }

    private void ApplyDisplayAffinity()
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        WINDOW_DISPLAY_AFFINITY affinity = _excludeFromCapture
            ? WINDOW_DISPLAY_AFFINITY.WDA_EXCLUDEFROMCAPTURE
            : WINDOW_DISPLAY_AFFINITY.WDA_NONE;
        PInvoke.SetWindowDisplayAffinity(_hwnd, affinity);
    }

    private LRESULT WndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        switch (msg)
        {
            case PInvoke.WM_MOUSEACTIVATE:
                return (LRESULT)(nint)PInvoke.MA_NOACTIVATE;

            case PInvoke.WM_NCHITTEST:
                if (_isClickThrough)
                {
                    return (LRESULT)(nint)PInvoke.HTTRANSPARENT;
                }
                break;

            case PInvoke.WM_DISPLAYCHANGE:
            case PInvoke.WM_DPICHANGED:
                DisplayEnvironmentChanged?.Invoke(this, EventArgs.Empty);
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
        _isVisible = false;

        if (!_hwnd.IsNull)
        {
            PInvoke.DestroyWindow(_hwnd);
            _hwnd = HWND.Null;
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
