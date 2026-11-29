using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hardcodet.Wpf.TaskbarNotification;
using OledShield.Rendering;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace OledShield.UI;

/// <summary>
/// Manages the lightweight system tray icon and quick-action context menu using pure vector WPF geometry
/// pre-rendered once into cached <see cref="Icon"/> instances so toggling overlay state allocates 0 GDI/HICON handles.
/// </summary>
public sealed class TrayIconManager : IDisposable {
  private readonly OverlayEngine _engine;
  private readonly Action _openSettingsAction;
  private readonly Action _exitApplicationAction;
  private readonly TaskbarIcon _taskbarIcon;
  private readonly MenuItem _toggleMenuItem;
  private readonly MenuItem _profilesSubMenu;
  private readonly Icon _activeIcon;
  private readonly Icon _pausedIcon;
  private bool? _lastOverlayActive;
  private string? _lastActiveProfileName;
  private bool? _lastIsEditMode;
  private bool _profilesDirty = true;
  private bool _disposed;

  public TrayIconManager(
      OverlayEngine engine,
      Action openSettingsAction,
      Action exitApplicationAction) {
    _engine = engine ?? throw new ArgumentNullException(nameof(engine));
    _openSettingsAction = openSettingsAction ?? throw new ArgumentNullException(nameof(openSettingsAction));
    _exitApplicationAction = exitApplicationAction ?? throw new ArgumentNullException(nameof(exitApplicationAction));

    _activeIcon = CreateCachedTrayIcon(isActive: true);
    _pausedIcon = CreateCachedTrayIcon(isActive: false);

    _toggleMenuItem = new MenuItem { FontWeight = FontWeights.SemiBold };
    _toggleMenuItem.Click += (_, _) => _engine.ToggleOverlay();

    _profilesSubMenu = new MenuItem { Header = "Profiles" };

    var settingsMenuItem = new MenuItem { Header = "Open Settings..." };
    settingsMenuItem.Click += (_, _) => _openSettingsAction();

    var exitMenuItem = new MenuItem { Header = "Exit" };
    exitMenuItem.Click += (_, _) => _exitApplicationAction();

    var contextMenu = new ContextMenu();
    if (Application.Current?.TryFindResource("TrayContextMenuStyle") is Style menuStyle) {
      contextMenu.Style = menuStyle;
    }

    contextMenu.Items.Add(_toggleMenuItem);
    contextMenu.Items.Add(_profilesSubMenu);
    contextMenu.Items.Add(settingsMenuItem);
    contextMenu.Items.Add(new Separator());
    contextMenu.Items.Add(exitMenuItem);

    _taskbarIcon = new TaskbarIcon {
      ContextMenu = contextMenu,
      MenuActivation = PopupActivationMode.RightClick
    };
    _taskbarIcon.TrayMouseDoubleClick += (_, _) => _openSettingsAction();

    _engine.StateChanged += OnEngineStateChanged;
    _engine.ProfileRepository.ProfilesChanged += OnProfilesChanged;
    RefreshTrayState();
  }

  private void OnEngineStateChanged(object? sender, EventArgs e) => RefreshTrayState();

  private void OnProfilesChanged(object? sender, EventArgs e) {
    _profilesDirty = true;
    RefreshTrayState();
  }

  public void RefreshTrayState() {
    if (_disposed) {
      return;
    }

    bool active = _engine.IsOverlayEnabled;
    if (_lastOverlayActive != active) {
      _lastOverlayActive = active;
      // Assign pre-cached native Icon directly (avoiding TaskbarIcon.IconSource which re-renders & leaks HICONs).
      _taskbarIcon.Icon = active ? _activeIcon : _pausedIcon;
      _toggleMenuItem.Header = active ? "Disable Overlay (Currently On)" : "Enable Overlay (Currently Off)";
    }

    _taskbarIcon.ToolTipText = TruncateTooltip($"OLED Shield\n{_engine.StatusSummary}");
    _toggleMenuItem.InputGestureText = _engine.Config.ToggleOverlayHotkey.IsEmpty
        ? string.Empty
        : _engine.Config.ToggleOverlayHotkey.ToDisplayString();

    string activeProfileName = _engine.ActiveProfile.Name;
    bool isEditMode = _engine.IsEditMode;

    if (_profilesDirty ||
        _lastIsEditMode != isEditMode ||
        !string.Equals(_lastActiveProfileName, activeProfileName, StringComparison.OrdinalIgnoreCase)) {
      _profilesDirty = false;
      _lastIsEditMode = isEditMode;
      _lastActiveProfileName = activeProfileName;
      _profilesSubMenu.Header = $"Profile: {activeProfileName}";
      _profilesSubMenu.IsEnabled = !isEditMode;
      RebuildProfilesSubMenu(activeProfileName, isEditMode);
    }
  }

  private void RebuildProfilesSubMenu(string activeName, bool isEditMode) {
    foreach (object? existing in _profilesSubMenu.Items) {
      if (existing is MenuItem oldItem) {
        oldItem.Click -= OnProfileMenuItemClick;
      }
    }
    _profilesSubMenu.Items.Clear();

    IReadOnlyList<string> profileNames = _engine.ProfileRepository.GetProfileNames();
    foreach (string profileName in profileNames) {
      var item = new MenuItem {
        Header = profileName,
        Tag = profileName,
        IsCheckable = true,
        IsChecked = string.Equals(profileName, activeName, StringComparison.OrdinalIgnoreCase),
        IsEnabled = !isEditMode
      };
      item.Click += OnProfileMenuItemClick;
      _profilesSubMenu.Items.Add(item);
    }
  }

  private void OnProfileMenuItemClick(object sender, RoutedEventArgs e) {
    if (sender is MenuItem { Tag: string profileName }) {
      _engine.ProfileRepository.SetActiveProfile(profileName);
    }
  }

  private static string TruncateTooltip(string text) =>
      text.Length <= 127 ? text : string.Concat(text.AsSpan(0, 124), "...");

  private static Icon CreateCachedTrayIcon(bool isActive) {
    const int size = 32;
    DrawingGroup group = CreateVectorTrayDrawing(isActive);

    var visual = new DrawingVisual();
    using (DrawingContext dc = visual.RenderOpen()) {
      dc.DrawDrawing(group);
    }

    var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
    rtb.Render(visual);
    rtb.Freeze();

    var pngEncoder = new PngBitmapEncoder();
    pngEncoder.Frames.Add(BitmapFrame.Create(rtb));
    using var pngStream = new MemoryStream();
    pngEncoder.Save(pngStream);
    byte[] pngBytes = pngStream.ToArray();

    // Wrap the 32x32 ARGB PNG frame in a standard 22-byte Windows ICO container.
    using var icoStream = new MemoryStream(22 + pngBytes.Length);
    using (var writer = new BinaryWriter(icoStream, System.Text.Encoding.UTF8, leaveOpen: true)) {
      writer.Write((ushort)0); // Reserved
      writer.Write((ushort)1); // Type: 1 = ICO
      writer.Write((ushort)1); // Image count
      writer.Write((byte)size); // Width
      writer.Write((byte)size); // Height
      writer.Write((byte)0); // Color palette
      writer.Write((byte)0); // Reserved
      writer.Write((ushort)1); // Color planes
      writer.Write((ushort)32); // Bits per pixel
      writer.Write(pngBytes.Length); // PNG byte size
      writer.Write(22); // Offset to PNG data
      writer.Write(pngBytes);
    }

    icoStream.Position = 0;
    return new Icon(icoStream);
  }

  private static DrawingGroup CreateVectorTrayDrawing(bool isActive) {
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
    group.Children.Add(new GeometryDrawing(screenFill, null, displayRect));
    group.Children.Add(new GeometryDrawing(veilBrush, null, veilGeometry));
    group.Children.Add(new GeometryDrawing(null, monitorPen, displayRect));
    group.Children.Add(new GeometryDrawing(accentBrush, null, new RectangleGeometry(new Rect(9.4, 27.15, 13.2, 2.6), 1.3, 1.3)));
    group.Children.Add(new GeometryDrawing(haloBrush, null, new EllipseGeometry(new Point(25.0, 25.0), 6.4, 6.4)));
    group.Children.Add(new GeometryDrawing(dotBrush, null, new EllipseGeometry(new Point(25.0, 25.0), 4.6, 4.6)));
    group.Children.Add(new GeometryDrawing(dotHighlightBrush, null, new EllipseGeometry(new Point(23.9, 23.9), 1.4, 1.4)));
    group.Freeze();
    return group;
  }

  public void Dispose() {
    if (_disposed) {
      return;
    }

    _disposed = true;
    _engine.StateChanged -= OnEngineStateChanged;
    _engine.ProfileRepository.ProfilesChanged -= OnProfilesChanged;
    _taskbarIcon.Icon = null;
    _taskbarIcon.Dispose();
    _activeIcon.Dispose();
    _pausedIcon.Dispose();
  }
}
