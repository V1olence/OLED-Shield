using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hardcodet.Wpf.TaskbarNotification;
using OledHelper.Rendering;

namespace OledHelper.UI;

/// <summary>
/// Manages the lightweight system tray icon and quick-action context menu,
/// completely decoupled from the native DirectComposition overlay HWND.
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private readonly OverlayEngine _engine;
    private readonly Action _openSettingsAction;
    private readonly Action _exitApplicationAction;
    private readonly TaskbarIcon _taskbarIcon;
    private readonly MenuItem _toggleMenuItem;
    private readonly MenuItem _reloadMaskMenuItem;
    private readonly ImageSource _activeIconSource;
    private readonly ImageSource _pausedIconSource;
    private bool _disposed;

    public TrayIconManager(
        OverlayEngine engine,
        Action openSettingsAction,
        Action exitApplicationAction)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _openSettingsAction = openSettingsAction ?? throw new ArgumentNullException(nameof(openSettingsAction));
        _exitApplicationAction = exitApplicationAction ?? throw new ArgumentNullException(nameof(exitApplicationAction));

        _activeIconSource = CreateTrayBadgeBitmap(isActive: true);
        _pausedIconSource = CreateTrayBadgeBitmap(isActive: false);

        _toggleMenuItem = new MenuItem { FontWeight = FontWeights.SemiBold };
        _toggleMenuItem.Click += (_, _) => _engine.ToggleOverlay();

        _reloadMaskMenuItem = new MenuItem { Header = "Reload Mask" };
        _reloadMaskMenuItem.Click += (_, _) => _engine.ReloadMask();

        var settingsMenuItem = new MenuItem { Header = "Open Settings..." };
        settingsMenuItem.Click += (_, _) => _openSettingsAction();

        var exitMenuItem = new MenuItem { Header = "Exit" };
        exitMenuItem.Click += (_, _) => _exitApplicationAction();

        var contextMenu = new ContextMenu();
        if (Application.Current?.TryFindResource("TrayContextMenuStyle") is Style menuStyle)
        {
            contextMenu.Style = menuStyle;
        }

        contextMenu.Items.Add(_toggleMenuItem);
        contextMenu.Items.Add(_reloadMaskMenuItem);
        contextMenu.Items.Add(settingsMenuItem);
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(exitMenuItem);

        _taskbarIcon = new TaskbarIcon
        {
            ContextMenu = contextMenu,
            MenuActivation = PopupActivationMode.RightClick
        };
        _taskbarIcon.TrayMouseDoubleClick += (_, _) => _openSettingsAction();

        _engine.StateChanged += OnEngineStateChanged;
        RefreshTrayState();
    }

    private void OnEngineStateChanged(object? sender, EventArgs e) => RefreshTrayState();

    public void RefreshTrayState()
    {
        if (_disposed)
        {
            return;
        }

        bool active = _engine.IsOverlayEnabled;
        _taskbarIcon.IconSource = active ? _activeIconSource : _pausedIconSource;
        _taskbarIcon.ToolTipText = TruncateTooltip($"OLED Dimming Helper\n{_engine.StatusSummary}");

        _toggleMenuItem.Header = active ? "Disable Overlay (Currently On)" : "Enable Overlay (Currently Off)";
        _toggleMenuItem.InputGestureText = _engine.Config.ToggleOverlayHotkey.IsEmpty
            ? string.Empty
            : _engine.Config.ToggleOverlayHotkey.ToDisplayString();

        _reloadMaskMenuItem.IsEnabled = !string.IsNullOrWhiteSpace(_engine.ActiveProfile.MaskFilePath);
    }

    private static string TruncateTooltip(string text) =>
        text.Length <= 127 ? text : string.Concat(text.AsSpan(0, 124), "...");

    private static ImageSource CreateTrayBadgeBitmap(bool isActive)
    {
        const int size = 32;
        int stride = size * 4;
        byte[] pixels = new byte[size * stride];

        // Outer border & status glow colors (BGRA premultiplied)
        (byte rRim, byte gRim, byte bRim) = isActive ? ((byte)56, (byte)189, (byte)248) : ((byte)100, (byte)116, (byte)139);
        (byte rDot, byte gDot, byte bDot) = isActive ? ((byte)16, (byte)185, (byte)129) : ((byte)245, (byte)158, (byte)11);

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int idx = (y * stride) + (x * 4);

                // Monitor screen rectangle [3..28, 5..23]
                bool inOuterMonitor = x is >= 2 and <= 29 && y is >= 4 and <= 24;
                bool inInnerScreen = x is >= 4 and <= 27 && y is >= 6 and <= 22;
                bool inStandNeck = x is >= 14 and <= 17 && y is >= 25 and <= 27;
                bool inStandBase = x is >= 9 and <= 22 && y is >= 28 and <= 29;

                // Status indicator circle at bottom-right (24, 23), r = 5.5
                float dx = x - 24f;
                float dy = y - 23f;
                float dist = MathF.Sqrt(dx * dx + dy * dy);

                if (dist <= 5.2f)
                {
                    pixels[idx] = bDot;
                    pixels[idx + 1] = gDot;
                    pixels[idx + 2] = rDot;
                    pixels[idx + 3] = 255;
                }
                else if (dist <= 6.6f)
                {
                    pixels[idx] = 18;
                    pixels[idx + 1] = 15;
                    pixels[idx + 2] = 11;
                    pixels[idx + 3] = 255;
                }
                else if (inInnerScreen)
                {
                    // Pure OLED pitch-black screen with dimmed top/bottom bar motif
                    bool isDimStrip = y <= 9 || y >= 19;
                    byte shade = isDimStrip ? (byte)8 : (byte)28;
                    pixels[idx] = (byte)(shade + 8);
                    pixels[idx + 1] = shade;
                    pixels[idx + 2] = shade;
                    pixels[idx + 3] = 255;
                }
                else if (inOuterMonitor || inStandNeck || inStandBase)
                {
                    pixels[idx] = bRim;
                    pixels[idx + 1] = gRim;
                    pixels[idx + 2] = rRim;
                    pixels[idx + 3] = 255;
                }
            }
        }

        var bitmap = BitmapSource.Create(
            size,
            size,
            96,
            96,
            PixelFormats.Pbgra32,
            null,
            pixels,
            stride);
        bitmap.Freeze();
        return bitmap;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _engine.StateChanged -= OnEngineStateChanged;
        _taskbarIcon.Dispose();
    }
}
