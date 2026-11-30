using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using OledShield.Abstractions;
using OledShield.Infrastructure;
using OledShield.Models;
using OledShield.Rendering;

namespace OledShield.UI.ViewModels;

/// <summary>
/// Dedicated ViewModel for <see cref="LivePreviewWindow"/> and <see cref="LivePreviewCanvas"/>,
/// owning Edit Mode layer CRUD, 20-step Undo/Redo history, preview background, and live monitor sync.
/// </summary>
public sealed class OverlayEditorViewModel : ObservableObject, ILivePreviewSurfaceHost {
  private readonly OverlayEngine _engine;
  private readonly IMaskSource _maskSource;
  private readonly IUiPlatformService _platform;
  private readonly Func<IReadOnlyList<LayerItemViewModel>> _getBakedLayers;
  private readonly Action<string?> _reportFeedback;
  private readonly EditHistoryManager _history = new();

  private LayerItemViewModel? _selectedEditLayer;

  public OverlayEditorViewModel(
      OverlayEngine engine,
      IMaskSource maskSource,
      IUiPlatformService platform,
      Func<IReadOnlyList<LayerItemViewModel>> getBakedLayers,
      Action<string?> reportFeedback) {
    _engine = engine ?? throw new ArgumentNullException(nameof(engine));
    _maskSource = maskSource ?? throw new ArgumentNullException(nameof(maskSource));
    _platform = platform ?? throw new ArgumentNullException(nameof(platform));
    _getBakedLayers = getBakedLayers ?? throw new ArgumentNullException(nameof(getBakedLayers));
    _reportFeedback = reportFeedback ?? throw new ArgumentNullException(nameof(reportFeedback));

    GlobalValues = new GlobalProfileValuesViewModel(
        () => CurrentProfileSource,
        () => _engine.WorkingEditProfile,
        RefreshInheritedLayerBindings,
        NotifyWorkspaceModified);

    PreviewSettings = new PreviewSettingsViewModel(_engine);

    _history.HistoryChanged += (_, _) => NotifyUndoProperties();

    BakeOverlayCommand = new RelayCommand(BakeOverlay);
    CancelEditModeCommand = new RelayCommand(CancelEditMode);
    LoadPreviewBackgroundCommand = new RelayCommand(BrowsePreviewBackground);
    ClearPreviewBackgroundCommand = new RelayCommand(ClearPreviewBackground, () => HasPreviewBackground);
    AddLayerFromFileCommand = new RelayCommand(AddLayerFromPngDialog);
    AddShapeLayerCommand = new RelayCommand(param => {
      if (param is GeometricShapeKind kind) {
        AddShapeLayer(kind);
      } else if (param is string s && Enum.TryParse(s, out GeometricShapeKind parsed)) {
        AddShapeLayer(parsed);
      }
    });
    ToggleAllLayerCardsCommand = new RelayCommand(ToggleAllLayerCards, () => EditLayers.Count > 0);
    UndoEditCommand = new RelayCommand(UndoEdit, () => CanUndoEdit);
    RedoEditCommand = new RelayCommand(RedoEdit, () => CanRedoEdit);
  }

  public event EventHandler? PreviewInvalidated;
  public event EventHandler? EditModeStateChanged;
  public event EventHandler? RequestCloseLivePreview;

  public GlobalProfileValuesViewModel GlobalValues { get; }
  public PreviewSettingsViewModel PreviewSettings { get; }
  public ObservableCollection<LayerItemViewModel> EditLayers { get; } = [];

  public RelayCommand BakeOverlayCommand { get; }
  public RelayCommand CancelEditModeCommand { get; }
  public RelayCommand LoadPreviewBackgroundCommand { get; }
  public RelayCommand ClearPreviewBackgroundCommand { get; }
  public RelayCommand AddLayerFromFileCommand { get; }
  public RelayCommand AddShapeLayerCommand { get; }
  public RelayCommand ToggleAllLayerCardsCommand { get; }
  public RelayCommand UndoEditCommand { get; }
  public RelayCommand RedoEditCommand { get; }

  public bool IsEditMode => _engine.IsEditMode;
  public bool ConstrainMasksToPreviewBounds => _engine.Config.ConstrainMasksToPreviewBounds;

  public IReadOnlyList<LayerItemViewModel> DisplayLayers => IsEditMode ? EditLayers : _getBakedLayers();

  public bool HasNoEditLayers => EditLayers.Count == 0;

  public string ToggleAllLayerCardsLabel =>
      EditLayers.Any(l => l.IsSettingsExpanded) ? "▴ Collapse All" : "▾ Expand All";

  public bool CanUndoEdit => IsEditMode && _history.CanUndo;
  public bool CanRedoEdit => IsEditMode && _history.CanRedo;
  public int UndoHistoryCount => _history.UndoCount;
  public int RedoHistoryCount => _history.RedoCount;
  public string UndoButtonTooltip => CanUndoEdit ? $"Undo (Ctrl+Z) — {_history.UndoCount}/{EditHistoryManager.MaxHistory}" : "Undo (Ctrl+Z)";
  public string RedoButtonTooltip => CanRedoEdit ? $"Redo (Ctrl+Y) — {_history.RedoCount}/{EditHistoryManager.MaxHistory}" : "Redo (Ctrl+Y)";

  public double CurrentGlobalDimmingFraction => CurrentProfileSource.GlobalDimmingStrength;
  public double CurrentGlobalFeatherStrengthFraction => CurrentProfileSource.GlobalFeatherStrength;
  public int ActiveMonitorWidth => _engine.ActiveMonitor.Width;
  public int ActiveMonitorHeight => _engine.ActiveMonitor.Height;

  public bool ShowUnbakedOnMonitor {
    get => _engine.ShowUnbakedOnMonitor;
    set {
      if (_engine.ShowUnbakedOnMonitor != value) {
        _engine.SetShowUnbakedOnMonitor(value);
        OnPropertyChanged();
      }
    }
  }

  public string? PreviewBackgroundImagePath => CurrentProfileSource.PreviewBackgroundImagePath;
  public bool HasPreviewBackground => !string.IsNullOrWhiteSpace(PreviewBackgroundImagePath);

  public LayerItemViewModel? SelectedEditLayer {
    get => _selectedEditLayer;
    set {
      if (ReferenceEquals(_selectedEditLayer, value)) {
        return;
      }

      if (_selectedEditLayer is not null) {
        _selectedEditLayer.IsSelected = false;
      }

      _selectedEditLayer = value;

      if (_selectedEditLayer is not null) {
        _selectedEditLayer.IsSelected = true;
      }

      _history.UpdateCurrentSelection(_selectedEditLayer?.Id);
      OnPropertyChanged();
      InvalidatePreview();
    }
  }

  private DimmingProfile CurrentProfileSource =>
      (_engine.IsEditMode ? _engine.WorkingEditProfile : null) ?? _engine.ActiveProfile;

  public string ResolveLayerFilePath(string storedPath) => _engine.ResolveLayerPath(storedPath);

  public void EnterEditMode() {
    _reportFeedback(null);
    if (!_engine.IsEditMode) {
      DimmingProfile editProfile = _engine.EnterEditMode();
      RebuildEditLayerList(SelectedEditLayer?.Id);
      _history.Reset(editProfile, SelectedEditLayer?.Id);
      NotifyAllEditState();
      InvalidatePreview();
    }
  }

  public void BakeOverlay() {
    bool ok = _engine.BakeAndExitEditMode();
    _history.Clear();

    RequestCloseLivePreview?.Invoke(this, EventArgs.Empty);

    RebuildEditLayerList(SelectedEditLayer?.Id);
    NotifyAllEditState();
    EditModeStateChanged?.Invoke(this, EventArgs.Empty);
    InvalidatePreview();

    string activeName = _engine.ActiveProfile.Name;
    _reportFeedback(ok
        ? (_engine.ActiveProfile.UseIndependentLayers
            ? $"Saved profile '{activeName}' in Independent Layers Mode ({_engine.IndependentLayerCount} live layer(s) with hover reveal)."
            : $"Saved & baked profile '{activeName}' into baked_overlay.png and unloaded editing buffers.")
        : $"Saved with warnings: {_engine.LastBakeWarning}");
  }

  public void CancelEditMode() {
    _history.Clear();
    if (!_engine.IsEditMode) {
      RequestCloseLivePreview?.Invoke(this, EventArgs.Empty);
      return;
    }

    _engine.CancelEditMode();
    RequestCloseLivePreview?.Invoke(this, EventArgs.Empty);

    _reportFeedback("Edit Mode cancelled — unsaved changes discarded and previous baked overlay restored.");
    RebuildEditLayerList(SelectedEditLayer?.Id);
    NotifyAllEditState();
    EditModeStateChanged?.Invoke(this, EventArgs.Empty);
    InvalidatePreview();
  }

  public void HandleExternalProfileSwitch() {
    _history.Clear();
    RequestCloseLivePreview?.Invoke(this, EventArgs.Empty);
  }

  public void SetPreviewBackgroundPath(string? filePath) {
    try {
      string activeName = _engine.ActiveProfile.Name;
      string? storedRelPath = _engine.ProfileRepository.ImportPreviewBackgroundIntoProfile(activeName, filePath);

      if (_engine.WorkingEditProfile is not null) {
        _engine.WorkingEditProfile.PreviewBackgroundImagePath = storedRelPath;
      }

      _engine.ActiveProfile.PreviewBackgroundImagePath = storedRelPath;
      _engine.SaveActiveProfileMetadata();

      OnPropertyChanged(nameof(PreviewBackgroundImagePath));
      OnPropertyChanged(nameof(HasPreviewBackground));
      ClearPreviewBackgroundCommand.RaiseCanExecuteChanged();
      InvalidatePreview();
    } catch (Exception ex) {
      _reportFeedback($"Could not set preview background: {ex.Message}");
    }
  }

  public void BeginUndoBatch() {
    if (!_engine.IsEditMode) {
      return;
    }

    _history.BeginBatch();
  }

  public void EndUndoBatch() {
    if (!_engine.IsEditMode) {
      return;
    }

    _history.EndBatch(_engine.WorkingEditProfile, SelectedEditLayer?.Id);
  }

  public void UndoEdit() {
    if (!_engine.IsEditMode || _engine.WorkingEditProfile is null) {
      return;
    }

    if (_history.TryUndo(_engine.WorkingEditProfile, SelectedEditLayer?.Id, out EditHistoryManager.Snapshot? snapshot) &&
        snapshot is not null) {
      RestoreEditSnapshot(snapshot);
    }
  }

  public void RedoEdit() {
    if (!_engine.IsEditMode || _engine.WorkingEditProfile is null) {
      return;
    }

    if (_history.TryRedo(_engine.WorkingEditProfile, SelectedEditLayer?.Id, out EditHistoryManager.Snapshot? snapshot) &&
        snapshot is not null) {
      RestoreEditSnapshot(snapshot);
    }
  }

  public void AddShapeLayer(GeometricShapeKind kind) {
    if (_engine.WorkingEditProfile is null) {
      return;
    }

    try {
      string profileMasksDir = _engine.ProfileRepository.GetMasksDirectory(_engine.ActiveProfile.Name);
      string relPath = GeometricShapeGenerator.EnsureShapeMaskFile(profileMasksDir, kind, out int w, out int h);
      GeometricShapeGenerator.ShapeSpec spec = GeometricShapeGenerator.GetSpec(kind);

      int monW = ActiveMonitorWidth;
      int monH = ActiveMonitorHeight;
      int offsetX = Math.Max(0, (monW - w) / 2);
      int offsetY = Math.Max(0, (monH - h) / 2);

      Dictionary<Guid, bool> expandedStates = CaptureExpandedStates();
      MaskRegionLayer layer = CreateDefaultEditLayer(
          _engine.WorkingEditProfile,
          spec.DefaultLayerName,
          relPath,
          offsetX,
          offsetY,
          monW,
          monH,
          w,
          h,
          isGeometricShape: true);

      _engine.WorkingEditProfile.Layers.Insert(0, layer);
      RebuildEditLayerList(layer.Id, expandedStates);
      NotifyWorkspaceModified();
    } catch (Exception ex) {
      _reportFeedback($"Could not add shape layer: {ex.Message}");
    }
  }

  public void MoveEditLayer(int fromIndex, int toIndex) {
    if (_engine.WorkingEditProfile is null) {
      return;
    }

    int count = Math.Min(EditLayers.Count, _engine.WorkingEditProfile.Layers.Count);
    if (fromIndex < 0 || fromIndex >= count || toIndex < 0 || toIndex >= count || fromIndex == toIndex) {
      return;
    }

    if (EditLayers[fromIndex].IsLocked) {
      return;
    }

    MaskRegionLayer item = _engine.WorkingEditProfile.Layers[fromIndex];
    _engine.WorkingEditProfile.Layers.RemoveAt(fromIndex);
    _engine.WorkingEditProfile.Layers.Insert(toIndex, item);

    EditLayers.Move(fromIndex, toIndex);
    NotifyWorkspaceModified();
  }

  public void RemoveLayer(LayerItemViewModel layer) {
    if (_engine.WorkingEditProfile is null || layer.IsLocked) {
      return;
    }

    int idx = EditLayers.IndexOf(layer);
    if (idx < 0) {
      return;
    }

    bool wasSelected = ReferenceEquals(SelectedEditLayer, layer);
    layer.PropertyChanged -= OnEditLayerItemPropertyChanged;
    _engine.WorkingEditProfile.Layers.RemoveAll(l => l.Id == layer.Id);
    EditLayers.RemoveAt(idx);

    OnPropertyChanged(nameof(HasNoEditLayers));
    OnPropertyChanged(nameof(ToggleAllLayerCardsLabel));
    ToggleAllLayerCardsCommand.RaiseCanExecuteChanged();

    if (wasSelected) {
      SelectedEditLayer = EditLayers.Count > 0
          ? EditLayers[Math.Clamp(idx, 0, EditLayers.Count - 1)]
          : null;
    }

    NotifyWorkspaceModified();
  }

  public void NotifyInteractiveDragChanged() {
    if (_history.IsRestoring) {
      return;
    }

    _engine.NotifyEditWorkspaceChanged(notifyStateChanged: false);
    InvalidatePreview();
  }

  public void RebuildEditLayerList(
      Guid? preferredSelectedId,
      IReadOnlyDictionary<Guid, bool>? preservedExpandedStates = null) {
    if (_selectedEditLayer is not null) {
      _selectedEditLayer.IsSelected = false;
      _selectedEditLayer = null;
    }

    ClearEditLayerSubscriptions();
    EditLayers.Clear();

    if (_engine.WorkingEditProfile is { } editProfile) {
      foreach (MaskRegionLayer layer in editProfile.Layers) {
        var vm = new LayerItemViewModel(
            layer,
            () => editProfile.GlobalDimmingStrength,
            () => editProfile.GlobalFeatherSizePx,
            () => editProfile.GlobalFeatherStrength,
            () => (ActiveMonitorWidth, ActiveMonitorHeight),
            NotifyWorkspaceModified,
            RemoveLayer,
            () => _engine.Config.ConstrainMasksToPreviewBounds);

        vm.IsSettingsExpanded = preservedExpandedStates is not null && preservedExpandedStates.TryGetValue(layer.Id, out bool isExp)
            ? isExp
            : _engine.Config.ExpandLayerCardsOnPreviewOpen;
        vm.PropertyChanged += OnEditLayerItemPropertyChanged;

        EditLayers.Add(vm);
      }
    }

    OnPropertyChanged(nameof(HasNoEditLayers));
    OnPropertyChanged(nameof(ToggleAllLayerCardsLabel));
    ToggleAllLayerCardsCommand.RaiseCanExecuteChanged();
    SelectedEditLayer = EditLayers.FirstOrDefault(l => l.Id == preferredSelectedId)
        ?? EditLayers.FirstOrDefault();
  }

  public void RefreshMonitorScaleBindings() {
    foreach (LayerItemViewModel item in EditLayers) {
      item.RefreshMonitorScaleBindings();
    }
  }

  public void NotifyAllEditState() {
    OnPropertyChanged(nameof(IsEditMode));
    OnPropertyChanged(nameof(DisplayLayers));
    OnPropertyChanged(nameof(HasNoEditLayers));
    OnPropertyChanged(nameof(ShowUnbakedOnMonitor));
    OnPropertyChanged(nameof(PreviewBackgroundImagePath));
    OnPropertyChanged(nameof(HasPreviewBackground));
    ClearPreviewBackgroundCommand.RaiseCanExecuteChanged();
    GlobalValues.RefreshAll();
    PreviewSettings.RefreshAll();
    NotifyUndoProperties();
  }

  public void InvalidatePreview() => PreviewInvalidated?.Invoke(this, EventArgs.Empty);

  public void Detach() {
    ClearEditLayerSubscriptions();
    _history.Clear();
  }

  private void ClearEditLayerSubscriptions() {
    foreach (LayerItemViewModel existing in EditLayers) {
      existing.PropertyChanged -= OnEditLayerItemPropertyChanged;
    }
  }

  private void BrowsePreviewBackground() {
    string? initialDir = null;
    if (!string.IsNullOrWhiteSpace(PreviewBackgroundImagePath)) {
      initialDir = Path.GetDirectoryName(ResolveLayerFilePath(PreviewBackgroundImagePath));
    }

    string? selected = _platform.PickPreviewBackgroundImage(initialDir);
    if (!string.IsNullOrWhiteSpace(selected)) {
      SetPreviewBackgroundPath(selected);
    }
  }

  private void ClearPreviewBackground() => SetPreviewBackgroundPath(null);

  private void AddLayerFromPngDialog() {
    if (_engine.WorkingEditProfile is null) {
      return;
    }

    try {
      string activeName = _engine.ActiveProfile.Name;
      string profileMasksDir = _engine.ProfileRepository.GetMasksDirectory(activeName);
      string[]? files = _platform.PickMaskPngFiles(activeName, profileMasksDir);
      if (files is null || files.Length == 0) {
        return;
      }

      int monW = ActiveMonitorWidth;
      int monH = ActiveMonitorHeight;
      MaskRegionLayer? firstAdded = null;
      Dictionary<Guid, bool> expandedStates = CaptureExpandedStates();

      for (int i = files.Length - 1; i >= 0; i--) {
        string file = files[i];
        string storedRelPath = _engine.ProfileRepository.ImportMaskIntoProfile(activeName, file);
        string resolvedFullPath = ResolveLayerFilePath(storedRelPath);
        (int w, int h) = TryInspectDimensions(resolvedFullPath);

        MaskRegionLayer layer = CreateDefaultEditLayer(
            _engine.WorkingEditProfile,
            Path.GetFileNameWithoutExtension(file),
            storedRelPath,
            0,
            0,
            monW,
            monH,
            w,
            h,
            isGeometricShape: false);

        _engine.WorkingEditProfile.Layers.Insert(0, layer);
        firstAdded = layer;
      }

      RebuildEditLayerList(firstAdded?.Id, expandedStates);
      NotifyWorkspaceModified();
    } catch (Exception ex) {
      _reportFeedback($"Could not import PNG mask: {ex.Message}");
    }
  }

  private static MaskRegionLayer CreateDefaultEditLayer(
      DimmingProfile editProfile,
      string name,
      string relPath,
      int offsetX,
      int offsetY,
      int monitorWidth,
      int monitorHeight,
      int imageWidth,
      int imageHeight,
      bool isGeometricShape) => new() {
        Id = Guid.NewGuid(),
        Name = name,
        PngFilePath = relPath,
        ChannelMode = MaskChannelMode.AlphaChannel,
        IsEnabled = true,
        IsGeometricShape = isGeometricShape,
        OffsetX = offsetX,
        OffsetY = offsetY,
        ReferenceMonitorWidth = monitorWidth,
        ReferenceMonitorHeight = monitorHeight,
        CachedImageWidth = imageWidth,
        CachedImageHeight = imageHeight,
        ScaleX = 1.0,
        ScaleY = 1.0,
        DimmingStrength = editProfile.GlobalDimmingStrength,
        FeatherSizePx = editProfile.GlobalFeatherSizePx,
        FeatherStrength = editProfile.GlobalFeatherStrength
      };

  private Dictionary<Guid, bool> CaptureExpandedStates() {
    var states = new Dictionary<Guid, bool>(EditLayers.Count);
    foreach (LayerItemViewModel layer in EditLayers) {
      states[layer.Id] = layer.IsSettingsExpanded;
    }

    return states;
  }

  private void RestoreEditSnapshot(EditHistoryManager.Snapshot snapshot) {
    if (_engine.WorkingEditProfile is null) {
      return;
    }

    _history.RunRestore(() => {
      Dictionary<Guid, bool> expandedStates = CaptureExpandedStates();
      EditHistoryManager.ApplyEditableFields(snapshot.Profile, _engine.WorkingEditProfile);
      RebuildEditLayerList(snapshot.SelectedLayerId, expandedStates);
      GlobalValues.RefreshAll();
      OnPropertyChanged(nameof(HasNoEditLayers));
      _engine.NotifyEditWorkspaceChanged();
      InvalidatePreview();
    });
  }

  private void NotifyUndoProperties() {
    OnPropertyChanged(nameof(CanUndoEdit));
    OnPropertyChanged(nameof(CanRedoEdit));
    OnPropertyChanged(nameof(UndoHistoryCount));
    OnPropertyChanged(nameof(RedoHistoryCount));
    OnPropertyChanged(nameof(UndoButtonTooltip));
    OnPropertyChanged(nameof(RedoButtonTooltip));
    UndoEditCommand.RaiseCanExecuteChanged();
    RedoEditCommand.RaiseCanExecuteChanged();
  }

  private void ToggleAllLayerCards() {
    bool shouldExpand = !EditLayers.Any(l => l.IsSettingsExpanded);
    foreach (LayerItemViewModel layer in EditLayers) {
      layer.IsSettingsExpanded = shouldExpand;
    }

    OnPropertyChanged(nameof(ToggleAllLayerCardsLabel));
  }

  private void OnEditLayerItemPropertyChanged(object? sender, PropertyChangedEventArgs e) {
    if (e.PropertyName == nameof(LayerItemViewModel.IsSettingsExpanded)) {
      OnPropertyChanged(nameof(ToggleAllLayerCardsLabel));
    }
  }

  private void RefreshInheritedLayerBindings() {
    foreach (LayerItemViewModel item in EditLayers) {
      item.RefreshInheritedBindings();
    }
  }

  private void NotifyWorkspaceModified() {
    if (_history.IsRestoring) {
      return;
    }

    if (!_history.IsInBatch && _engine.WorkingEditProfile is not null) {
      _history.CommitIfChanged(_engine.WorkingEditProfile, SelectedEditLayer?.Id);
    }

    _engine.NotifyEditWorkspaceChanged();
    InvalidatePreview();
  }

  private (int Width, int Height) TryInspectDimensions(string filePath) {
    try {
      MaskImageInfo info = _maskSource.InspectImage(filePath);
      return (info.Width, info.Height);
    } catch {
      return (0, 0);
    }
  }
}
