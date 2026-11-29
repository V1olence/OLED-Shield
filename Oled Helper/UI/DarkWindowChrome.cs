using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace OledShield.UI;

/// <summary>
/// Enables native Windows 10/11 dark title bar, caption color, and window border color via DWM
/// so WPF windows match the app's dark palette while retaining native Snap Layouts and shadows.
/// </summary>
internal static partial class DarkWindowChrome
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    // Win32 COLORREF is 0x00BBGGRR
    private const int CaptionColorRef = 0x00100D0B; // #0B0D10 (matches Window Background)
    private const int BorderColorRef = 0x00382B23;  // #232B38 (matches CardBorder)
    private const int TextColorRef = 0x00F0E8E2;    // #E2E8F0 (matches Window Foreground)

    public static void Apply(Window window)
    {
        nint hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0)
        {
            return;
        }

        int useDarkMode = 1;
        if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDarkMode, sizeof(int)) != 0)
        {
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref useDarkMode, sizeof(int));
        }

        // Windows 11 (build 22000+) supports exact caption, text, and border COLORREF styling.
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            int caption = CaptionColorRef;
            int border = BorderColorRef;
            int text = TextColorRef;
            _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref caption, sizeof(int));
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(int));
            _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref text, sizeof(int));
        }
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);
}
