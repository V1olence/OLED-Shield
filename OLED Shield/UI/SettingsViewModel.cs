using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Win32;
using OledShield.Abstractions;
using OledShield.Infrastructure;
using OledShield.Models;
using OledShield.Rendering;

namespace OledShield.UI;

public enum ProfilePopupMode
{
    Create,
    Rename,
    Delete
}

public sealed record MonitorChoice(string DeviceName, string Label, MonitorDescriptor? Descriptor);

/// <summary>
/// Presentation ViewModel driving per-folder profile management, global Application Settings popup,
/// Baked Runtime View in <see cref="SettingsWindow"/>, and the full Edit &amp; Preview workspace in <see cref="LivePreviewWindow"/>.
/// </summary>
public sealed class SettingsViewModel : INotifyPropertyChanged
{
    private sealed record EditUndoSnapshot(DimmingProfile Profile, Guid? SelectedLayerId);

    private const int MaxUndoHistory = 20;

    private readonly OverlayEngine _engine;
    private readonly IDisplayMonitorService _monitorService;
    private readonly IMaskSource _maskSource;
    private readonly IConfigStore _configStore;

    private readonly List<EditUndoSnapshot> _undoStack = [];
    private readonly List<EditUndoSnapshot> _redoStack = [];
    private EditUndoSnapshot? _lastCommittedSnapshot;
    private int _undoBatchDepth;
    private bool _isRestoringUndo;

    private string _selectedProfileName = FolderProfileRepository.DefaultProfileName;
    private MonitorChoice? _selectedMonitor;
    private LayerItemViewModel? _selectedEditLayer;
    private HotkeyBinding _toggleHotkey = HotkeyBinding.DefaultToggle;
    private bool _isCapturingHotkey;
    private bool _isLivePreviewOpen;
    private bool _isSettingsPopupOpen;
    private bool _isPreviewSettingsPopupOpen;
    private bool _isAboutPopupOpen;
    private bool _isThirdPartyLicensesPopupOpen;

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

        EnterEditModeCommand = new RelayCommand(EnterEditMode);
        FocusLivePreviewCommand = new RelayCommand(() => RequestOpenLivePreview?.Invoke(this, EventArgs.Empty));
        BakeOverlayCommand = new RelayCommand(BakeOverlay);
        CancelEditModeCommand = new RelayCommand(CancelEditMode);
        OpenSettingsPopupCommand = new RelayCommand(() => IsSettingsPopupOpen = true);
        CloseSettingsPopupCommand = new RelayCommand(() => IsSettingsPopupOpen = false);
        OpenPreviewSettingsPopupCommand = new RelayCommand(() => IsPreviewSettingsPopupOpen = true);
        ClosePreviewSettingsPopupCommand = new RelayCommand(() => IsPreviewSettingsPopupOpen = false);
        OpenAboutPopupCommand = new RelayCommand(() => IsAboutPopupOpen = true);
        CloseAboutPopupCommand = new RelayCommand(() => IsAboutPopupOpen = false);
        OpenThirdPartyLicensesPopupCommand = new RelayCommand(() => IsThirdPartyLicensesPopupOpen = true);
        CloseThirdPartyLicensesPopupCommand = new RelayCommand(() => IsThirdPartyLicensesPopupOpen = false);

        OpenCreateProfilePopupCommand = new RelayCommand(OpenCreateProfilePopup, () => CanSwitchOrManageProfiles);
        OpenRenameProfilePopupCommand = new RelayCommand(OpenRenameProfilePopup, () => CanSwitchOrManageProfiles);
        OpenDeleteProfilePopupCommand = new RelayCommand(OpenDeleteProfilePopup, () => CanDeleteActiveProfile);
        ConfirmProfilePopupCommand = new RelayCommand(ConfirmProfilePopup);
        CloseProfilePopupCommand = new RelayCommand(() => IsProfilePopupOpen = false);
        OpenProfileFolderCommand = new RelayCommand(OpenActiveProfileFolder);

        LoadPreviewBackgroundCommand = new RelayCommand(BrowsePreviewBackground);
        ClearPreviewBackgroundCommand = new RelayCommand(ClearPreviewBackground, () => HasPreviewBackground);

        StepGlobalDimmingUpCommand = new RelayCommand(() => EditGlobalDimmingPercent += 1);
        StepGlobalDimmingDownCommand = new RelayCommand(() => EditGlobalDimmingPercent -= 1);
        StepGlobalFeatherSizeUpCommand = new RelayCommand(() => EditGlobalFeatherSizePx += 1);
        StepGlobalFeatherSizeDownCommand = new RelayCommand(() => EditGlobalFeatherSizePx -= 1);
        StepGlobalFeatherStrengthUpCommand = new RelayCommand(() => EditGlobalFeatherStrengthPercent += 1);
        StepGlobalFeatherStrengthDownCommand = new RelayCommand(() => EditGlobalFeatherStrengthPercent -= 1);
        StepHoverFadeOutDelayUpCommand = new RelayCommand(() => EditHoverFadeOutDelayMs += 25);
        StepHoverFadeOutDelayDownCommand = new RelayCommand(() => EditHoverFadeOutDelayMs -= 25);
        StepHoverFadeInDelayUpCommand = new RelayCommand(() => EditHoverFadeInDelayMs += 25);
        StepHoverFadeInDelayDownCommand = new RelayCommand(() => EditHoverFadeInDelayMs -= 25);
        StepHoverFadeDurationUpCommand = new RelayCommand(() => EditHoverFadeDurationMs += 25);
        StepHoverFadeDurationDownCommand = new RelayCommand(() => EditHoverFadeDurationMs -= 25);

        AddLayerFromFileCommand = new RelayCommand(AddLayerFromPngDialog);
        ToggleAllLayerCardsCommand = new RelayCommand(ToggleAllLayerCards, () => EditLayers.Count > 0);
        UndoEditCommand = new RelayCommand(UndoEdit, () => CanUndoEdit);
        RedoEditCommand = new RelayCommand(RedoEdit, () => CanRedoEdit);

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
    public event EventHandler? RequestOpenLivePreview;
    public event EventHandler? RequestCloseLivePreview;

    public ObservableCollection<string> AvailableProfiles { get; } = [];
    public ObservableCollection<MonitorChoice> AvailableMonitors { get; } = [];
    public ObservableCollection<LayerItemViewModel> BakedSummaryLayers { get; } = [];
    public ObservableCollection<LayerItemViewModel> EditLayers { get; } = [];

    public RelayCommand EnterEditModeCommand { get; }
    public RelayCommand FocusLivePreviewCommand { get; }
    public RelayCommand BakeOverlayCommand { get; }
    public RelayCommand CancelEditModeCommand { get; }
    public RelayCommand OpenSettingsPopupCommand { get; }
    public RelayCommand CloseSettingsPopupCommand { get; }
    public RelayCommand OpenPreviewSettingsPopupCommand { get; }
    public RelayCommand ClosePreviewSettingsPopupCommand { get; }
    public RelayCommand OpenAboutPopupCommand { get; }
    public RelayCommand CloseAboutPopupCommand { get; }
    public RelayCommand OpenThirdPartyLicensesPopupCommand { get; }
    public RelayCommand CloseThirdPartyLicensesPopupCommand { get; }

    public RelayCommand OpenCreateProfilePopupCommand { get; }
    public RelayCommand OpenRenameProfilePopupCommand { get; }
    public RelayCommand OpenDeleteProfilePopupCommand { get; }
    public RelayCommand ConfirmProfilePopupCommand { get; }
    public RelayCommand CloseProfilePopupCommand { get; }
    public RelayCommand OpenProfileFolderCommand { get; }

    public RelayCommand LoadPreviewBackgroundCommand { get; }
    public RelayCommand ClearPreviewBackgroundCommand { get; }

    public RelayCommand StepGlobalDimmingUpCommand { get; }
    public RelayCommand StepGlobalDimmingDownCommand { get; }
    public RelayCommand StepGlobalFeatherSizeUpCommand { get; }
    public RelayCommand StepGlobalFeatherSizeDownCommand { get; }
    public RelayCommand StepGlobalFeatherStrengthUpCommand { get; }
    public RelayCommand StepGlobalFeatherStrengthDownCommand { get; }
    public RelayCommand StepHoverFadeOutDelayUpCommand { get; }
    public RelayCommand StepHoverFadeOutDelayDownCommand { get; }
    public RelayCommand StepHoverFadeInDelayUpCommand { get; }
    public RelayCommand StepHoverFadeInDelayDownCommand { get; }
    public RelayCommand StepHoverFadeDurationUpCommand { get; }
    public RelayCommand StepHoverFadeDurationDownCommand { get; }

    public RelayCommand AddLayerFromFileCommand { get; }
    public RelayCommand ToggleAllLayerCardsCommand { get; }
    public RelayCommand UndoEditCommand { get; }

    public string ToggleAllLayerCardsLabel =>
        EditLayers.Any(l => l.IsSettingsExpanded) ? "▴ Collapse All" : "▾ Expand All";
    public RelayCommand RedoEditCommand { get; }

    public bool CanUndoEdit => IsEditMode && _undoStack.Count > 0;
    public bool CanRedoEdit => IsEditMode && _redoStack.Count > 0;
    public int UndoHistoryCount => _undoStack.Count;
    public int RedoHistoryCount => _redoStack.Count;
    public string UndoButtonTooltip => CanUndoEdit ? $"Undo (Ctrl+Z) — {_undoStack.Count}/{MaxUndoHistory}" : "Undo (Ctrl+Z)";
    public string RedoButtonTooltip => CanRedoEdit ? $"Redo (Ctrl+Y) — {_redoStack.Count}/{MaxUndoHistory}" : "Redo (Ctrl+Y)";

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

    public bool IsActiveProfileHoverModeEnabled => _engine.ActiveProfile.UseIndependentLayers;

    public string ActiveProfileHoverModeTooltip
    {
        get
        {
            DimmingProfile p = _engine.ActiveProfile;
            int outMs = p.HoverFadeOutDelayMs;
            int inMs = p.LinkHoverDelays ? outMs : p.HoverFadeInDelayMs;
            return $"Independent Layers — Hover Reveal Active\nOut Delay: {outMs} ms • In Delay: {inMs} ms • Fade: {p.HoverFadeDurationMs} ms";
        }
    }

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
            }
        }
    }

    public bool ExcludeOverlayFromCapture
    {
        get => _engine.Config.ExcludeOverlayFromCapture;
        set
        {
            if (_engine.Config.ExcludeOverlayFromCapture != value)
            {
                _engine.SetExcludeOverlayFromCapture(value);
                OnPropertyChanged();
            }
        }
    }

    public bool ExpandLayerCardsOnPreviewOpen
    {
        get => _engine.Config.ExpandLayerCardsOnPreviewOpen;
        set
        {
            if (_engine.Config.ExpandLayerCardsOnPreviewOpen != value)
            {
                _engine.Config.ExpandLayerCardsOnPreviewOpen = value;
                _engine.SaveConfigState();
                OnPropertyChanged();
            }
        }
    }

    public bool DeleteUnusedMaskFilesOnLayerRemove
    {
        get => _engine.Config.DeleteUnusedMaskFilesOnLayerRemove;
        set
        {
            if (_engine.Config.DeleteUnusedMaskFilesOnLayerRemove != value)
            {
                _engine.Config.DeleteUnusedMaskFilesOnLayerRemove = value;
                _engine.SaveConfigState();
                OnPropertyChanged();
            }
        }
    }

    public bool ConstrainMasksToPreviewBounds
    {
        get => _engine.Config.ConstrainMasksToPreviewBounds;
        set
        {
            if (_engine.Config.ConstrainMasksToPreviewBounds != value)
            {
                _engine.Config.ConstrainMasksToPreviewBounds = value;
                _engine.SaveConfigState();
                OnPropertyChanged();
            }
        }
    }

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

    public bool IsPreviewSettingsPopupOpen
    {
        get => _isPreviewSettingsPopupOpen;
        set => SetField(ref _isPreviewSettingsPopupOpen, value);
    }

    public bool IsAboutPopupOpen
    {
        get => _isAboutPopupOpen;
        set => SetField(ref _isAboutPopupOpen, value);
    }

    public bool IsThirdPartyLicensesPopupOpen
    {
        get => _isThirdPartyLicensesPopupOpen;
        set => SetField(ref _isThirdPartyLicensesPopupOpen, value);
    }

    public string ThirdPartyLicensesText { get; } = LoadThirdPartyLicensesText();

    private static string LoadThirdPartyLicensesText()
    {
        const string resourceName = "OledShield.THIRD-PARTY-NOTICES.txt";
        using Stream? stream = typeof(SettingsViewModel).Assembly.GetManifestResourceStream(resourceName);
        if (stream is not null)
        {
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        string fallbackPath = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt");
        if (File.Exists(fallbackPath))
        {
            return File.ReadAllText(fallbackPath);
        }

        return "Third-party license notices are unavailable.";
    }

    public string AppVersionText { get; } = ResolveAppVersionText();

    private static string ResolveAppVersionText()
    {
        var assembly = typeof(SettingsViewModel).Assembly;
        string? infoVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            int plusIndex = infoVersion.IndexOf('+');
            string clean = plusIndex >= 0 ? infoVersion[..plusIndex] : infoVersion;
            return $"Version {clean}";
        }

        Version? version = assembly.GetName().Version;
        return version is not null
            ? $"Version {version.Major}.{version.Minor}.{version.Build}"
            : "Version 1.0.0";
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
        set => SetField(ref _isLivePreviewOpen, value);
    }

    public string? PreviewBackgroundImagePath => CurrentProfileSource.PreviewBackgroundImagePath;
    public bool HasPreviewBackground => !string.IsNullOrWhiteSpace(PreviewBackgroundImagePath);


    public void SetPreviewBackgroundPath(string? filePath)
    {
        string? storedRelPath = _engine.ProfileRepository.ImportPreviewBackgroundIntoProfile(ActiveProfileName, filePath);

        if (_engine.WorkingEditProfile is not null)
        {
            _engine.WorkingEditProfile.PreviewBackgroundImagePath = storedRelPath;
        }

        _engine.ActiveProfile.PreviewBackgroundImagePath = storedRelPath;
        _engine.SaveActiveProfileMetadata();

        OnPropertyChanged(nameof(PreviewBackgroundImagePath));
        OnPropertyChanged(nameof(HasPreviewBackground));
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
    public string MonitorGridDimensionsLabel => $"{ActiveMonitorWidth}×{ActiveMonitorHeight}";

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

    // --- Per-Profile Independent Layers & Hover Reveal Controls ---

    public bool EditUseIndependentLayers
    {
        get => CurrentProfileSource.UseIndependentLayers;
        set
        {
            if (_engine.WorkingEditProfile is null) return;
            if (_engine.WorkingEditProfile.UseIndependentLayers == value) return;
            _engine.WorkingEditProfile.UseIndependentLayers = value;
            OnPropertyChanged();
            NotifyWorkspaceModified();
        }
    }

    public bool EditLinkHoverDelays
    {
        get => CurrentProfileSource.LinkHoverDelays;
        set
        {
            if (_engine.WorkingEditProfile is null) return;
            if (_engine.WorkingEditProfile.LinkHoverDelays == value) return;
            _engine.WorkingEditProfile.LinkHoverDelays = value;
            if (value)
            {
                _engine.WorkingEditProfile.HoverFadeInDelayMs = _engine.WorkingEditProfile.HoverFadeOutDelayMs;
                OnPropertyChanged(nameof(EditHoverFadeInDelayMs));
            }
            OnPropertyChanged();
            NotifyWorkspaceModified();
        }
    }

    public int EditHoverFadeOutDelayMs
    {
        get => CurrentProfileSource.HoverFadeOutDelayMs;
        set
        {
            if (_engine.WorkingEditProfile is null) return;
            int clamped = Math.Clamp(value, 0, 5000);
            if (clamped == _engine.WorkingEditProfile.HoverFadeOutDelayMs &&
                (!_engine.WorkingEditProfile.LinkHoverDelays || clamped == _engine.WorkingEditProfile.HoverFadeInDelayMs))
            {
                return;
            }

            _engine.WorkingEditProfile.HoverFadeOutDelayMs = clamped;
            OnPropertyChanged();
            if (_engine.WorkingEditProfile.LinkHoverDelays)
            {
                _engine.WorkingEditProfile.HoverFadeInDelayMs = clamped;
                OnPropertyChanged(nameof(EditHoverFadeInDelayMs));
            }
            NotifyWorkspaceModified();
        }
    }

    public int EditHoverFadeInDelayMs
    {
        get => CurrentProfileSource.HoverFadeInDelayMs;
        set
        {
            if (_engine.WorkingEditProfile is null) return;
            int clamped = Math.Clamp(value, 0, 5000);
            if (clamped == _engine.WorkingEditProfile.HoverFadeInDelayMs &&
                (!_engine.WorkingEditProfile.LinkHoverDelays || clamped == _engine.WorkingEditProfile.HoverFadeOutDelayMs))
            {
                return;
            }

            _engine.WorkingEditProfile.HoverFadeInDelayMs = clamped;
            OnPropertyChanged();
            if (_engine.WorkingEditProfile.LinkHoverDelays)
            {
                _engine.WorkingEditProfile.HoverFadeOutDelayMs = clamped;
                OnPropertyChanged(nameof(EditHoverFadeOutDelayMs));
            }
            NotifyWorkspaceModified();
        }
    }

    public int EditHoverFadeDurationMs
    {
        get => CurrentProfileSource.HoverFadeDurationMs;
        set
        {
            if (_engine.WorkingEditProfile is null) return;
            int clamped = Math.Clamp(value, 50, 3000);
            if (clamped == _engine.WorkingEditProfile.HoverFadeDurationMs) return;
            _engine.WorkingEditProfile.HoverFadeDurationMs = clamped;
            OnPropertyChanged();
            NotifyWorkspaceModified();
        }
    }

    // --- Baked Runtime Telemetry & Manifest ---

    public string EngineStatusText => _engine.StatusSummary;

    public string RuntimeMemoryBannerTitle => _engine.HasBakedTexture
        ? $"Baked Single-Texture Runtime Active — Profile '{ActiveProfileName}'"
        : $"No Overlay Texture Baked Yet — Profile '{ActiveProfileName}'";

    public string RuntimeMemoryBannerSubtitle => _engine.HasBakedTexture
        ? $"Rendering 1 flattened {ActiveMonitorWidth}×{ActiveMonitorHeight} R16G16B16A16_FLOAT GPU texture ({ActiveProfileName}\\baked_overlay.png) • {_engine.LoadedEditLayerBitmapCount} source layer buffers in memory."
        : "Click '✎ Edit Overlay' above to open the Preview Editor, add PNG layers, and click 'Save'.";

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
    public bool HasNoEditLayers => EditLayers.Count == 0;

    // --- Edit Mode Selected Layer ---

    public LayerItemViewModel? SelectedEditLayer
    {
        get => _selectedEditLayer;
        set
        {
            if (ReferenceEquals(_selectedEditLayer, value))
            {
                return;
            }

            if (_selectedEditLayer is not null)
            {
                _selectedEditLayer.IsSelected = false;
            }

            _selectedEditLayer = value;

            if (_selectedEditLayer is not null)
            {
                _selectedEditLayer.IsSelected = true;
            }

            OnPropertyChanged();
            RaisePreviewInvalidated();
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

    // --- Layer & Preview Editor Actions ---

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

    public void EnterEditMode()
    {
        FeedbackMessage = null;
        if (!_engine.IsEditMode)
        {
            _engine.EnterEditMode();
            RebuildLayerCollections();
            ResetUndoHistory();
            NotifyModeProperties();
            RaisePreviewInvalidated();
        }

        RequestOpenLivePreview?.Invoke(this, EventArgs.Empty);
    }

    public void BakeOverlay()
    {
        bool ok = _engine.BakeAndExitEditMode();
        ClearUndoHistory();

        RequestCloseLivePreview?.Invoke(this, EventArgs.Empty);

        RebuildLayerCollections();
        NotifyModeProperties();
        RaisePreviewInvalidated();

        FeedbackMessage = ok
            ? (_engine.ActiveProfile.UseIndependentLayers
                ? $"Saved profile '{ActiveProfileName}' in Independent Layers Mode ({_engine.IndependentLayerCount} live layer(s) with hover reveal)."
                : $"Saved & baked profile '{ActiveProfileName}' into baked_overlay.png and unloaded editing buffers.")
            : $"Saved with warnings: {_engine.LastBakeWarning}";
    }

    public void CancelEditMode()
    {
        ClearUndoHistory();
        if (!_engine.IsEditMode)
        {
            RequestCloseLivePreview?.Invoke(this, EventArgs.Empty);
            return;
        }

        _engine.CancelEditMode();
        RequestCloseLivePreview?.Invoke(this, EventArgs.Empty);

        FeedbackMessage = "Edit Mode cancelled — unsaved changes discarded and previous baked overlay restored.";
        RebuildLayerCollections();
        NotifyModeProperties();
        RaisePreviewInvalidated();
    }

    public void BeginUndoBatch()
    {
        if (!_engine.IsEditMode || _isRestoringUndo) return;
        _undoBatchDepth++;
    }

    public void EndUndoBatch()
    {
        if (_undoBatchDepth <= 0) return;
        _undoBatchDepth--;
        if (_undoBatchDepth == 0 && _engine.IsEditMode && !_isRestoringUndo)
        {
            CommitUndoStepIfChanged();
        }
    }

    public void UndoEdit()
    {
        if (!_engine.IsEditMode || _engine.WorkingEditProfile is null || _undoStack.Count == 0)
        {
            return;
        }

        _undoBatchDepth = 0;
        EditUndoSnapshot target = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);

        EditUndoSnapshot? current = CaptureCurrentEditSnapshot();
        if (current is not null)
        {
            PushBounded(_redoStack, current);
        }

        RestoreEditSnapshot(target);
    }

    public void RedoEdit()
    {
        if (!_engine.IsEditMode || _engine.WorkingEditProfile is null || _redoStack.Count == 0)
        {
            return;
        }

        _undoBatchDepth = 0;
        EditUndoSnapshot target = _redoStack[^1];
        _redoStack.RemoveAt(_redoStack.Count - 1);

        EditUndoSnapshot? current = CaptureCurrentEditSnapshot();
        if (current is not null)
        {
            PushBounded(_undoStack, current);
        }

        RestoreEditSnapshot(target);
    }

    private void ResetUndoHistory()
    {
        _undoStack.Clear();
        _redoStack.Clear();
        _undoBatchDepth = 0;
        _lastCommittedSnapshot = CaptureCurrentEditSnapshot();
        NotifyUndoProperties();
    }

    private void ClearUndoHistory()
    {
        _undoStack.Clear();
        _redoStack.Clear();
        _undoBatchDepth = 0;
        _lastCommittedSnapshot = null;
        NotifyUndoProperties();
    }

    private EditUndoSnapshot? CaptureCurrentEditSnapshot() =>
        _engine.WorkingEditProfile is { } editProfile
            ? new EditUndoSnapshot(editProfile.Clone(), SelectedEditLayer?.Id)
            : null;

    private void CommitUndoStepIfChanged()
    {
        if (!_engine.IsEditMode || _engine.WorkingEditProfile is null || _isRestoringUndo)
        {
            return;
        }

        if (_lastCommittedSnapshot is null)
        {
            _lastCommittedSnapshot = CaptureCurrentEditSnapshot();
            return;
        }

        if (AreEditProfilesEqual(_lastCommittedSnapshot.Profile, _engine.WorkingEditProfile))
        {
            return;
        }

        PushBounded(_undoStack, _lastCommittedSnapshot);
        _redoStack.Clear();
        _lastCommittedSnapshot = CaptureCurrentEditSnapshot();
        NotifyUndoProperties();
    }

    private void RestoreEditSnapshot(EditUndoSnapshot snapshot)
    {
        if (_engine.WorkingEditProfile is null)
        {
            return;
        }

        _isRestoringUndo = true;
        try
        {
            Dictionary<Guid, bool> expandedStates = EditLayers.ToDictionary(l => l.Id, l => l.IsSettingsExpanded);

            DimmingProfile target = _engine.WorkingEditProfile;
            DimmingProfile src = snapshot.Profile;
            target.GlobalDimmingStrength = src.GlobalDimmingStrength;
            target.GlobalFeatherSizePx = src.GlobalFeatherSizePx;
            target.GlobalFeatherStrength = src.GlobalFeatherStrength;
            target.UseIndependentLayers = src.UseIndependentLayers;
            target.HoverFadeOutDelayMs = src.HoverFadeOutDelayMs;
            target.HoverFadeInDelayMs = src.HoverFadeInDelayMs;
            target.LinkHoverDelays = src.LinkHoverDelays;
            target.HoverFadeDurationMs = src.HoverFadeDurationMs;
            target.Layers.Clear();
            foreach (MaskRegionLayer layer in src.Layers)
            {
                target.Layers.Add(layer.Clone());
            }

            RebuildEditLayerList(snapshot.SelectedLayerId, expandedStates);
            _lastCommittedSnapshot = CaptureCurrentEditSnapshot();

            OnPropertyChanged(nameof(EditGlobalDimmingPercent));
            OnPropertyChanged(nameof(EditGlobalFeatherSizePx));
            OnPropertyChanged(nameof(EditGlobalFeatherStrengthPercent));
            OnPropertyChanged(nameof(EditUseIndependentLayers));
            OnPropertyChanged(nameof(EditLinkHoverDelays));
            OnPropertyChanged(nameof(EditHoverFadeOutDelayMs));
            OnPropertyChanged(nameof(EditHoverFadeInDelayMs));
            OnPropertyChanged(nameof(EditHoverFadeDurationMs));
            OnPropertyChanged(nameof(GlobalDimmingSummaryText));
            OnPropertyChanged(nameof(GlobalFeatherSizeSummaryText));
            OnPropertyChanged(nameof(GlobalFeatherStrengthSummaryText));
            OnPropertyChanged(nameof(HasNoEditLayers));
            NotifyUndoProperties();

            _engine.NotifyEditWorkspaceChanged();
            RaisePreviewInvalidated();
        }
        finally
        {
            _isRestoringUndo = false;
        }
    }

    private void NotifyUndoProperties()
    {
        OnPropertyChanged(nameof(CanUndoEdit));
        OnPropertyChanged(nameof(CanRedoEdit));
        OnPropertyChanged(nameof(UndoHistoryCount));
        OnPropertyChanged(nameof(RedoHistoryCount));
        OnPropertyChanged(nameof(UndoButtonTooltip));
        OnPropertyChanged(nameof(RedoButtonTooltip));
        UndoEditCommand.RaiseCanExecuteChanged();
        RedoEditCommand.RaiseCanExecuteChanged();
    }

    private static void PushBounded(List<EditUndoSnapshot> stack, EditUndoSnapshot item)
    {
        stack.Add(item);
        while (stack.Count > MaxUndoHistory)
        {
            stack.RemoveAt(0);
        }
    }

    private static bool AreEditProfilesEqual(DimmingProfile a, DimmingProfile b)
    {
        if (Math.Abs(a.GlobalDimmingStrength - b.GlobalDimmingStrength) > 1e-6 ||
            a.GlobalFeatherSizePx != b.GlobalFeatherSizePx ||
            Math.Abs(a.GlobalFeatherStrength - b.GlobalFeatherStrength) > 1e-6 ||
            a.UseIndependentLayers != b.UseIndependentLayers ||
            a.HoverFadeOutDelayMs != b.HoverFadeOutDelayMs ||
            a.HoverFadeInDelayMs != b.HoverFadeInDelayMs ||
            a.LinkHoverDelays != b.LinkHoverDelays ||
            a.HoverFadeDurationMs != b.HoverFadeDurationMs ||
            a.Layers.Count != b.Layers.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Layers.Count; i++)
        {
            MaskRegionLayer la = a.Layers[i];
            MaskRegionLayer lb = b.Layers[i];
            if (la.Id != lb.Id ||
                la.Name != lb.Name ||
                la.PngFilePath != lb.PngFilePath ||
                la.IsEnabled != lb.IsEnabled ||
                la.IsLocked != lb.IsLocked ||
                la.IgnoreHover != lb.IgnoreHover ||
                la.OffsetX != lb.OffsetX ||
                la.OffsetY != lb.OffsetY ||
                la.OverrideDimming != lb.OverrideDimming ||
                Math.Abs(la.DimmingStrength - lb.DimmingStrength) > 1e-6 ||
                la.OverrideFeatherSize != lb.OverrideFeatherSize ||
                la.OverrideFeatherStrength != lb.OverrideFeatherStrength ||
                la.FeatherSizePx != lb.FeatherSizePx ||
                Math.Abs(la.FeatherStrength - lb.FeatherStrength) > 1e-6)
            {
                return false;
            }
        }

        return true;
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
            Filter = "PNG Mask Images (*.png)|*.png",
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
        MaskRegionLayer? firstAdded = null;

        // Preserve expanded/collapsed state of existing cards
        Dictionary<Guid, bool> expandedStates = EditLayers.ToDictionary(l => l.Id, l => l.IsSettingsExpanded);

        for (int i = dialog.FileNames.Length - 1; i >= 0; i--)
        {
            string file = dialog.FileNames[i];
            string storedRelPath = _engine.ProfileRepository.ImportMaskIntoProfile(ActiveProfileName, file);
            string resolvedFullPath = ResolveLayerFilePath(storedRelPath);
            (int w, int h) = TryInspectDimensions(resolvedFullPath);

            var layer = new MaskRegionLayer
            {
                Id = Guid.NewGuid(),
                Name = Path.GetFileNameWithoutExtension(file),
                PngFilePath = storedRelPath,
                ChannelMode = MaskChannelMode.AlphaChannel,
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
            _engine.WorkingEditProfile.Layers.Insert(0, layer);
            firstAdded = layer;
        }

        RebuildEditLayerList(firstAdded?.Id, expandedStates);
        NotifyWorkspaceModified();
    }

    public void MoveEditLayer(int fromIndex, int toIndex)
    {
        if (_engine.WorkingEditProfile is null) return;
        if (fromIndex < 0 || fromIndex >= EditLayers.Count) return;
        if (toIndex < 0 || toIndex >= EditLayers.Count || fromIndex == toIndex) return;
        if (EditLayers[fromIndex].IsLocked) return;

        MaskRegionLayer item = _engine.WorkingEditProfile.Layers[fromIndex];
        _engine.WorkingEditProfile.Layers.RemoveAt(fromIndex);
        _engine.WorkingEditProfile.Layers.Insert(toIndex, item);

        EditLayers.Move(fromIndex, toIndex);
        NotifyWorkspaceModified();
    }

    public void RemoveLayer(LayerItemViewModel layer)
    {
        if (_engine.WorkingEditProfile is null || layer.IsLocked)
        {
            return;
        }

        int idx = EditLayers.IndexOf(layer);
        if (idx < 0)
        {
            return;
        }

        bool wasSelected = ReferenceEquals(SelectedEditLayer, layer);
        _engine.WorkingEditProfile.Layers.RemoveAll(l => l.Id == layer.Id);
        EditLayers.RemoveAt(idx);
        OnPropertyChanged(nameof(HasNoEditLayers));

        if (wasSelected)
        {
            SelectedEditLayer = EditLayers.Count > 0
                ? EditLayers[Math.Clamp(idx, 0, EditLayers.Count - 1)]
                : null;
        }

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
        OnPropertyChanged(nameof(IsActiveProfileHoverModeEnabled));
        OnPropertyChanged(nameof(ActiveProfileHoverModeTooltip));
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

    private void RebuildEditLayerList(Guid? preferredSelectedId, IReadOnlyDictionary<Guid, bool>? preservedExpandedStates = null)
    {
        if (_selectedEditLayer is not null)
        {
            _selectedEditLayer.IsSelected = false;
            _selectedEditLayer = null;
        }

        foreach (LayerItemViewModel existing in EditLayers)
        {
            existing.PropertyChanged -= OnEditLayerItemPropertyChanged;
        }
        EditLayers.Clear();
        if (_engine.WorkingEditProfile is { } editProfile)
        {
            foreach (MaskRegionLayer layer in editProfile.Layers)
            {
                var vm = new LayerItemViewModel(
                    layer,
                    () => editProfile.GlobalDimmingStrength,
                    () => editProfile.GlobalFeatherSizePx,
                    () => editProfile.GlobalFeatherStrength,
                    GetActiveMonitorDimensions,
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

    private void ToggleAllLayerCards()
    {
        bool shouldExpand = !EditLayers.Any(l => l.IsSettingsExpanded);
        foreach (LayerItemViewModel layer in EditLayers)
        {
            layer.IsSettingsExpanded = shouldExpand;
        }
        OnPropertyChanged(nameof(ToggleAllLayerCardsLabel));
    }

    private void OnEditLayerItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LayerItemViewModel.IsSettingsExpanded))
        {
            OnPropertyChanged(nameof(ToggleAllLayerCardsLabel));
        }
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
        if (_suppressWorkspaceCallback || _isRestoringUndo)
        {
            return;
        }

        if (_undoBatchDepth == 0)
        {
            CommitUndoStepIfChanged();
        }

        _engine.NotifyEditWorkspaceChanged();
        RaisePreviewInvalidated();
    }

    public void NotifyInteractiveDragChanged()
    {
        if (_suppressWorkspaceCallback || _isRestoringUndo)
        {
            return;
        }

        _engine.NotifyEditWorkspaceChanged(notifyStateChanged: false);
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
        OnPropertyChanged(nameof(IsActiveProfileHoverModeEnabled));
        OnPropertyChanged(nameof(ActiveProfileHoverModeTooltip));
        OnPropertyChanged(nameof(IsOverlayEnabled));
        OnPropertyChanged(nameof(StartMinimizedToTray));
        OnPropertyChanged(nameof(MinimizeToTrayOnClose));
        OnPropertyChanged(nameof(ExcludeOverlayFromCapture));
        OnPropertyChanged(nameof(ExpandLayerCardsOnPreviewOpen));
        OnPropertyChanged(nameof(DeleteUnusedMaskFilesOnLayerRemove));
        OnPropertyChanged(nameof(ConstrainMasksToPreviewBounds));
        OnPropertyChanged(nameof(ShowUnbakedOnMonitor));
        OnPropertyChanged(nameof(PreviewBackgroundImagePath));
        OnPropertyChanged(nameof(HasPreviewBackground));
        OnPropertyChanged(nameof(EngineStatusText));
        OnPropertyChanged(nameof(RuntimeMemoryBannerTitle));
        OnPropertyChanged(nameof(RuntimeMemoryBannerSubtitle));
        OnPropertyChanged(nameof(BakedManifestHeader));
        OnPropertyChanged(nameof(HasNoBakedLayers));
        OnPropertyChanged(nameof(HasNoEditLayers));
        OnPropertyChanged(nameof(EditGlobalDimmingPercent));
        OnPropertyChanged(nameof(EditGlobalFeatherSizePx));
        OnPropertyChanged(nameof(EditGlobalFeatherStrengthPercent));
        OnPropertyChanged(nameof(EditUseIndependentLayers));
        OnPropertyChanged(nameof(EditLinkHoverDelays));
        OnPropertyChanged(nameof(EditHoverFadeOutDelayMs));
        OnPropertyChanged(nameof(EditHoverFadeInDelayMs));
        OnPropertyChanged(nameof(EditHoverFadeDurationMs));
        OnPropertyChanged(nameof(GlobalDimmingSummaryText));
        OnPropertyChanged(nameof(GlobalFeatherSizeSummaryText));
        OnPropertyChanged(nameof(GlobalFeatherStrengthSummaryText));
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
        OnPropertyChanged(nameof(ExcludeOverlayFromCapture));
        OnPropertyChanged(nameof(ExpandLayerCardsOnPreviewOpen));
        OnPropertyChanged(nameof(DeleteUnusedMaskFilesOnLayerRemove));
        OnPropertyChanged(nameof(ConstrainMasksToPreviewBounds));
        OnPropertyChanged(nameof(ActiveMonitorWidth));
        OnPropertyChanged(nameof(ActiveMonitorHeight));
        OnPropertyChanged(nameof(ActiveMonitorCompactLabel));
        OnPropertyChanged(nameof(MonitorGridDimensionsLabel));
        OnPropertyChanged(nameof(EngineStatusText));
        OnPropertyChanged(nameof(RuntimeMemoryBannerTitle));
        OnPropertyChanged(nameof(RuntimeMemoryBannerSubtitle));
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
