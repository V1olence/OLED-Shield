using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Win32;
using OledHelper.Abstractions;
using OledHelper.Infrastructure;
using OledHelper.Models;
using OledHelper.Rendering;

namespace OledHelper.UI;

public enum ProfilePopupMode
{
    Create,
    Rename,
    Delete
}

public sealed record OptionItem<T>(T Value, string Label);
public sealed record MonitorChoice(string DeviceName, string Label, MonitorDescriptor? Descriptor);

/// <summary>
/// Presentation ViewModel driving per-folder profile management, global Application Settings popup,
/// Baked Runtime View, Edit Mode View, and the separate toggleable <see cref="LivePreviewWindow"/>.
/// </summary>
public sealed class SettingsViewModel : INotifyPropertyChanged
{
    private readonly OverlayEngine _engine;
    private readonly IDisplayMonitorService _monitorService;
    private readonly IMaskSource _maskSource;
    private readonly IConfigStore _configStore;

    private string _selectedProfileName = FolderProfileRepository.DefaultProfileName;
    private MonitorChoice? _selectedMonitor;
    private LayerItemViewModel? _selectedEditLayer;
    private HotkeyBinding _toggleHotkey = HotkeyBinding.DefaultToggle;
    private bool _isCapturingHotkey;
    private bool _isLivePreviewOpen;
    private bool _isSettingsPopupOpen;

    private bool _isProfilePopupOpen;
    private ProfilePopupMode _profilePopupMode;
    private string _proposedProfileName = string.Empty;
    private bool _copyLayersFromCurrentProfile;
    private string? _profilePopupError;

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

        OpenCreateProfilePopupCommand = new RelayCommand(OpenCreateProfilePopup, () => CanSwitchOrManageProfiles);
        OpenRenameProfilePopupCommand = new RelayCommand(OpenRenameProfilePopup, () => CanSwitchOrManageProfiles);
        OpenDeleteProfilePopupCommand = new RelayCommand(OpenDeleteProfilePopup, () => CanDeleteActiveProfile);
        ConfirmProfilePopupCommand = new RelayCommand(ConfirmProfilePopup);
        CloseProfilePopupCommand = new RelayCommand(() => IsProfilePopupOpen = false);
        OpenProfileFolderCommand = new RelayCommand(OpenActiveProfileFolder);

        LoadPreviewBackgroundCommand = new RelayCommand(BrowsePreviewBackground);
        ClearPreviewBackgroundCommand = new RelayCommand(ClearPreviewBackground, () => HasPreviewBackground);

        AddLayerFromFileCommand = new RelayCommand(AddLayerFromPngDialog);
        GenerateSampleLayerCommand = new RelayCommand(GenerateSampleLayerDialog);
        ToggleLayerLockCommand = new RelayCommand(ToggleSelectedLayerLock, () => SelectedEditLayer is not null);
        LoadSelectedLayerPngCommand = new RelayCommand(LoadPngIntoSelectedLayer, () => IsSelectedLayerEditable);
        MoveLayerUpCommand = new RelayCommand(MoveSelectedLayerUp, () => IsSelectedLayerEditable);
        MoveLayerDownCommand = new RelayCommand(MoveSelectedLayerDown, () => IsSelectedLayerEditable);
        RemoveLayerCommand = new RelayCommand(RemoveSelectedLayer, () => IsSelectedLayerEditable);

        SetDimGlobalCommand = new RelayCommand(() => { if (IsSelectedLayerEditable) SelectedEditLayer!.OverrideDimming = false; }, () => IsSelectedLayerEditable);
        SetDimOverrideCommand = new RelayCommand(() => { if (IsSelectedLayerEditable) SelectedEditLayer!.OverrideDimming = true; }, () => IsSelectedLayerEditable);
        SetFeatherGlobalCommand = new RelayCommand(() => { if (IsSelectedLayerEditable) SelectedEditLayer!.OverrideFeather = false; }, () => IsSelectedLayerEditable);
        SetFeatherOverrideCommand = new RelayCommand(() => { if (IsSelectedLayerEditable) SelectedEditLayer!.OverrideFeather = true; }, () => IsSelectedLayerEditable);

        RefreshMonitorsCommand = new RelayCommand(RefreshMonitors);
        BeginCaptureHotkeyCommand = new RelayCommand(() => IsCapturingHotkey = !IsCapturingHotkey);
        ClearHotkeyCommand = new RelayCommand(() => ApplyHotkeyNow(HotkeyBinding.Empty));
        ResetDefaultHotkeyCommand = new RelayCommand(() => ApplyHotkeyNow(HotkeyBinding.DefaultToggle));

        _engine.StateChanged += OnEngineStateChanged;
        _engine.BakedCompleted += OnEngineBakedCompleted;
        _engine.ProfileRepository.ProfilesChanged += OnRepositoryProfilesChanged;
        _engine.ProfileRepository.ActiveProfileChanged += OnRepositoryActiveProfileChanged;

        SyncAllFromEngine();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? PreviewInvalidated;
    public event EventHandler? RequestLivePreviewToggle;
    public event EventHandler? RequestCloseLivePreview;

    public ObservableCollection<string> AvailableProfiles { get; } = [];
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

    public RelayCommand OpenCreateProfilePopupCommand { get; }
    public RelayCommand OpenRenameProfilePopupCommand { get; }
    public RelayCommand OpenDeleteProfilePopupCommand { get; }
    public RelayCommand ConfirmProfilePopupCommand { get; }
    public RelayCommand CloseProfilePopupCommand { get; }
    public RelayCommand OpenProfileFolderCommand { get; }

    public RelayCommand LoadPreviewBackgroundCommand { get; }
    public RelayCommand ClearPreviewBackgroundCommand { get; }

    public RelayCommand AddLayerFromFileCommand { get; }
    public RelayCommand GenerateSampleLayerCommand { get; }
    public RelayCommand ToggleLayerLockCommand { get; }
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

    // --- Per-Profile Selection & Modal State ---

    public string ActiveProfileName => _engine.ActiveProfile.Name;

    public string SelectedProfileName
    {
        get => _selectedProfileName;
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            if (SetField(ref _selectedProfileName, value) && !_suppressWorkspaceCallback && !_engine.IsEditMode)
            {
                if (_engine.ProfileRepository.SetActiveProfile(value))
                {
                    FeedbackMessage = $"Switched to profile '{_engine.ActiveProfile.Name}'.";
                }
            }
        }
    }

    public bool CanSwitchOrManageProfiles => !_engine.IsEditMode;
    public bool CanDeleteActiveProfile => !_engine.IsEditMode && AvailableProfiles.Count > 1;

    public string ActiveProfileFullDirectory =>
        _engine.ProfileRepository.GetProfileDirectory(ActiveProfileName);

    public bool IsProfilePopupOpen
    {
        get => _isProfilePopupOpen;
        set
        {
            if (SetField(ref _isProfilePopupOpen, value) && !value)
            {
                ProfilePopupError = null;
            }
        }
    }

    public ProfilePopupMode ProfilePopupMode
    {
        get => _profilePopupMode;
        private set
        {
            if (SetField(ref _profilePopupMode, value))
            {
                OnPropertyChanged(nameof(IsProfilePopupInputVisible));
                OnPropertyChanged(nameof(IsProfilePopupCreateMode));
                OnPropertyChanged(nameof(IsProfilePopupDeleteMode));
                OnPropertyChanged(nameof(ProfilePopupTitle));
                OnPropertyChanged(nameof(ProfilePopupConfirmLabel));
                OnPropertyChanged(nameof(ProfilePopupDeleteWarningText));
            }
        }
    }

    public bool IsProfilePopupInputVisible => ProfilePopupMode is ProfilePopupMode.Create or ProfilePopupMode.Rename;
    public bool IsProfilePopupCreateMode => ProfilePopupMode == ProfilePopupMode.Create;
    public bool IsProfilePopupDeleteMode => ProfilePopupMode == ProfilePopupMode.Delete;

    public string ProfilePopupTitle => ProfilePopupMode switch
    {
        ProfilePopupMode.Create => "Create New Profile",
        ProfilePopupMode.Rename => $"Rename Profile '{ActiveProfileName}'",
        ProfilePopupMode.Delete => $"Delete Profile '{ActiveProfileName}'?",
        _ => "Profile"
    };

    public string ProfilePopupConfirmLabel => ProfilePopupMode switch
    {
        ProfilePopupMode.Create => "Create Profile",
        ProfilePopupMode.Rename => "Save Name",
        ProfilePopupMode.Delete => "Delete Permanently",
        _ => "Confirm"
    };

    public string ProfilePopupDeleteWarningText =>
        $"This will permanently delete '{ActiveProfileFullDirectory}' including profile.json, baked_overlay.png, and all PNG files inside Masks\\.";

    public string ProposedProfileName
    {
        get => _proposedProfileName;
        set
        {
            if (SetField(ref _proposedProfileName, value))
            {
                ProfilePopupError = null;
            }
        }
    }

    public bool CopyLayersFromCurrentProfile
    {
        get => _copyLayersFromCurrentProfile;
        set => SetField(ref _copyLayersFromCurrentProfile, value);
    }

    public string? ProfilePopupError
    {
        get => _profilePopupError;
        private set
        {
            if (SetField(ref _profilePopupError, value))
            {
                OnPropertyChanged(nameof(HasProfilePopupError));
            }
        }
    }

    public bool HasProfilePopupError => !string.IsNullOrWhiteSpace(_profilePopupError);

    // --- Global Application Settings (Stored ONLY in root config.json) ---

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

    public string? PreviewBackgroundImagePath => CurrentProfileSource.PreviewBackgroundImagePath;
    public bool HasPreviewBackground => !string.IsNullOrWhiteSpace(PreviewBackgroundImagePath);

    public string PreviewBackgroundDisplayLabel =>
        string.IsNullOrWhiteSpace(PreviewBackgroundImagePath)
            ? "(None — Alignment Grid)"
            : Path.GetFileName(PreviewBackgroundImagePath);

    public void SetPreviewBackgroundPath(string? filePath)
    {
        string? normalized = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetFullPath(filePath);
        if (string.Equals(CurrentProfileSource.PreviewBackgroundImagePath, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_engine.WorkingEditProfile is not null)
        {
            _engine.WorkingEditProfile.PreviewBackgroundImagePath = normalized;
        }

        _engine.ActiveProfile.PreviewBackgroundImagePath = normalized;
        _engine.SaveActiveProfileMetadata();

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
                ? "Left-drag to move • Right-click to choose layer • Ctrl+Wheel to zoom"
                : "Read-only Baked View (Ctrl+Wheel to zoom) — Click 'Edit Overlay' to drag layers";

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

    public string ResolveLayerFilePath(string storedPath) => _engine.ResolveLayerPath(storedPath);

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
        ? $"Baked Single-Texture Runtime Active — Profile '{ActiveProfileName}'"
        : $"No Overlay Texture Baked Yet — Profile '{ActiveProfileName}'";

    public string RuntimeMemoryBannerSubtitle => _engine.HasBakedTexture
        ? $"Rendering 1 flattened {ActiveMonitorWidth}×{ActiveMonitorHeight} R16G16B16A16_FLOAT GPU texture ({ActiveProfileName}\\baked_overlay.png) • {_engine.LoadedEditLayerBitmapCount} source layer buffers in memory."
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
                OnPropertyChanged(nameof(IsSelectedLayerLocked));
                OnPropertyChanged(nameof(IsSelectedLayerEditable));
                OnPropertyChanged(nameof(LockLayerButtonTooltip));
                OnPropertyChanged(nameof(SelectedLayerChannelOption));
                RaiseLayerCommandStates();
                RaisePreviewInvalidated();
            }
        }
    }

    public bool HasSelectedEditLayer => SelectedEditLayer is not null;
    public bool IsSelectedLayerLocked => SelectedEditLayer?.IsLocked ?? false;
    public bool IsSelectedLayerEditable => SelectedEditLayer is { IsLocked: false };
    public string LockLayerButtonTooltip => IsSelectedLayerLocked
        ? "Unlock Selected Layer"
        : "Lock Selected Layer (Prevent Changes)";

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

    public string ConfigPathText => $"App Settings: {_configStore.ConfigFilePath}";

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

    // --- Profile Management Actions ---

    private void OpenCreateProfilePopup()
    {
        if (!CanSwitchOrManageProfiles) return;
        ProfilePopupMode = ProfilePopupMode.Create;
        ProposedProfileName = SuggestNextProfileName();
        CopyLayersFromCurrentProfile = false;
        ProfilePopupError = null;
        IsProfilePopupOpen = true;
    }

    private void OpenRenameProfilePopup()
    {
        if (!CanSwitchOrManageProfiles) return;
        ProfilePopupMode = ProfilePopupMode.Rename;
        ProposedProfileName = ActiveProfileName;
        ProfilePopupError = null;
        IsProfilePopupOpen = true;
    }

    private void OpenDeleteProfilePopup()
    {
        if (!CanDeleteActiveProfile) return;
        ProfilePopupMode = ProfilePopupMode.Delete;
        ProfilePopupError = null;
        IsProfilePopupOpen = true;
    }

    public void ConfirmProfilePopup()
    {
        if (!IsProfilePopupOpen) return;

        try
        {
            switch (ProfilePopupMode)
            {
                case ProfilePopupMode.Create:
                {
                    if (!_engine.ProfileRepository.TryValidateProfileName(ProposedProfileName, out string cleanName, out string? err))
                    {
                        ProfilePopupError = err;
                        return;
                    }

                    DimmingProfile created = _engine.ProfileRepository.CreateProfile(cleanName, CopyLayersFromCurrentProfile);
                    IsProfilePopupOpen = false;
                    FeedbackMessage = CopyLayersFromCurrentProfile
                        ? $"Created profile '{created.Name}' (copied layers & Masks\\ into '{created.Name}')."
                        : $"Created empty profile '{created.Name}'.";
                    break;
                }

                case ProfilePopupMode.Rename:
                {
                    string oldName = ActiveProfileName;
                    if (string.Equals((ProposedProfileName ?? string.Empty).Trim(), oldName, StringComparison.Ordinal))
                    {
                        IsProfilePopupOpen = false;
                        return;
                    }

                    if (!_engine.ProfileRepository.TryValidateProfileName(
                            ProposedProfileName,
                            out string cleanNewName,
                            out string? err,
                            ignoreCurrentName: oldName))
                    {
                        ProfilePopupError = err;
                        return;
                    }

                    DimmingProfile renamed = _engine.ProfileRepository.RenameProfile(oldName, cleanNewName);
                    IsProfilePopupOpen = false;
                    FeedbackMessage = $"Renamed profile '{oldName}' → '{renamed.Name}'.";
                    break;
                }

                case ProfilePopupMode.Delete:
                {
                    string deletedName = ActiveProfileName;
                    if (_engine.ProfileRepository.DeleteProfile(deletedName))
                    {
                        IsProfilePopupOpen = false;
                        FeedbackMessage = $"Deleted profile '{deletedName}'. Active profile: '{ActiveProfileName}'.";
                    }
                    else
                    {
                        ProfilePopupError = "Cannot delete the last remaining profile.";
                    }
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            ProfilePopupError = ex.Message;
        }
    }

    private void OpenActiveProfileFolder()
    {
        try
        {
            string dir = ActiveProfileFullDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            FeedbackMessage = $"Could not open profile folder: {ex.Message}";
        }
    }

    private string SuggestNextProfileName()
    {
        IReadOnlyList<string> existing = _engine.ProfileRepository.GetProfileNames();
        int idx = existing.Count + 1;
        while (existing.Any(n => string.Equals(n, $"Profile {idx}", StringComparison.OrdinalIgnoreCase)))
        {
            idx++;
        }
        return $"Profile {idx}";
    }

    // --- Layer & Workspace Actions ---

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
            string? dir = Path.GetDirectoryName(ResolveLayerFilePath(PreviewBackgroundImagePath));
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
            ? $"Baked profile '{ActiveProfileName}' into baked_overlay.png, saved profile.json, and unloaded editing buffers."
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

        string profileMasksDir = _engine.ProfileRepository.GetMasksDirectory(ActiveProfileName);
        Directory.CreateDirectory(profileMasksDir);

        var dialog = new OpenFileDialog
        {
            Title = $"Select PNG Mask for Profile '{ActiveProfileName}'",
            Filter = "PNG & Mask Images (*.png;*.bmp;*.tif;*.tiff)|*.png;*.bmp;*.tif;*.tiff|All Files (*.*)|*.*",
            Multiselect = true,
            CheckFileExists = true,
            InitialDirectory = profileMasksDir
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
            string storedRelPath = _engine.ProfileRepository.ImportMaskIntoProfile(ActiveProfileName, file);
            string resolvedFullPath = ResolveLayerFilePath(storedRelPath);
            (int w, int h) = TryInspectDimensions(resolvedFullPath);

            var layer = new MaskRegionLayer
            {
                Id = Guid.NewGuid(),
                Name = Path.GetFileNameWithoutExtension(file),
                PngFilePath = storedRelPath,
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
        string profileMasksDir = _engine.ProfileRepository.GetMasksDirectory(ActiveProfileName);
        Directory.CreateDirectory(profileMasksDir);

        var saveDialog = new SaveFileDialog
        {
            Title = $"Generate Sample Taskbar / HUD Layer PNG ({ActiveProfileName})",
            Filter = "PNG Mask Image (*.png)|*.png",
            InitialDirectory = profileMasksDir,
            FileName = $"taskbar_layer_{monW}x{barH}.png"
        };

        if (saveDialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            SampleMaskGenerator.GenerateSolidBarMaskPng(saveDialog.FileName, monW, barH);
            string storedRelPath = _engine.ProfileRepository.ImportMaskIntoProfile(ActiveProfileName, saveDialog.FileName);

            var layer = new MaskRegionLayer
            {
                Id = Guid.NewGuid(),
                Name = Path.GetFileNameWithoutExtension(saveDialog.FileName),
                PngFilePath = storedRelPath,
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
            FeedbackMessage = $"Created sample layer '{layer.Name}' in {ActiveProfileName}\\Masks\\ at (0, {layer.OffsetY}).";
        }
        catch (Exception ex)
        {
            FeedbackMessage = $"Failed to generate sample layer: {ex.Message}";
        }
    }

    private void LoadPngIntoSelectedLayer()
    {
        if (SelectedEditLayer is null || SelectedEditLayer.IsLocked)
        {
            return;
        }

        string profileMasksDir = _engine.ProfileRepository.GetMasksDirectory(ActiveProfileName);
        Directory.CreateDirectory(profileMasksDir);

        var dialog = new OpenFileDialog
        {
            Title = $"Select PNG Mask for '{SelectedEditLayer.Name}'",
            Filter = "PNG & Mask Images (*.png;*.bmp;*.tif;*.tiff)|*.png;*.bmp;*.tif;*.tiff|All Files (*.*)|*.*",
            CheckFileExists = true,
            InitialDirectory = profileMasksDir
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        string storedRelPath = _engine.ProfileRepository.ImportMaskIntoProfile(ActiveProfileName, dialog.FileName);
        string resolvedFullPath = ResolveLayerFilePath(storedRelPath);

        int currentMonX = SelectedEditLayer.OffsetX;
        int currentMonY = SelectedEditLayer.OffsetY;

        SelectedEditLayer.Model.ReferenceMonitorWidth = ActiveMonitorWidth;
        SelectedEditLayer.Model.ReferenceMonitorHeight = ActiveMonitorHeight;
        SelectedEditLayer.Model.OffsetX = currentMonX;
        SelectedEditLayer.Model.OffsetY = currentMonY;

        (int w, int h) = TryInspectDimensions(resolvedFullPath);
        SelectedEditLayer.ImageWidth = w;
        SelectedEditLayer.ImageHeight = h;
        SelectedEditLayer.ForceReloadPng(storedRelPath);
        SelectedEditLayer.RefreshMonitorScaleBindings();
        RaisePreviewInvalidated();
    }

    private void ToggleSelectedLayerLock()
    {
        if (SelectedEditLayer is null) return;
        SelectedEditLayer.IsLocked = !SelectedEditLayer.IsLocked;
        OnPropertyChanged(nameof(IsSelectedLayerLocked));
        OnPropertyChanged(nameof(IsSelectedLayerEditable));
        OnPropertyChanged(nameof(LockLayerButtonTooltip));
        RaiseLayerCommandStates();
    }

    private void RaiseLayerCommandStates()
    {
        ToggleLayerLockCommand.RaiseCanExecuteChanged();
        LoadSelectedLayerPngCommand.RaiseCanExecuteChanged();
        MoveLayerUpCommand.RaiseCanExecuteChanged();
        MoveLayerDownCommand.RaiseCanExecuteChanged();
        RemoveLayerCommand.RaiseCanExecuteChanged();
        SetDimGlobalCommand.RaiseCanExecuteChanged();
        SetDimOverrideCommand.RaiseCanExecuteChanged();
        SetFeatherGlobalCommand.RaiseCanExecuteChanged();
        SetFeatherOverrideCommand.RaiseCanExecuteChanged();
    }

    private void MoveSelectedLayerUp()
    {
        if (_engine.WorkingEditProfile is null || SelectedEditLayer is null || SelectedEditLayer.IsLocked) return;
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
        if (_engine.WorkingEditProfile is null || SelectedEditLayer is null || SelectedEditLayer.IsLocked) return;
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
        if (_engine.WorkingEditProfile is null || SelectedEditLayer is null || SelectedEditLayer.IsLocked) return;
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
        RefreshMonitorsCore(SelectedMonitor?.DeviceName ?? _engine.Config.TargetMonitorDeviceName);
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
            RefreshProfilesListCore();
            RefreshMonitorsCore(_engine.Config.TargetMonitorDeviceName);
            RebuildLayerCollections();
            NotifyModeProperties();
        }
        finally
        {
            _suppressWorkspaceCallback = false;
        }
    }

    private void RefreshProfilesListCore()
    {
        IReadOnlyList<string> names = _engine.ProfileRepository.GetProfileNames();
        AvailableProfiles.Clear();
        foreach (string name in names)
        {
            AvailableProfiles.Add(name);
        }

        string active = _engine.ActiveProfile.Name;
        _selectedProfileName = AvailableProfiles.FirstOrDefault(p =>
            string.Equals(p, active, StringComparison.OrdinalIgnoreCase))
            ?? active;

        OnPropertyChanged(nameof(SelectedProfileName));
        OnPropertyChanged(nameof(ActiveProfileName));
        OnPropertyChanged(nameof(ActiveProfileFullDirectory));
        OnPropertyChanged(nameof(CanSwitchOrManageProfiles));
        OnPropertyChanged(nameof(CanDeleteActiveProfile));
        OpenCreateProfilePopupCommand.RaiseCanExecuteChanged();
        OpenRenameProfilePopupCommand.RaiseCanExecuteChanged();
        OpenDeleteProfilePopupCommand.RaiseCanExecuteChanged();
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
        OnPropertyChanged(nameof(CanSwitchOrManageProfiles));
        OnPropertyChanged(nameof(CanDeleteActiveProfile));
        OnPropertyChanged(nameof(ActiveProfileName));
        OnPropertyChanged(nameof(ActiveProfileFullDirectory));
        OnPropertyChanged(nameof(IsOverlayEnabled));
        OnPropertyChanged(nameof(StartMinimizedToTray));
        OnPropertyChanged(nameof(MinimizeToTrayOnClose));
        OnPropertyChanged(nameof(CloseWindowButtonLabel));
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

        OpenCreateProfilePopupCommand.RaiseCanExecuteChanged();
        OpenRenameProfilePopupCommand.RaiseCanExecuteChanged();
        OpenDeleteProfilePopupCommand.RaiseCanExecuteChanged();
        ClearPreviewBackgroundCommand.RaiseCanExecuteChanged();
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

    private void OnRepositoryProfilesChanged(object? sender, EventArgs e)
    {
        _suppressWorkspaceCallback = true;
        try
        {
            RefreshProfilesListCore();
        }
        finally
        {
            _suppressWorkspaceCallback = false;
        }
    }

    private void OnRepositoryActiveProfileChanged(object? sender, DimmingProfile profile)
    {
        _suppressWorkspaceCallback = true;
        try
        {
            RefreshProfilesListCore();
            RebuildLayerCollections();
            NotifyModeProperties();
        }
        finally
        {
            _suppressWorkspaceCallback = false;
        }
        RaisePreviewInvalidated();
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
        _engine.ProfileRepository.ProfilesChanged -= OnRepositoryProfilesChanged;
        _engine.ProfileRepository.ActiveProfileChanged -= OnRepositoryActiveProfileChanged;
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
