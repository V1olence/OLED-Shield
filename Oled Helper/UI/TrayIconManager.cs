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
    private readonly MenuItem _rebakeMenuItem;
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

        _rebakeMenuItem = new MenuItem { Header = "Re-bake Saved Layers" };
        _rebakeMenuItem.Click += (_, _) => _engine.RebakeSavedProfile();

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
        contextMenu.Items.Add(_rebakeMenuItem);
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

        _rebakeMenuItem.IsEnabled = !_engine.IsEditMode && _engine.ActiveProfile.Layers.Count > 0;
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
        Color rimColor = isActive ? Color.FromRgb(56, 189, 248) : Color.FromRgb(100, 116, 139);
        Color dotColor = isActive ? Color.FromRgb(16, 185, 129) : Color.FromRgb(245, 158, 11);

        var rimBrush = new SolidColorBrush(rimColor);
        var screenBrush = new SolidColorBrush(Color.FromRgb(12, 15, 22));
        var dotBrush = new SolidColorBrush(dotColor);
        var haloPen = new Pen(new SolidColorBrush(Color.FromRgb(12, 15, 22)), 2.0);

        rimBrush.Freeze();
        screenBrush.Freeze();
        dotBrush.Freeze();
        haloPen.Freeze();

        var group = new DrawingGroup();
        // Monitor outer bezel + stand
        group.Children.Add(new GeometryDrawing(rimBrush, null, new RectangleGeometry(new Rect(2, 4, 28, 20), 3, 3)));
        group.Children.Add(new GeometryDrawing(screenBrush, null, new RectangleGeometry(new Rect(4.2, 6.2, 23.6, 15.6), 1.5, 1.5)));
        group.Children.Add(new GeometryDrawing(rimBrush, null, new RectangleGeometry(new Rect(13.5, 24, 5, 3.5))));
        group.Children.Add(new GeometryDrawing(rimBrush, null, new RectangleGeometry(new Rect(9, 27.5, 14, 2), 1, 1)));
        // Status indicator badge
        group.Children.Add(new GeometryDrawing(dotBrush, haloPen, new EllipseGeometry(new Point(24.5, 22.5), 5.5, 5.5)));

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
