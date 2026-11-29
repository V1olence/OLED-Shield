using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Hardcodet.Wpf.TaskbarNotification;
using OledHelper.Rendering;

namespace OledHelper.UI;

/// <summary>
/// Manages the lightweight system tray icon and quick-action context menu using pure vector WPF geometry
/// (zero CPU pixel loops), completely decoupled from the native DirectComposition overlay HWND.
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private readonly OverlayEngine _engine;
    private readonly Action _openSettingsAction;
    private readonly Action _exitApplicationAction;
    private readonly TaskbarIcon _taskbarIcon;
    private readonly MenuItem _toggleMenuItem;
    private readonly MenuItem _profilesSubMenu;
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

        _activeIconSource = CreateVectorTrayIcon(isActive: true);
        _pausedIconSource = CreateVectorTrayIcon(isActive: false);

        _toggleMenuItem = new MenuItem { FontWeight = FontWeights.SemiBold };
        _toggleMenuItem.Click += (_, _) => _engine.ToggleOverlay();

        _profilesSubMenu = new MenuItem { Header = "Profiles" };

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
        contextMenu.Items.Add(_profilesSubMenu);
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
        _engine.ProfileRepository.ProfilesChanged += OnProfilesChanged;
        RefreshTrayState();
    }

    private void OnEngineStateChanged(object? sender, EventArgs e) => RefreshTrayState();
    private void OnProfilesChanged(object? sender, EventArgs e) => RefreshTrayState();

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

        _profilesSubMenu.Header = $"Profile: {_engine.ActiveProfile.Name}";
        _profilesSubMenu.IsEnabled = !_engine.IsEditMode;
        RebuildProfilesSubMenu();
    }

    private void RebuildProfilesSubMenu()
    {
        _profilesSubMenu.Items.Clear();
        IReadOnlyList<string> profileNames = _engine.ProfileRepository.GetProfileNames();
        string activeName = _engine.ActiveProfile.Name;

        foreach (string profileName in profileNames)
        {
            string capturedName = profileName;
            var item = new MenuItem
            {
                Header = capturedName,
                IsCheckable = true,
                IsChecked = string.Equals(capturedName, activeName, StringComparison.OrdinalIgnoreCase),
                IsEnabled = !_engine.IsEditMode
            };
            item.Click += (_, _) => _engine.ProfileRepository.SetActiveProfile(capturedName);
            _profilesSubMenu.Items.Add(item);
        }
    }

    private static string TruncateTooltip(string text) =>
        text.Length <= 127 ? text : string.Concat(text.AsSpan(0, 124), "...");

    private static ImageSource CreateVectorTrayIcon(bool isActive)
    {
        Color accentStart = isActive ? Color.FromRgb(125, 211, 252) : Color.FromRgb(148, 163, 184);
        Color accentEnd = isActive ? Color.FromRgb(2, 132, 199) : Color.FromRgb(100, 116, 139);
        var accentBrush = new LinearGradientBrush(accentStart, accentEnd, new Point(0, 0), new Point(1, 1));
        var monitorPen = new Pen(accentBrush, 2.6);

        Color glowColor = isActive ? Color.FromRgb(8, 46, 66) : Color.FromRgb(22, 27, 36);
        var screenFill = new LinearGradientBrush(
            Color.FromRgb(5, 7, 11),
            glowColor,
            new Point(0, 0),
            new Point(0, 1));

        var veilBrush = new SolidColorBrush(Color.FromArgb(166, 0, 0, 0));
        var haloBrush = new SolidColorBrush(Color.FromRgb(11, 13, 18));
        var dotBrush = new SolidColorBrush(isActive ? Color.FromRgb(16, 185, 129) : Color.FromRgb(245, 158, 11));
        var dotHighlightBrush = new SolidColorBrush(
            isActive ? Color.FromArgb(166, 52, 211, 153) : Color.FromArgb(166, 251, 191, 36));

        accentBrush.Freeze();
        monitorPen.Freeze();
        screenFill.Freeze();
        veilBrush.Freeze();
        haloBrush.Freeze();
        dotBrush.Freeze();
        dotHighlightBrush.Freeze();

        var displayRect = new RectangleGeometry(new Rect(1.3, 3.55, 29.4, 20.7), 4.4, 4.4);
        var veilGeometry = Geometry.Parse("M 2.6,17.6 L 29.4,11.1 L 29.4,20.0 Q 29.4,22.95 26.4,22.95 L 5.6,22.95 Q 2.6,22.95 2.6,20.0 Z");
        displayRect.Freeze();
        veilGeometry.Freeze();

        var group = new DrawingGroup();
        // Pure black OLED screen with subtle bottom glow + diagonal dimming veil
        group.Children.Add(new GeometryDrawing(screenFill, null, displayRect));
        group.Children.Add(new GeometryDrawing(veilBrush, null, veilGeometry));
        // Crisp neon OLED outline on top (spans full 0..32 width)
        group.Children.Add(new GeometryDrawing(null, monitorPen, displayRect));
        // Minimalist floating stand bar
        group.Children.Add(new GeometryDrawing(accentBrush, null, new RectangleGeometry(new Rect(9.4, 27.15, 13.2, 2.6), 1.3, 1.3)));
        // Dynamic status indicator badge (green = active, yellow/amber = paused)
        group.Children.Add(new GeometryDrawing(haloBrush, null, new EllipseGeometry(new Point(25.0, 25.0), 6.4, 6.4)));
        group.Children.Add(new GeometryDrawing(dotBrush, null, new EllipseGeometry(new Point(25.0, 25.0), 4.6, 4.6)));
        group.Children.Add(new GeometryDrawing(dotHighlightBrush, null, new EllipseGeometry(new Point(23.9, 23.9), 1.4, 1.4)));

        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _engine.StateChanged -= OnEngineStateChanged;
        _engine.ProfileRepository.ProfilesChanged -= OnProfilesChanged;
        _taskbarIcon.Dispose();
    }
}
