using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Win32;
using OledHelper.Abstractions;
using OledHelper.Infrastructure;
using OledHelper.Models;
using OledHelper.Rendering;

namespace OledHelper.UI;

public sealed record OptionItem<T>(T Value, string Label);
public sealed record MonitorChoice(string DeviceName, string Label, MonitorDescriptor? Descriptor);

/// <summary>
/// Presentation ViewModel driving both the Baked Runtime View and Edit Mode View of <see cref="SettingsWindow"/>,
/// as well as coordinating the separate toggleable <see cref="LivePreviewWindow"/>.
/// </summary>
public sealed class SettingsViewModel : INotifyPropertyChanged
{
    private readonly OverlayEngine _engine;
    private readonly IDisplayMonitorService _monitorService;
    private readonly IMaskSource _maskSource;
    private readonly IConfigStore _configStore;

    private MonitorChoice? _selectedMonitor;
    private LayerItemViewModel? _selectedEditLayer;
    private HotkeyBinding _toggleHotkey = HotkeyBinding.DefaultToggle;
    private bool _isCapturingHotkey;
    private bool _isLivePreviewOpen;
    private bool _isSettingsPopupOpen;
    private string? _feedbackMessage;
    private bool _suppressWorkspaceCallback;

    public SettingsViewModel(
        OverlayEngine engine,
        IDisplayMonitorService monitorService,
        IMaskSource maskSource,
        IConfigStore configStore)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _monitorService = monitorService ?? throw new ArgumentNullException(nameof(monitorService));
        _maskSource = maskSource ?? throw new ArgumentNullException(nameof(maskSource));
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));

        ChannelModes =
        [
            new(MaskChannelMode.Auto, "Auto (Alpha or Luminance)"),
            new(MaskChannelMode.AlphaChannel, "Alpha Channel Only"),
            new(MaskChannelMode.LuminanceWhiteDims, "Luminance (White = Dim)"),
            new(MaskChannelMode.LuminanceBlackDims, "Luminance (Black = Dim)")
        ];

        EnterEditModeCommand = new RelayCommand(EnterEditMode);
        BakeOverlayCommand = new RelayCommand(BakeOverlay);
        CancelEditModeCommand = new RelayCommand(CancelEditMode);
        ToggleLivePreviewCommand = new RelayCommand(() => RequestLivePreviewToggle?.Invoke(this, EventArgs.Empty));
        OpenSettingsPopupCommand = new RelayCommand(() => IsSettingsPopupOpen = true);
        CloseSettingsPopupCommand = new RelayCommand(() => IsSettingsPopupOpen = false);

        LoadPreviewBackgroundCommand = new RelayCommand(BrowsePreviewBackground);
        ClearPreviewBackgroundCommand = new RelayCommand(ClearPreviewBackground, () => HasPreviewBackground);

        AddLayerFromFileCommand = new RelayCommand(AddLayerFromPngDialog);
        GenerateSampleLayerCommand = new RelayCommand(GenerateSampleLayerDialog);
        LoadSelectedLayerPngCommand = new RelayCommand(LoadPngIntoSelectedLayer, () => SelectedEditLayer is not null);
        MoveLayerUpCommand = new RelayCommand(MoveSelectedLayerUp, () => SelectedEditLayer is not null);
        MoveLayerDownCommand = new RelayCommand(MoveSelectedLayerDown, () => SelectedEditLayer is not null);
        RemoveLayerCommand = new RelayCommand(RemoveSelectedLayer, () => SelectedEditLayer is not null);

        SetDimGlobalCommand = new RelayCommand(() => { if (SelectedEditLayer is not null) SelectedEditLayer.OverrideDimming = false; });
        SetDimOverrideCommand = new RelayCommand(() => { if (SelectedEditLayer is not null) SelectedEditLayer.OverrideDimming = true; });
        SetFeatherGlobalCommand = new RelayCommand(() => { if (SelectedEditLayer is not null) SelectedEditLayer.OverrideFeather = false; });
        SetFeatherOverrideCommand = new RelayCommand(() => { if (SelectedEditLayer is not null) SelectedEditLayer.OverrideFeather = true; });

        RefreshMonitorsCommand = new RelayCommand(RefreshMonitors);
        BeginCaptureHotkeyCommand = new RelayCommand(() => IsCapturingHotkey = !IsCapturingHotkey);
        ClearHotkeyCommand = new RelayCommand(() => ApplyHotkeyNow(HotkeyBinding.Empty));
        ResetDefaultHotkeyCommand = new RelayCommand(() => ApplyHotkeyNow(HotkeyBinding.DefaultToggle));

        _engine.StateChanged += OnEngineStateChanged;
        _engine.BakedCompleted += OnEngineBakedCompleted;

        SyncAllFromEngine();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? PreviewInvalidated;
    public event EventHandler? RequestLivePreviewToggle;
    public event EventHandler? RequestCloseLivePreview;

    public ObservableCollection<MonitorChoice> AvailableMonitors { get; } = [];
    public ObservableCollection<LayerItemViewModel> BakedSummaryLayers { get; } = [];
    public ObservableCollection<LayerItemViewModel> EditLayers { get; } = [];
    public IReadOnlyList<OptionItem<MaskChannelMode>> ChannelModes { get; }

    public RelayCommand EnterEditModeCommand { get; }
    public RelayCommand BakeOverlayCommand { get; }
    public RelayCommand CancelEditModeCommand { get; }
    public RelayCommand ToggleLivePreviewCommand { get; }
    public RelayCommand OpenSettingsPopupCommand { get; }
    public RelayCommand CloseSettingsPopupCommand { get; }
    public RelayCommand LoadPreviewBackgroundCommand { get; }
    public RelayCommand ClearPreviewBackgroundCommand { get; }

    public RelayCommand AddLayerFromFileCommand { get; }
    public RelayCommand GenerateSampleLayerCommand { get; }
    public RelayCommand LoadSelectedLayerPngCommand { get; }
    public RelayCommand MoveLayerUpCommand { get; }
    public RelayCommand MoveLayerDownCommand { get; }
    public RelayCommand RemoveLayerCommand { get; }

    public RelayCommand SetDimGlobalCommand { get; }
    public RelayCommand SetDimOverrideCommand { get; }
    public RelayCommand SetFeatherGlobalCommand { get; }
    public RelayCommand SetFeatherOverrideCommand { get; }

    public RelayCommand RefreshMonitorsCommand { get; }
    public RelayCommand BeginCaptureHotkeyCommand { get; }
    public RelayCommand ClearHotkeyCommand { get; }
    public RelayCommand ResetDefaultHotkeyCommand { get; }

    public bool IsEditMode => _engine.IsEditMode;
    public bool IsBakedMode => !_engine.IsEditMode;

    public bool IsOverlayEnabled
    {
        get => _engine.IsOverlayEnabled;
        set
        {
            if (_engine.IsOverlayEnabled != value)
            {
                _engine.SetOverlayEnabled(value);
                OnPropertyChanged();
                OnPropertyChanged(nameof(LivePreviewHintText));
                RaisePreviewInvalidated();
            }
        }
    }

    public bool StartMinimizedToTray
    {
        get => _engine.Config.StartMinimizedToTray;
        set
        {
            if (_engine.Config.StartMinimizedToTray != value)
            {
                _engine.Config.StartMinimizedToTray = value;
                _engine.SaveConfigState();
                OnPropertyChanged();
            }
        }
    }

    public bool MinimizeToTrayOnClose
    {
        get => _engine.Config.MinimizeToTrayOnClose;
        set
        {
            if (_engine.Config.MinimizeToTrayOnClose != value)
            {
                _engine.Config.MinimizeToTrayOnClose = value;
                _engine.SaveConfigState();
                OnPropertyChanged();
                OnPropertyChanged(nameof(CloseWindowButtonLabel));
            }
        }
    }

    public string CloseWindowButtonLabel => MinimizeToTrayOnClose ? "Close to Tray" : "Exit";

    public bool IsSettingsPopupOpen
    {
        get => _isSettingsPopupOpen;
        set
        {
            if (SetField(ref _isSettingsPopupOpen, value) && !value)
            {
                IsCapturingHotkey = false;
            }
        }
    }

    public string ActiveMonitorCompactLabel =>
        $"{_engine.ActiveMonitor.FriendlyName} ({_engine.ActiveMonitor.Width}×{_engine.ActiveMonitor.Height})";

    public string ActiveHotkeyBadgeLabel => $"Hotkey: {_toggleHotkey.ToDisplayString()}";

    public bool ShowUnbakedOnMonitor
    {
        get => _engine.ShowUnbakedOnMonitor;
        set
        {
            if (_engine.ShowUnbakedOnMonitor != value)
            {
                _engine.SetShowUnbakedOnMonitor(value);
                OnPropertyChanged();
            }
        }
    }

    public bool IsLivePreviewOpen
    {
        get => _isLivePreviewOpen;
        set
        {
            if (SetField(ref _isLivePreviewOpen, value))
            {
                OnPropertyChanged(nameof(LivePreviewButtonLabel));
            }
        }
    }

    public string LivePreviewButtonLabel => IsLivePreviewOpen ? "Close Live Preview" : "Open Live Preview";

    public string? PreviewBackgroundImagePath => _engine.Config.PreviewBackgroundImagePath;
    public bool HasPreviewBackground => !string.IsNullOrWhiteSpace(PreviewBackgroundImagePath);

    public string PreviewBackgroundDisplayLabel =>
        string.IsNullOrWhiteSpace(PreviewBackgroundImagePath)
            ? "(None — Alignment Grid)"
            : Path.GetFileName(PreviewBackgroundImagePath);

    public void SetPreviewBackgroundPath(string? filePath)
    {
        string? normalized = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetFullPath(filePath);
        if (string.Equals(_engine.Config.PreviewBackgroundImagePath, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _engine.Config.PreviewBackgroundImagePath = normalized;
        _engine.SaveConfigState();
        OnPropertyChanged(nameof(PreviewBackgroundImagePath));
        OnPropertyChanged(nameof(HasPreviewBackground));
        OnPropertyChanged(nameof(PreviewBackgroundDisplayLabel));
        ClearPreviewBackgroundCommand.RaiseCanExecuteChanged();
        RaisePreviewInvalidated();
    }

    public MonitorChoice? SelectedMonitor
    {
        get => _selectedMonitor;
        set
        {
            if (SetField(ref _selectedMonitor, value) && value is not null && !_suppressWorkspaceCallback)
            {
                _engine.UpdateRuntimeSystemSettings(value.DeviceName, _toggleHotkey);
                RefreshMonitorScaleOnAllLayers();
                OnPropertyChanged(nameof(ActiveMonitorWidth));
                OnPropertyChanged(nameof(ActiveMonitorHeight));
                OnPropertyChanged(nameof(ActiveMonitorCompactLabel));
                OnPropertyChanged(nameof(MonitorGridDimensionsLabel));
                OnPropertyChanged(nameof(EngineStatusText));
                OnPropertyChanged(nameof(RuntimeMemoryBannerTitle));
                OnPropertyChanged(nameof(RuntimeMemoryBannerSubtitle));
                RaisePreviewInvalidated();
            }
        }
    }

    public int ActiveMonitorWidth => _engine.ActiveMonitor.Width;
    public int ActiveMonitorHeight => _engine.ActiveMonitor.Height;
    public string MonitorGridDimensionsLabel => $"{ActiveMonitorWidth}×{ActiveMonitorHeight} Physical px";

    public string LivePreviewHintText
    {
        get
        {
            string modePart = IsEditMode
                ? "Drag any PNG layer on the grid to align X/Y"
                : "Read-only Baked View — Click 'Edit Overlay' in Settings to drag layers";

            return IsOverlayEnabled
                ? modePart
                : $"{modePart} (Physical screen overlay is paused)";
        }
    }

    public IReadOnlyList<LayerItemViewModel> DisplayLayers => IsEditMode ? EditLayers : BakedSummaryLayers;

    public double CurrentGlobalDimmingFraction => CurrentProfileSource.GlobalDimmingStrength;
    public int CurrentGlobalFeatherSizePx => CurrentProfileSource.GlobalFeatherSizePx;
    public double CurrentGlobalFeatherStrengthFraction => CurrentProfileSource.GlobalFeatherStrength;

    private DimmingProfile CurrentProfileSource =>
        (_engine.IsEditMode ? _engine.WorkingEditProfile : null) ?? _engine.ActiveProfile;

    // --- Global Baseline Controls ---

    public int EditGlobalDimmingPercent
    {
        get => (int)Math.Round(CurrentProfileSource.GlobalDimmingStrength * 100.0);
        set
        {
            if (_engine.WorkingEditProfile is null) return;
            int clamped = Math.Clamp(value, 0, 100);
            if (clamped == EditGlobalDimmingPercent) return;
            _engine.WorkingEditProfile.GlobalDimmingStrength = clamped / 100.0;
            OnPropertyChanged();
            OnPropertyChanged(nameof(GlobalDimmingSummaryText));
            RefreshInheritedLayerBindings();
            NotifyWorkspaceModified();
        }
    }

    public int EditGlobalFeatherSizePx
    {
        get => CurrentProfileSource.GlobalFeatherSizePx;
        set
        {
            if (_engine.WorkingEditProfile is null) return;
            int clamped = Math.Clamp(value, 0, 200);
            if (clamped == EditGlobalFeatherSizePx) return;
            _engine.WorkingEditProfile.GlobalFeatherSizePx = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(GlobalFeatherSizeSummaryText));
            RefreshInheritedLayerBindings();
            NotifyWorkspaceModified();
        }
    }

    public int EditGlobalFeatherStrengthPercent
    {
        get => (int)Math.Round(CurrentProfileSource.GlobalFeatherStrength * 100.0);
        set
        {
            if (_engine.WorkingEditProfile is null) return;
            int clamped = Math.Clamp(value, 0, 100);
            if (clamped == EditGlobalFeatherStrengthPercent) return;
            _engine.WorkingEditProfile.GlobalFeatherStrength = clamped / 100.0;
            OnPropertyChanged();
            OnPropertyChanged(nameof(GlobalFeatherStrengthSummaryText));
            RefreshInheritedLayerBindings();
            NotifyWorkspaceModified();
        }
    }

    public string GlobalDimmingSummaryText => $"{EditGlobalDimmingPercent}%";
    public string GlobalFeatherSizeSummaryText => $"{EditGlobalFeatherSizePx} px";
    public string GlobalFeatherStrengthSummaryText => $"{EditGlobalFeatherStrengthPercent}%";

    // --- Baked Runtime Telemetry & Manifest ---

    public string EngineStatusText => _engine.StatusSummary;

    public string RuntimeMemoryBannerTitle => _engine.HasBakedTexture
        ? "Baked Single-Texture Runtime Active"
        : "No Overlay Texture Baked Yet";

    public string RuntimeMemoryBannerSubtitle => _engine.HasBakedTexture
        ? $"Rendering 1 flattened {ActiveMonitorWidth}×{ActiveMonitorHeight} R16G16B16A16_FLOAT GPU texture • {_engine.LoadedEditLayerBitmapCount} source layer buffers in memory."
        : "Click '✎ Edit Overlay' above to add PNG region layers, position them, and click 'Bake Overlay'.";

    public string BakedManifestHeader
    {
        get
        {
            int total = BakedSummaryLayers.Count;
            int enabled = BakedSummaryLayers.Count(l => l.IsEnabled);
            return $"Saved Layer Manifest ({enabled}/{total} Baked)";
        }
    }

    public bool HasNoBakedLayers => BakedSummaryLayers.Count == 0;

    // --- Edit Mode Selected Layer Inspector ---

    public LayerItemViewModel? SelectedEditLayer
    {
        get => _selectedEditLayer;
        set
        {
            if (SetField(ref _selectedEditLayer, value))
            {
                OnPropertyChanged(nameof(HasSelectedEditLayer));
                OnPropertyChanged(nameof(SelectedLayerChannelOption));
                LoadSelectedLayerPngCommand.RaiseCanExecuteChanged();
                MoveLayerUpCommand.RaiseCanExecuteChanged();
                MoveLayerDownCommand.RaiseCanExecuteChanged();
                RemoveLayerCommand.RaiseCanExecuteChanged();
                RaisePreviewInvalidated();
            }
        }
    }

    public bool HasSelectedEditLayer => SelectedEditLayer is not null;

    public OptionItem<MaskChannelMode>? SelectedLayerChannelOption
    {
        get => SelectedEditLayer is null
            ? ChannelModes[0]
            : ChannelModes.FirstOrDefault(c => c.Value == SelectedEditLayer.ChannelMode) ?? ChannelModes[0];
        set
        {
            if (SelectedEditLayer is not null && value is not null && SelectedEditLayer.ChannelMode != value.Value)
            {
                SelectedEditLayer.ChannelMode = value.Value;
                OnPropertyChanged();
            }
        }
    }

    // --- Global Hotkey ---

    public bool IsCapturingHotkey
    {
        get => _isCapturingHotkey;
        set
        {
            if (SetField(ref _isCapturingHotkey, value))
            {
                OnPropertyChanged(nameof(HotkeyDisplayText));
                OnPropertyChanged(nameof(CaptureButtonLabel));
            }
        }
    }

    public string HotkeyDisplayText => IsCapturingHotkey
        ? "Press shortcut (Esc to cancel)..."
        : _toggleHotkey.ToDisplayString();

    public string CaptureButtonLabel => IsCapturingHotkey ? "Cancel" : "Record";

    public string ConfigPathText => $"Config: {_configStore.ConfigFilePath}";

    public string? FeedbackMessage
    {
        get => _feedbackMessage;
        private set
        {
            if (SetField(ref _feedbackMessage, value))
            {
                OnPropertyChanged(nameof(HasFeedback));
            }
        }
    }

    public bool HasFeedback => !string.IsNullOrWhiteSpace(FeedbackMessage);

    // --- Actions ---

    private void BrowsePreviewBackground()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Custom Preview Background Image (e.g., In-Game HUD Screenshot)",
            Filter = "Image Files (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp|All Files (*.*)|*.*",
            CheckFileExists = true
        };

        if (!string.IsNullOrWhiteSpace(PreviewBackgroundImagePath))
        {
            string? dir = Path.GetDirectoryName(PreviewBackgroundImagePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                dialog.InitialDirectory = dir;
            }
        }

        if (dialog.ShowDialog() == true)
        {
            SetPreviewBackgroundPath(dialog.FileName);
        }
    }

    private void ClearPreviewBackground() => SetPreviewBackgroundPath(null);

    private void EnterEditMode()
    {
        FeedbackMessage = null;
        _engine.EnterEditMode();
        RebuildLayerCollections();
        NotifyModeProperties();
        RaisePreviewInvalidated();
    }

    private void BakeOverlay()
    {
        bool ok = _engine.BakeAndExitEditMode();

        // Automatically close Live Preview Window on Bake if currently open.
        RequestCloseLivePreview?.Invoke(this, EventArgs.Empty);

        RebuildLayerCollections();
        NotifyModeProperties();
        RaisePreviewInvalidated();

        FeedbackMessage = ok
            ? "Baked all enabled layers into 1 GPU texture, saved layer settings to config.json, and unloaded editing buffers."
            : $"Baked with warnings: {_engine.LastBakeWarning}";
    }

    private void CancelEditMode()
    {
        _engine.CancelEditMode();
        FeedbackMessage = "Edit Mode cancelled — editing buffers unloaded and previous baked overlay restored.";
        RebuildLayerCollections();
        NotifyModeProperties();
        RaisePreviewInvalidated();
    }

    private void AddLayerFromPngDialog()
    {
        if (_engine.WorkingEditProfile is null)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Select PNG Mask for New Region Layer",
            Filter = "PNG & Mask Images (*.png;*.bmp;*.tif;*.tiff)|*.png;*.bmp;*.tif;*.tiff|All Files (*.*)|*.*",
            Multiselect = true,
            CheckFileExists = true,
            InitialDirectory = Directory.Exists(_configStore.DefaultMasksDirectory) ? _configStore.DefaultMasksDirectory : string.Empty
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        int monW = ActiveMonitorWidth;
        int monH = ActiveMonitorHeight;
        MaskRegionLayer? lastAdded = null;

        foreach (string file in dialog.FileNames)
        {
            (int w, int h) = TryInspectDimensions(file);
            var layer = new MaskRegionLayer
            {
                Id = Guid.NewGuid(),
                Name = Path.GetFileNameWithoutExtension(file),
                PngFilePath = file,
                IsEnabled = true,
                OffsetX = 0,
                OffsetY = 0,
                ReferenceMonitorWidth = monW,
                ReferenceMonitorHeight = monH,
                CachedImageWidth = w,
                CachedImageHeight = h,
                DimmingStrength = _engine.WorkingEditProfile.GlobalDimmingStrength,
                FeatherSizePx = _engine.WorkingEditProfile.GlobalFeatherSizePx,
                FeatherStrength = _engine.WorkingEditProfile.GlobalFeatherStrength
            };
            _engine.WorkingEditProfile.Layers.Add(layer);
            lastAdded = layer;
        }

        RebuildEditLayerList(lastAdded?.Id);
        NotifyWorkspaceModified();
    }

    private void GenerateSampleLayerDialog()
    {
        if (_engine.WorkingEditProfile is null)
        {
            return;
        }

        int monW = ActiveMonitorWidth;
        int monH = ActiveMonitorHeight;
        int barH = Math.Max(48, (int)Math.Round(monH * 0.055));

        var saveDialog = new SaveFileDialog
        {
            Title = "Generate Sample Taskbar / HUD Layer PNG",
            Filter = "PNG Mask Image (*.png)|*.png",
            InitialDirectory = _configStore.DefaultMasksDirectory,
            FileName = $"taskbar_layer_{monW}x{barH}.png"
        };

        if (saveDialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            SampleMaskGenerator.GenerateSolidBarMaskPng(saveDialog.FileName, monW, barH);
            var layer = new MaskRegionLayer
            {
                Id = Guid.NewGuid(),
                Name = Path.GetFileNameWithoutExtension(saveDialog.FileName),
                PngFilePath = saveDialog.FileName,
                IsEnabled = true,
                OffsetX = 0,
                OffsetY = monH - barH,
                ReferenceMonitorWidth = monW,
                ReferenceMonitorHeight = monH,
                CachedImageWidth = monW,
                CachedImageHeight = barH,
                DimmingStrength = _engine.WorkingEditProfile.GlobalDimmingStrength,
                FeatherSizePx = _engine.WorkingEditProfile.GlobalFeatherSizePx,
                FeatherStrength = _engine.WorkingEditProfile.GlobalFeatherStrength
            };
            _engine.WorkingEditProfile.Layers.Add(layer);
            RebuildEditLayerList(layer.Id);
            NotifyWorkspaceModified();
            FeedbackMessage = $"Created sample layer '{layer.Name}' positioned at (0, {layer.OffsetY}).";
        }
        catch (Exception ex)
        {
            FeedbackMessage = $"Failed to generate sample layer: {ex.Message}";
        }
    }

    private void LoadPngIntoSelectedLayer()
    {
        if (SelectedEditLayer is null)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = $"Select PNG Mask for '{SelectedEditLayer.Name}'",
            Filter = "PNG & Mask Images (*.png;*.bmp;*.tif;*.tiff)|*.png;*.bmp;*.tif;*.tiff|All Files (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        int currentMonX = SelectedEditLayer.OffsetX;
        int currentMonY = SelectedEditLayer.OffsetY;

        SelectedEditLayer.Model.ReferenceMonitorWidth = ActiveMonitorWidth;
        SelectedEditLayer.Model.ReferenceMonitorHeight = ActiveMonitorHeight;
        SelectedEditLayer.Model.OffsetX = currentMonX;
        SelectedEditLayer.Model.OffsetY = currentMonY;

        (int w, int h) = TryInspectDimensions(dialog.FileName);
        SelectedEditLayer.ImageWidth = w;
        SelectedEditLayer.ImageHeight = h;
        SelectedEditLayer.ForceReloadPng(dialog.FileName);
        SelectedEditLayer.RefreshMonitorScaleBindings();
        RaisePreviewInvalidated();
    }

    private void MoveSelectedLayerUp()
    {
        if (_engine.WorkingEditProfile is null || SelectedEditLayer is null) return;
        int idx = EditLayers.IndexOf(SelectedEditLayer);
        if (idx <= 0) return;

        MaskRegionLayer item = _engine.WorkingEditProfile.Layers[idx];
        _engine.WorkingEditProfile.Layers.RemoveAt(idx);
        _engine.WorkingEditProfile.Layers.Insert(idx - 1, item);
        RebuildEditLayerList(item.Id);
        NotifyWorkspaceModified();
    }

    private void MoveSelectedLayerDown()
    {
        if (_engine.WorkingEditProfile is null || SelectedEditLayer is null) return;
        int idx = EditLayers.IndexOf(SelectedEditLayer);
        if (idx < 0 || idx >= EditLayers.Count - 1) return;

        MaskRegionLayer item = _engine.WorkingEditProfile.Layers[idx];
        _engine.WorkingEditProfile.Layers.RemoveAt(idx);
        _engine.WorkingEditProfile.Layers.Insert(idx + 1, item);
        RebuildEditLayerList(item.Id);
        NotifyWorkspaceModified();
    }

    private void RemoveSelectedLayer()
    {
        if (_engine.WorkingEditProfile is null || SelectedEditLayer is null) return;
        Guid removedId = SelectedEditLayer.Id;
        int idx = EditLayers.IndexOf(SelectedEditLayer);
        _engine.WorkingEditProfile.Layers.RemoveAll(l => l.Id == removedId);

        Guid? nextSelect = _engine.WorkingEditProfile.Layers.Count > 0
            ? _engine.WorkingEditProfile.Layers[Math.Clamp(idx, 0, _engine.WorkingEditProfile.Layers.Count - 1)].Id
            : null;

        RebuildEditLayerList(nextSelect);
        NotifyWorkspaceModified();
    }

    public void CommitCapturedHotkey(HotkeyBinding binding)
    {
        IsCapturingHotkey = false;
        ApplyHotkeyNow(binding);
    }

    public void CancelHotkeyCapture() => IsCapturingHotkey = false;

    private void ApplyHotkeyNow(HotkeyBinding binding)
    {
        _toggleHotkey = binding;
        OnPropertyChanged(nameof(HotkeyDisplayText));
        OnPropertyChanged(nameof(ActiveHotkeyBadgeLabel));
        _engine.UpdateRuntimeSystemSettings(SelectedMonitor?.DeviceName ?? string.Empty, binding);
        if (_engine.LastHotkeyWarning is not null)
        {
            FeedbackMessage = _engine.LastHotkeyWarning;
        }
    }

    private void RefreshMonitors()
    {
        RefreshMonitorsCore(SelectedMonitor?.DeviceName ?? CurrentProfileSource.TargetMonitorDeviceName);
        FeedbackMessage = "Display monitor list refreshed.";
    }

    private void SyncAllFromEngine()
    {
        _suppressWorkspaceCallback = true;
        try
        {
            _toggleHotkey = _engine.Config.ToggleOverlayHotkey;
            OnPropertyChanged(nameof(HotkeyDisplayText));
            OnPropertyChanged(nameof(ActiveHotkeyBadgeLabel));
            RefreshMonitorsCore(CurrentProfileSource.TargetMonitorDeviceName);
            RebuildLayerCollections();
            NotifyModeProperties();
        }
        finally
        {
            _suppressWorkspaceCallback = false;
        }
    }

    private void RefreshMonitorsCore(string? preferredDeviceName)
    {
        IReadOnlyList<MonitorDescriptor> monitors = _monitorService.GetMonitors();
        MonitorDescriptor? primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();

        AvailableMonitors.Clear();
        string autoLabel = primary is not null
            ? $"Primary (Auto — {primary.FriendlyName} {primary.Width}×{primary.Height})"
            : "Primary Monitor (Auto)";
        AvailableMonitors.Add(new MonitorChoice(string.Empty, autoLabel, primary));

        foreach (MonitorDescriptor mon in monitors)
        {
            AvailableMonitors.Add(new MonitorChoice(mon.DeviceName, mon.DisplayLabel, mon));
        }

        _selectedMonitor = AvailableMonitors.FirstOrDefault(m =>
            string.Equals(m.DeviceName, preferredDeviceName ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            ?? AvailableMonitors[0];
        OnPropertyChanged(nameof(SelectedMonitor));
    }

    private (int Width, int Height) GetActiveMonitorDimensions() =>
        (ActiveMonitorWidth, ActiveMonitorHeight);

    private void RebuildLayerCollections()
    {
        BakedSummaryLayers.Clear();
        DimmingProfile saved = _engine.ActiveProfile;
        foreach (MaskRegionLayer layer in saved.Layers)
        {
            BakedSummaryLayers.Add(new LayerItemViewModel(
                layer,
                () => saved.GlobalDimmingStrength,
                () => saved.GlobalFeatherSizePx,
                () => saved.GlobalFeatherStrength,
                GetActiveMonitorDimensions,
                () => { }));
        }

        RebuildEditLayerList(SelectedEditLayer?.Id);
        OnPropertyChanged(nameof(BakedManifestHeader));
        OnPropertyChanged(nameof(HasNoBakedLayers));
    }

    private void RebuildEditLayerList(Guid? preferredSelectedId)
    {
        EditLayers.Clear();
        if (_engine.WorkingEditProfile is { } editProfile)
        {
            foreach (MaskRegionLayer layer in editProfile.Layers)
            {
                EditLayers.Add(new LayerItemViewModel(
                    layer,
                    () => editProfile.GlobalDimmingStrength,
                    () => editProfile.GlobalFeatherSizePx,
                    () => editProfile.GlobalFeatherStrength,
                    GetActiveMonitorDimensions,
                    NotifyWorkspaceModified));
            }
        }

        SelectedEditLayer = EditLayers.FirstOrDefault(l => l.Id == preferredSelectedId)
            ?? EditLayers.FirstOrDefault();
    }

    private void RefreshInheritedLayerBindings()
    {
        foreach (LayerItemViewModel item in EditLayers)
        {
            item.RefreshInheritedBindings();
        }
    }

    private void RefreshMonitorScaleOnAllLayers()
    {
        foreach (LayerItemViewModel item in BakedSummaryLayers)
        {
            item.RefreshMonitorScaleBindings();
        }
        foreach (LayerItemViewModel item in EditLayers)
        {
            item.RefreshMonitorScaleBindings();
        }
    }

    private void NotifyWorkspaceModified()
    {
        if (_suppressWorkspaceCallback)
        {
            return;
        }

        _engine.NotifyEditWorkspaceChanged();
        RaisePreviewInvalidated();
    }

    private void NotifyModeProperties()
    {
        OnPropertyChanged(nameof(IsEditMode));
        OnPropertyChanged(nameof(IsBakedMode));
        OnPropertyChanged(nameof(IsOverlayEnabled));
        OnPropertyChanged(nameof(StartMinimizedToTray));
        OnPropertyChanged(nameof(ShowUnbakedOnMonitor));
        OnPropertyChanged(nameof(PreviewBackgroundImagePath));
        OnPropertyChanged(nameof(HasPreviewBackground));
        OnPropertyChanged(nameof(PreviewBackgroundDisplayLabel));
        OnPropertyChanged(nameof(EngineStatusText));
        OnPropertyChanged(nameof(RuntimeMemoryBannerTitle));
        OnPropertyChanged(nameof(RuntimeMemoryBannerSubtitle));
        OnPropertyChanged(nameof(BakedManifestHeader));
        OnPropertyChanged(nameof(HasNoBakedLayers));
        OnPropertyChanged(nameof(EditGlobalDimmingPercent));
        OnPropertyChanged(nameof(EditGlobalFeatherSizePx));
        OnPropertyChanged(nameof(EditGlobalFeatherStrengthPercent));
        OnPropertyChanged(nameof(GlobalDimmingSummaryText));
        OnPropertyChanged(nameof(GlobalFeatherSizeSummaryText));
        OnPropertyChanged(nameof(GlobalFeatherStrengthSummaryText));
        OnPropertyChanged(nameof(LivePreviewHintText));
        OnPropertyChanged(nameof(DisplayLayers));
    }

    private (int Width, int Height) TryInspectDimensions(string filePath)
    {
        try
        {
            MaskImageInfo info = _maskSource.InspectImage(filePath);
            return (info.Width, info.Height);
        }
        catch
        {
            return (0, 0);
        }
    }

    private void OnEngineStateChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(IsOverlayEnabled));
        OnPropertyChanged(nameof(StartMinimizedToTray));
        OnPropertyChanged(nameof(MinimizeToTrayOnClose));
        OnPropertyChanged(nameof(CloseWindowButtonLabel));
        OnPropertyChanged(nameof(ActiveMonitorWidth));
        OnPropertyChanged(nameof(ActiveMonitorHeight));
        OnPropertyChanged(nameof(ActiveMonitorCompactLabel));
        OnPropertyChanged(nameof(MonitorGridDimensionsLabel));
        OnPropertyChanged(nameof(EngineStatusText));
        OnPropertyChanged(nameof(RuntimeMemoryBannerTitle));
        OnPropertyChanged(nameof(RuntimeMemoryBannerSubtitle));
        OnPropertyChanged(nameof(LivePreviewHintText));
    }

    private void OnEngineBakedCompleted(object? sender, EventArgs e)
    {
        RequestCloseLivePreview?.Invoke(this, EventArgs.Empty);
    }

    private void RaisePreviewInvalidated() => PreviewInvalidated?.Invoke(this, EventArgs.Empty);

    public void Detach()
    {
        _engine.StateChanged -= OnEngineStateChanged;
        _engine.BakedCompleted -= OnEngineBakedCompleted;
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
