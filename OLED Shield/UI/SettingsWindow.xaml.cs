using System.Windows;
using System.Windows.Input;
using OledShield.Models;

namespace OledShield.UI;

public partial class SettingsWindow : Window {
  private readonly SettingsViewModel _viewModel;
  private LivePreviewWindow? _livePreviewWindow;

  public SettingsWindow(SettingsViewModel viewModel) {
    ArgumentNullException.ThrowIfNull(viewModel);
    _viewModel = viewModel;
    DataContext = _viewModel;
    InitializeComponent();

    _viewModel.RequestOpenLivePreview += OnRequestOpenLivePreview;
    _viewModel.RequestCloseLivePreview += OnRequestCloseLivePreview;

    Loaded += (_, _) => UpdateMinimumWindowSize();
    RootGrid.LayoutUpdated += (_, _) => UpdateMinimumWindowSize();
  }

  private void UpdateMinimumWindowSize() {
    if (!IsLoaded || WindowState != WindowState.Normal || RootGrid.ActualWidth <= 0 || RootGrid.ActualHeight <= 0) {
      return;
    }

    double targetScrollMinHeight = 0;
    if (LayersItemsControl.Items.Count > 0) {
      double firstLayerHeight = LayersItemsControl.ItemContainerGenerator.ContainerFromIndex(0) is FrameworkElement firstItem &&
                                firstItem.DesiredSize.Height > 0
          ? firstItem.DesiredSize.Height
          : 38.0;
      targetScrollMinHeight = Math.Ceiling(firstLayerHeight);
    }

    if (Math.Abs(LayersScrollViewer.MinHeight - targetScrollMinHeight) >= 0.5) {
      LayersScrollViewer.MinHeight = targetScrollMinHeight;
    }

    double extraLayersHeight = Math.Max(0, LayersScrollViewer.DesiredSize.Height - targetScrollMinHeight);
    double mainMinHeight = Math.Max(0, MainContentBorder.DesiredSize.Height - extraLayersHeight);

    double popupMinHeight = 0;
    if (SettingsPopupOverlay.Visibility == Visibility.Visible) {
      popupMinHeight = Math.Max(popupMinHeight, SettingsPopupOverlay.DesiredSize.Height);
    }
    if (ProfilePopupOverlay.Visibility == Visibility.Visible) {
      popupMinHeight = Math.Max(popupMinHeight, ProfilePopupOverlay.DesiredSize.Height);
    }
    if (AboutPopupOverlay.Visibility == Visibility.Visible) {
      popupMinHeight = Math.Max(popupMinHeight, AboutPopupOverlay.DesiredSize.Height);
    }
    if (GplLicensePopupOverlay.Visibility == Visibility.Visible) {
      popupMinHeight = Math.Max(popupMinHeight, GplLicensePopupOverlay.DesiredSize.Height);
    }
    if (ThirdPartyLicensesPopupOverlay.Visibility == Visibility.Visible) {
      popupMinHeight = Math.Max(popupMinHeight, ThirdPartyLicensesPopupOverlay.DesiredSize.Height);
    }

    double requiredClientMinHeight = Math.Max(mainMinHeight, popupMinHeight);
    double nonClientHeight = Math.Max(0, ActualHeight - RootGrid.ActualHeight);
    double requiredMinHeight = Math.Ceiling(requiredClientMinHeight + nonClientHeight);

    if (Math.Abs(MinHeight - requiredMinHeight) >= 1.0) {
      MinHeight = requiredMinHeight;
    }
  }

  protected override void OnSourceInitialized(EventArgs e) {
    base.OnSourceInitialized(e);
    DarkWindowChrome.Apply(this);
  }

  public bool IsLivePreviewWindowOpen => _livePreviewWindow is not null;
  public LivePreviewWindow? ActiveLivePreviewWindow => _livePreviewWindow;

  public void OpenOrActivateLivePreviewWindow() {
    if (_livePreviewWindow is { IsLoaded: true }) {
      if (_livePreviewWindow.WindowState == WindowState.Minimized) {
        _livePreviewWindow.WindowState = WindowState.Normal;
      }
      _livePreviewWindow.Activate();
      return;
    }

    _livePreviewWindow = new LivePreviewWindow(_viewModel.Editor);
    _livePreviewWindow.Closed += (_, _) => {
      _livePreviewWindow = null;
      // Defer compaction & working-set trim until Close() unwinds and WPF MediaContext frees native window buffers.
      Infrastructure.MemoryOptimizer.ScheduleDeferredCompactAndTrim(Dispatcher, trimWorkingSet: true, delayMs: 220);
    };

    _livePreviewWindow.Show();
    _livePreviewWindow.Activate();
  }

  public void CloseLivePreviewWindow() {
    if (_livePreviewWindow is null) {
      return;
    }

    LivePreviewWindow toClose = _livePreviewWindow;
    _livePreviewWindow = null;
    toClose.Close();
  }

  private void OnRequestOpenLivePreview(object? sender, EventArgs e) => OpenOrActivateLivePreviewWindow();

  private void OnRequestCloseLivePreview(object? sender, EventArgs e) => CloseLivePreviewWindow();

  protected override void OnClosed(EventArgs e) {
    CloseLivePreviewWindow();
    _viewModel.RequestOpenLivePreview -= OnRequestOpenLivePreview;
    _viewModel.RequestCloseLivePreview -= OnRequestCloseLivePreview;
    _viewModel.Detach();
    base.OnClosed(e);
  }

  private void Window_PreviewKeyDown(object sender, KeyEventArgs e) {
    if (!_viewModel.AppSettings.IsCapturingHotkey) {
      if (_viewModel.Profiles.IsProfilePopupOpen) {
        if (e.Key == Key.Escape) {
          _viewModel.Profiles.IsProfilePopupOpen = false;
          e.Handled = true;
        } else if (e.Key == Key.Enter) {
          _viewModel.Profiles.ConfirmProfilePopup();
          e.Handled = true;
        }
        return;
      }

      if (e.Key == Key.Escape && _viewModel.AppSettings.IsSettingsPopupOpen) {
        _viewModel.AppSettings.IsSettingsPopupOpen = false;
        e.Handled = true;
        return;
      }

      if (e.Key == Key.Escape && _viewModel.About.IsGplLicensePopupOpen) {
        _viewModel.About.IsGplLicensePopupOpen = false;
        e.Handled = true;
        return;
      }

      if (e.Key == Key.Escape && _viewModel.About.IsThirdPartyLicensesPopupOpen) {
        _viewModel.About.IsThirdPartyLicensesPopupOpen = false;
        e.Handled = true;
        return;
      }

      if (e.Key == Key.Escape && _viewModel.About.IsAboutPopupOpen) {
        _viewModel.About.IsAboutPopupOpen = false;
        e.Handled = true;
      }
      return;
    }

    e.Handled = true;
    Key key = e.Key == Key.System ? e.SystemKey : e.Key;

    if (key == Key.Escape) {
      _viewModel.AppSettings.CancelHotkeyCapture();
      return;
    }

    if (key is Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or
        Key.LWin or Key.RWin) {
      return;
    }

    ModifierKeys wpfMods = Keyboard.Modifiers;
    if (wpfMods == ModifierKeys.None && key is Key.Back or Key.Delete) {
      _viewModel.AppSettings.CommitCapturedHotkey(HotkeyBinding.Empty);
      return;
    }

    HotkeyModifiers mods = HotkeyModifiers.None;
    if (wpfMods.HasFlag(ModifierKeys.Control))
      mods |= HotkeyModifiers.Control;
    if (wpfMods.HasFlag(ModifierKeys.Alt))
      mods |= HotkeyModifiers.Alt;
    if (wpfMods.HasFlag(ModifierKeys.Shift))
      mods |= HotkeyModifiers.Shift;
    if (wpfMods.HasFlag(ModifierKeys.Windows))
      mods |= HotkeyModifiers.Win;

    uint virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
    if (virtualKey == 0) {
      return;
    }

    _viewModel.AppSettings.CommitCapturedHotkey(new HotkeyBinding(mods, virtualKey, key.ToString()));
  }
}
