using System.Collections.ObjectModel;
using OledShield.Abstractions;
using OledShield.Models;
using OledShield.Rendering;
using OledShield.UI.ViewModels;

namespace OledShield.UI;

/// <summary>
/// Slim shell ViewModel for <see cref="SettingsWindow"/> coordinating composed child ViewModels
/// (<see cref="Profiles"/>, <see cref="AppSettings"/>, <see cref="Editor"/>, and <see cref="About"/>)
/// and synchronizing with <see cref="OverlayEngine"/>.
/// </summary>
public sealed class SettingsViewModel : ObservableObject {
  private readonly OverlayEngine _engine;

  private string? _feedbackMessage;
  private bool _lastObservedEditMode;
  private (string DeviceName, int Width, int Height) _lastObservedMonitor;

  public SettingsViewModel(
      OverlayEngine engine,
      IDisplayMonitorService monitorService,
      IMaskSource maskSource,
      IConfigStore configStore,
      IUiPlatformService? platformService = null) {
    _engine = engine ?? throw new ArgumentNullException(nameof(engine));
    ArgumentNullException.ThrowIfNull(monitorService);
    ArgumentNullException.ThrowIfNull(maskSource);
    ArgumentNullException.ThrowIfNull(configStore);

    IUiPlatformService platform = platformService ?? new WpfUiPlatformService();

    About = new AboutViewModel();
    Profiles = new ProfileManagementViewModel(
        _engine.ProfileRepository,
        platform,
        () => _engine.IsEditMode,
        msg => FeedbackMessage = msg);
    AppSettings = new AppSettingsViewModel(
        _engine,
        monitorService,
        configStore,
        platform,
        msg => FeedbackMessage = msg);
    Editor = new OverlayEditorViewModel(
        _engine,
        maskSource,
        platform,
        () => BakedSummaryLayers,
        msg => FeedbackMessage = msg);

    EnterEditModeCommand = new RelayCommand(EnterEditMode);
    FocusLivePreviewCommand = new RelayCommand(() => RequestOpenLivePreview?.Invoke(this, EventArgs.Empty));
    CancelEditModeCommand = new RelayCommand(() => Editor.CancelEditMode());

    Editor.EditModeStateChanged += OnEditorEditModeStateChanged;
    Editor.RequestCloseLivePreview += OnEditorRequestCloseLivePreview;
    AppSettings.MonitorChanged += OnAppSettingsMonitorChanged;

    _engine.StateChanged += OnEngineStateChanged;
    _engine.BakedCompleted += OnEngineBakedCompleted;
    _engine.ProfileRepository.ProfilesChanged += OnRepositoryProfilesChanged;
    _engine.ProfileRepository.ActiveProfileChanged += OnRepositoryActiveProfileChanged;

    SyncAllFromEngine();
  }

  public event EventHandler? RequestOpenLivePreview;
  public event EventHandler? RequestCloseLivePreview;

  public ProfileManagementViewModel Profiles { get; }
  public AppSettingsViewModel AppSettings { get; }
  public OverlayEditorViewModel Editor { get; }
  public AboutViewModel About { get; }

  public ObservableCollection<LayerItemViewModel> BakedSummaryLayers { get; } = [];

  public RelayCommand EnterEditModeCommand { get; }
  public RelayCommand FocusLivePreviewCommand { get; }
  public RelayCommand CancelEditModeCommand { get; }

  public bool IsEditMode => _engine.IsEditMode;
  public bool IsBakedMode => !_engine.IsEditMode;

  public bool IsOverlayEnabled {
    get => _engine.IsOverlayEnabled;
    set {
      if (_engine.IsOverlayEnabled != value) {
        _engine.SetOverlayEnabled(value);
        OnPropertyChanged();
        Editor.InvalidatePreview();
      }
    }
  }

  public string EngineStatusText => _engine.StatusSummary;

  public string BakedManifestHeader {
    get {
      int total = BakedSummaryLayers.Count;
      int enabled = BakedSummaryLayers.Count(l => l.IsEnabled);
      return $"Saved Layer Manifest ({enabled}/{total} Baked)";
    }
  }

  public bool HasNoBakedLayers => BakedSummaryLayers.Count == 0;

  public string? FeedbackMessage {
    get => _feedbackMessage;
    private set {
      if (SetField(ref _feedbackMessage, value)) {
        OnPropertyChanged(nameof(HasFeedback));
      }
    }
  }

  public bool HasFeedback => !string.IsNullOrWhiteSpace(FeedbackMessage);

  public void EnterEditMode() {
    bool wasEditMode = _engine.IsEditMode;
    Editor.EnterEditMode();
    if (!wasEditMode) {
      _lastObservedEditMode = _engine.IsEditMode;
      NotifyModeProperties();
    }

    RequestOpenLivePreview?.Invoke(this, EventArgs.Empty);
  }

  public void Detach() {
    _engine.StateChanged -= OnEngineStateChanged;
    _engine.BakedCompleted -= OnEngineBakedCompleted;
    _engine.ProfileRepository.ProfilesChanged -= OnRepositoryProfilesChanged;
    _engine.ProfileRepository.ActiveProfileChanged -= OnRepositoryActiveProfileChanged;

    Editor.EditModeStateChanged -= OnEditorEditModeStateChanged;
    Editor.RequestCloseLivePreview -= OnEditorRequestCloseLivePreview;
    AppSettings.MonitorChanged -= OnAppSettingsMonitorChanged;
    Editor.Detach();
  }

  private void SyncAllFromEngine() {
    _lastObservedEditMode = _engine.IsEditMode;
    _lastObservedMonitor = GetMonitorSignature();

    Profiles.RefreshFromRepository();
    AppSettings.SyncFromEngine(refreshMonitorList: true);
    RebuildBakedSummaryLayers();
    Editor.RebuildEditLayerList(Editor.SelectedEditLayer?.Id);
    Editor.NotifyAllEditState();
    NotifyModeProperties();
  }

  private void RebuildBakedSummaryLayers() {
    BakedSummaryLayers.Clear();
    DimmingProfile saved = _engine.ActiveProfile;
    foreach (MaskRegionLayer layer in saved.Layers) {
      BakedSummaryLayers.Add(new LayerItemViewModel(
          layer,
          () => saved.GlobalDimmingStrength,
          () => saved.GlobalFeatherSizePx,
          () => saved.GlobalFeatherStrength,
          () => (_engine.ActiveMonitor.Width, _engine.ActiveMonitor.Height),
          () => { }));
    }

    OnPropertyChanged(nameof(BakedManifestHeader));
    OnPropertyChanged(nameof(HasNoBakedLayers));
  }

  private void RefreshMonitorScaleOnAllLayers() {
    foreach (LayerItemViewModel item in BakedSummaryLayers) {
      item.RefreshMonitorScaleBindings();
    }

    Editor.RefreshMonitorScaleBindings();
  }

  private void NotifyModeProperties() {
    OnPropertyChanged(nameof(IsEditMode));
    OnPropertyChanged(nameof(IsBakedMode));
    OnPropertyChanged(nameof(IsOverlayEnabled));
    OnPropertyChanged(nameof(EngineStatusText));
    OnPropertyChanged(nameof(BakedManifestHeader));
    OnPropertyChanged(nameof(HasNoBakedLayers));
    Profiles.RefreshEditModeState();
  }

  private (string DeviceName, int Width, int Height) GetMonitorSignature() {
    MonitorDescriptor monitor = _engine.ActiveMonitor;
    return (monitor.DeviceName, monitor.Width, monitor.Height);
  }

  private void OnEditorEditModeStateChanged(object? sender, EventArgs e) {
    _lastObservedEditMode = _engine.IsEditMode;
    RebuildBakedSummaryLayers();
    NotifyModeProperties();
  }

  private void OnEditorRequestCloseLivePreview(object? sender, EventArgs e) =>
      RequestCloseLivePreview?.Invoke(this, EventArgs.Empty);

  private void OnAppSettingsMonitorChanged(object? sender, EventArgs e) {
    _lastObservedMonitor = GetMonitorSignature();
    RefreshMonitorScaleOnAllLayers();
    OnPropertyChanged(nameof(EngineStatusText));
    Editor.InvalidatePreview();
  }

  private void OnRepositoryProfilesChanged(object? sender, EventArgs e) =>
      Profiles.RefreshFromRepository();

  private void OnRepositoryActiveProfileChanged(object? sender, DimmingProfile profile) {
    if (_lastObservedEditMode || _engine.IsEditMode) {
      Editor.HandleExternalProfileSwitch();
    }

    _lastObservedEditMode = false;
    Profiles.RefreshFromRepository();
    RebuildBakedSummaryLayers();
    Editor.RebuildEditLayerList(null);
    Editor.NotifyAllEditState();
    NotifyModeProperties();
    Editor.InvalidatePreview();
  }

  private void OnEngineStateChanged(object? sender, EventArgs e) {
    bool currentEditMode = _engine.IsEditMode;
    bool editModeChanged = _lastObservedEditMode != currentEditMode;
    if (editModeChanged) {
      _lastObservedEditMode = currentEditMode;
      if (!currentEditMode) {
        Editor.HandleExternalProfileSwitch();
      }

      RebuildBakedSummaryLayers();
      Editor.RebuildEditLayerList(Editor.SelectedEditLayer?.Id);
      Editor.NotifyAllEditState();
      NotifyModeProperties();
    }

    (string DeviceName, int Width, int Height) currentMonitor = GetMonitorSignature();
    bool monitorChanged = _lastObservedMonitor != currentMonitor;
    if (monitorChanged) {
      _lastObservedMonitor = currentMonitor;
      AppSettings.SyncFromEngine(refreshMonitorList: true);
      RefreshMonitorScaleOnAllLayers();
      Editor.InvalidatePreview();
    } else {
      AppSettings.SyncFromEngine(refreshMonitorList: false);
    }

    Editor.PreviewSettings.RefreshAll();
    OnPropertyChanged(nameof(IsOverlayEnabled));
    OnPropertyChanged(nameof(EngineStatusText));
  }

  private void OnEngineBakedCompleted(object? sender, EventArgs e) =>
      RequestCloseLivePreview?.Invoke(this, EventArgs.Empty);
}
