using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using OledShield.Abstractions;
using OledShield.Infrastructure;
using OledShield.Models;
using OledShield.Rendering;

namespace OledShield.UI.ViewModels;

public sealed record MonitorChoice(string DeviceName, string Label, MonitorDescriptor? Descriptor);

/// <summary>
/// ViewModel for the global Application Settings modal: target monitor, global hotkey,
/// tray/capture behavior, and data storage location.
/// </summary>
public sealed class AppSettingsViewModel : ObservableObject {
  private readonly OverlayEngine _engine;
  private readonly IDisplayMonitorService _monitorService;
  private readonly IConfigStore _configStore;
  private readonly IUiPlatformService _platform;
  private readonly Action<string?> _reportFeedback;

  private MonitorChoice? _selectedMonitor;
  private HotkeyBinding _toggleHotkey = HotkeyBinding.DefaultToggle;
  private bool _isCapturingHotkey;
  private bool _isSettingsPopupOpen;
  private string _dataDirectoryText;
  private bool _isStorageRestartRequired;
  private bool _suppressCallback;

  public AppSettingsViewModel(
      OverlayEngine engine,
      IDisplayMonitorService monitorService,
      IConfigStore configStore,
      IUiPlatformService platform,
      Action<string?> reportFeedback) {
    _engine = engine ?? throw new ArgumentNullException(nameof(engine));
    _monitorService = monitorService ?? throw new ArgumentNullException(nameof(monitorService));
    _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
    _platform = platform ?? throw new ArgumentNullException(nameof(platform));
    _reportFeedback = reportFeedback ?? throw new ArgumentNullException(nameof(reportFeedback));
    _dataDirectoryText = _configStore.RootDirectory;

    OpenSettingsPopupCommand = new RelayCommand(() => IsSettingsPopupOpen = true);
    CloseSettingsPopupCommand = new RelayCommand(() => IsSettingsPopupOpen = false);
    OpenStorageFolderCommand = new RelayCommand(OpenStorageFolder);
    ChangeStorageFolderCommand = new RelayCommand(ChangeStorageFolder);
    RestartApplicationCommand = new RelayCommand(RestartApplication);
    RefreshMonitorsCommand = new RelayCommand(RefreshMonitors);
    BeginCaptureHotkeyCommand = new RelayCommand(() => IsCapturingHotkey = !IsCapturingHotkey);
    ClearHotkeyCommand = new RelayCommand(() => ApplyHotkeyNow(HotkeyBinding.Empty));
    ResetDefaultHotkeyCommand = new RelayCommand(() => ApplyHotkeyNow(HotkeyBinding.DefaultToggle));
  }

  public event EventHandler? MonitorChanged;

  public ObservableCollection<MonitorChoice> AvailableMonitors { get; } = [];

  public RelayCommand OpenSettingsPopupCommand { get; }
  public RelayCommand CloseSettingsPopupCommand { get; }
  public RelayCommand OpenStorageFolderCommand { get; }
  public RelayCommand ChangeStorageFolderCommand { get; }
  public RelayCommand RestartApplicationCommand { get; }
  public RelayCommand RefreshMonitorsCommand { get; }
  public RelayCommand BeginCaptureHotkeyCommand { get; }
  public RelayCommand ClearHotkeyCommand { get; }
  public RelayCommand ResetDefaultHotkeyCommand { get; }

  public bool IsSettingsPopupOpen {
    get => _isSettingsPopupOpen;
    set {
      if (SetField(ref _isSettingsPopupOpen, value) && !value) {
        IsCapturingHotkey = false;
      }
    }
  }

  public MonitorChoice? SelectedMonitor {
    get => _selectedMonitor;
    set {
      if (SetField(ref _selectedMonitor, value) && value is not null && !_suppressCallback) {
        _engine.UpdateRuntimeSystemSettings(value.DeviceName, _toggleHotkey);
        NotifyMonitorProperties();
        MonitorChanged?.Invoke(this, EventArgs.Empty);
      }
    }
  }

  public int ActiveMonitorWidth => _engine.ActiveMonitor.Width;
  public int ActiveMonitorHeight => _engine.ActiveMonitor.Height;
  public string ActiveMonitorCompactLabel =>
      $"{_engine.ActiveMonitor.FriendlyName} ({_engine.ActiveMonitor.Width}×{_engine.ActiveMonitor.Height})";

  public bool StartMinimizedToTray {
    get => _engine.Config.StartMinimizedToTray;
    set => SetConfigBool(
        _engine.Config.StartMinimizedToTray,
        value,
        v => _engine.Config.StartMinimizedToTray = v);
  }

  public bool MinimizeToTrayOnClose {
    get => _engine.Config.MinimizeToTrayOnClose;
    set => SetConfigBool(
        _engine.Config.MinimizeToTrayOnClose,
        value,
        v => _engine.Config.MinimizeToTrayOnClose = v);
  }

  public bool ExcludeOverlayFromCapture {
    get => _engine.Config.ExcludeOverlayFromCapture;
    set {
      if (_engine.Config.ExcludeOverlayFromCapture != value) {
        _engine.SetExcludeOverlayFromCapture(value);
        OnPropertyChanged();
      }
    }
  }

  public bool IsCapturingHotkey {
    get => _isCapturingHotkey;
    set {
      if (SetField(ref _isCapturingHotkey, value)) {
        OnPropertyChanged(nameof(HotkeyDisplayText));
        OnPropertyChanged(nameof(CaptureButtonLabel));
      }
    }
  }

  public string HotkeyDisplayText => IsCapturingHotkey
      ? "Press shortcut (Esc to cancel)..."
      : _toggleHotkey.ToDisplayString();

  public string CaptureButtonLabel => IsCapturingHotkey ? "Cancel" : "Record";
  public string ActiveHotkeyBadgeLabel => $"Hotkey: {_toggleHotkey.ToDisplayString()}";

  public string DataDirectoryText {
    get => _dataDirectoryText;
    private set => SetField(ref _dataDirectoryText, value);
  }

  public bool IsStorageRestartRequired {
    get => _isStorageRestartRequired;
    private set => SetField(ref _isStorageRestartRequired, value);
  }

  public void CommitCapturedHotkey(HotkeyBinding binding) {
    IsCapturingHotkey = false;
    ApplyHotkeyNow(binding);
  }

  public void CancelHotkeyCapture() => IsCapturingHotkey = false;

  public void SyncFromEngine(bool refreshMonitorList) {
    _suppressCallback = true;
    try {
      _toggleHotkey = _engine.Config.ToggleOverlayHotkey;
      OnPropertyChanged(nameof(HotkeyDisplayText));
      OnPropertyChanged(nameof(ActiveHotkeyBadgeLabel));
      OnPropertyChanged(nameof(StartMinimizedToTray));
      OnPropertyChanged(nameof(MinimizeToTrayOnClose));
      OnPropertyChanged(nameof(ExcludeOverlayFromCapture));

      if (refreshMonitorList) {
        RefreshMonitorsCore(_engine.Config.TargetMonitorDeviceName);
      }

      NotifyMonitorProperties();
    } finally {
      _suppressCallback = false;
    }
  }

  public void NotifyMonitorProperties() {
    OnPropertyChanged(nameof(ActiveMonitorWidth));
    OnPropertyChanged(nameof(ActiveMonitorHeight));
    OnPropertyChanged(nameof(ActiveMonitorCompactLabel));
  }

  private void ApplyHotkeyNow(HotkeyBinding binding) {
    _toggleHotkey = binding;
    OnPropertyChanged(nameof(HotkeyDisplayText));
    OnPropertyChanged(nameof(ActiveHotkeyBadgeLabel));
    _engine.UpdateRuntimeSystemSettings(SelectedMonitor?.DeviceName ?? string.Empty, binding);
    if (_engine.LastHotkeyWarning is not null) {
      _reportFeedback(_engine.LastHotkeyWarning);
    }
  }

  private void RefreshMonitors() {
    _suppressCallback = true;
    try {
      RefreshMonitorsCore(SelectedMonitor?.DeviceName ?? _engine.Config.TargetMonitorDeviceName);
    } finally {
      _suppressCallback = false;
    }

    _reportFeedback("Display monitor list refreshed.");
  }

  private void RefreshMonitorsCore(string? preferredDeviceName) {
    IReadOnlyList<MonitorDescriptor> monitors = _monitorService.GetMonitors();
    MonitorDescriptor? primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();

    AvailableMonitors.Clear();
    string autoLabel = primary is not null
        ? $"Primary (Auto — {primary.FriendlyName} {primary.Width}×{primary.Height})"
        : "Primary Monitor (Auto)";
    AvailableMonitors.Add(new MonitorChoice(string.Empty, autoLabel, primary));

    foreach (MonitorDescriptor mon in monitors) {
      AvailableMonitors.Add(new MonitorChoice(mon.DeviceName, mon.DisplayLabel, mon));
    }

    _selectedMonitor = AvailableMonitors.FirstOrDefault(m =>
        string.Equals(m.DeviceName, preferredDeviceName ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        ?? AvailableMonitors[0];
    OnPropertyChanged(nameof(SelectedMonitor));
  }

  private void OpenStorageFolder() {
    try {
      _platform.OpenFolderInExplorer(DataDirectoryText);
    } catch (Exception ex) {
      _reportFeedback($"Could not open storage folder: {ex.Message}");
    }
  }

  private void ChangeStorageFolder() {
    try {
      var resolver = new StorageLocationResolver();
      string? newDirectory = _platform.ShowStorageLocationDialog(resolver);
      if (string.IsNullOrWhiteSpace(newDirectory)) {
        return;
      }

      if (string.Equals(newDirectory, _configStore.RootDirectory, StringComparison.OrdinalIgnoreCase)) {
        DataDirectoryText = newDirectory;
        IsStorageRestartRequired = false;
        return;
      }

      resolver.MigrateStorageData(_configStore.RootDirectory, newDirectory);
      DataDirectoryText = newDirectory;
      IsStorageRestartRequired = true;
    } catch (Exception ex) {
      _reportFeedback($"Could not change storage folder: {ex.Message}");
    }
  }

  private void RestartApplication() {
    try {
      _platform.RestartApplication();
    } catch (Exception ex) {
      _reportFeedback($"Could not restart application: {ex.Message}");
    }
  }

  private void SetConfigBool(
      bool currentValue,
      bool newValue,
      Action<bool> apply,
      [CallerMemberName] string? propertyName = null) {
    if (currentValue == newValue) {
      return;
    }

    apply(newValue);
    _engine.SaveConfigState();
    OnPropertyChanged(propertyName);
  }
}
