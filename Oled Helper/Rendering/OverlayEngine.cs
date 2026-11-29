using System.IO;
using System.Windows.Threading;
using OledHelper.Abstractions;
using OledHelper.Models;

namespace OledHelper.Rendering;

/// <summary>
/// Event-driven coordinator implementing the Two-State Overlay Architecture with per-folder profiles:
/// 1) Baked Runtime State (Default): Renders 1 compact cropped DirectComposition surface loaded from or saved to
///    <c>{profileName}\baked_overlay.png</c>; 0 per-layer bitmaps or D2D effects in RAM/VRAM, 0 idle commits.
/// 2) Edit Mode State: Loads per-layer PNGs from <c>{profileName}\Masks\</c> into GPU workspace for positioning,
///    overrides, and outward feathering until <see cref="BakeAndExitEditMode"/> flattens, saves, and unloads them.
/// </summary>
public sealed class OverlayEngine : IDisposable
{
    public const int GlobalToggleHotkeyId = 1001;

    private readonly Dispatcher _dispatcher;
    private readonly IDisplayMonitorService _monitorService;
    private readonly IMaskSource _maskSource;
    private readonly IProfileRepository _profileRepository;
    private readonly IOverlayWindow _overlayWindow;
    private readonly IOverlayRenderer _renderer;
    private readonly IGlobalHotkeyService _hotkeyService;
    private readonly IndependentLayerHoverController _hoverController;

    // Isolated OS environment & editor extension services
    private readonly IMaskEditorService? _maskEditorService;
    private readonly IActiveWindowMonitor? _activeWindowMonitor;
    private readonly ICursorTracker? _cursorTracker;
    private readonly IOverlayEnvironmentMonitor? _environmentMonitor;

    // Pre-allocated zero-closure UI thread delegates
    private readonly Action _applyDisplayChangeDelegate;
    private readonly Action _applyDeviceRecreatedDelegate;
    private readonly Action _applyProfileSwitchDelegate;
    private readonly Action _applyForegroundDelegate;
    private readonly Action _applyHoverDelegate;
    private readonly object _eventSync = new();

    private int _displayChangeQueued;
    private int _deviceRecreatedQueued;
    private int _profileSwitchQueued;
    private int _foregroundQueued;
    private int _hoverQueued;
    private DimmingProfile? _pendingProfileSwitch;
    private ForegroundWindowInfo _latestForegroundInfo;
    private HoverRevealState _pendingHoverState = HoverRevealState.Inactive;

    private MonitorDescriptor? _lastBoundMonitor;
    private DimmingProfile? _workingEditProfile;
    private HoverRevealState _hoverState = HoverRevealState.Inactive;
    private string? _autoSwitchFallbackProfileName;
    private bool _isApplyingAutoProfileSwitch;
    private bool _isEditMode;
    private bool _showUnbakedOnMonitor = true;
    private int _bakeGeneration;
    private int _directBakedFileLoadCount;
    private string? _lastBakeWarning;
    private string? _lastHotkeyWarning;
    private bool _disposed;

    public OverlayEngine(
        Dispatcher dispatcher,
        IDisplayMonitorService monitorService,
        IMaskSource maskSource,
        IProfileRepository profileRepository,
        IOverlayWindow overlayWindow,
        IOverlayRenderer renderer,
        IGlobalHotkeyService hotkeyService,
        IMaskEditorService? maskEditorService = null,
        IActiveWindowMonitor? activeWindowMonitor = null,
        ICursorTracker? cursorTracker = null,
        IOverlayEnvironmentMonitor? environmentMonitor = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _monitorService = monitorService ?? throw new ArgumentNullException(nameof(monitorService));
        _maskSource = maskSource ?? throw new ArgumentNullException(nameof(maskSource));
        _profileRepository = profileRepository ?? throw new ArgumentNullException(nameof(profileRepository));
        _overlayWindow = overlayWindow ?? throw new ArgumentNullException(nameof(overlayWindow));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _hotkeyService = hotkeyService ?? throw new ArgumentNullException(nameof(hotkeyService));
        _hoverController = new IndependentLayerHoverController(_dispatcher, _renderer);
        _maskEditorService = maskEditorService;
        _activeWindowMonitor = activeWindowMonitor;
        _cursorTracker = cursorTracker;
        _environmentMonitor = environmentMonitor;

        _applyDisplayChangeDelegate = ApplyCoalescedDisplayEnvironmentChange;
        _applyDeviceRecreatedDelegate = ApplyCoalescedDeviceRecreated;
        _applyProfileSwitchDelegate = ApplyCoalescedProfileSwitch;
        _applyForegroundDelegate = ApplyCoalescedForegroundWindowChange;
        _applyHoverDelegate = ApplyCoalescedHoverStateChange;

        _overlayWindow.DisplayEnvironmentChanged += OnDisplayEnvironmentChanged;
        _renderer.DeviceRecreated += OnDeviceRecreated;
        _profileRepository.ActiveProfileChanged += OnActiveProfileChanged;
        _hotkeyService.HotkeyPressed += OnHotkeyPressed;

        if (_environmentMonitor is not null)
        {
            _environmentMonitor.ForegroundWindowChanged += OnForegroundWindowChanged;
            _environmentMonitor.HoverStateChanged += OnHoverStateChanged;
        }
        else
        {
            if (_activeWindowMonitor is not null)
            {
                _activeWindowMonitor.ForegroundWindowChanged += OnForegroundWindowChanged;
            }

            if (_cursorTracker is not null)
            {
                _cursorTracker.HoverStateChanged += OnHoverStateChanged;
            }
        }
    }

    public event EventHandler? StateChanged;
    public event EventHandler? BakedCompleted;

    public IProfileRepository ProfileRepository => _profileRepository;
    public AppConfig Config => _profileRepository.CurrentConfig;
    public DimmingProfile ActiveProfile => _profileRepository.GetActive();
    public DimmingProfile? WorkingEditProfile => _workingEditProfile;
    public MonitorDescriptor ActiveMonitor => _overlayWindow.CurrentMonitor ?? _monitorService.ResolveTargetMonitor(Config.TargetMonitorDeviceName);

    public bool IsOverlayEnabled => Config.IsOverlayEnabled;
    public bool IsEditMode => _isEditMode;
    public bool ShowUnbakedOnMonitor => _showUnbakedOnMonitor;
    public bool IsHdrColorSpaceActive => _renderer.IsHdrColorSpaceActive;
    public bool HasBakedTexture => _renderer.HasBakedTexture;
    public bool HasIndependentLayers => _renderer.HasIndependentLayers;
    public int IndependentLayerCount => _renderer.IndependentLayerCount;
    public bool HasActiveOverlay => _renderer.HasBakedTexture || _renderer.HasIndependentLayers;
    public int LoadedEditLayerBitmapCount => _renderer.LoadedEditLayerBitmapCount;
    internal IndependentLayerHoverController HoverController => _hoverController;
    public int BakeGeneration => _bakeGeneration;
    public int DirectBakedFileLoadCount => _directBakedFileLoadCount;
    public string? LastBakeWarning => _lastBakeWarning;
    public string? LastHotkeyWarning => _lastHotkeyWarning;

    public string StatusSummary
    {
        get
        {
            DimmingProfile active = ActiveProfile;
            string profileBadge = $"[{active.Name}]";
            if (_isEditMode)
            {
                int editActive = CountEnabledLayers(_workingEditProfile?.Layers);
                string syncNote = _showUnbakedOnMonitor ? "Live Target Monitor Sync ON" : "Target Monitor Showing Previous Bake";
                return $"{profileBadge} EDIT MODE • {editActive} Active Layer(s) • {syncNote}";
            }

            if (!IsOverlayEnabled)
            {
                return _renderer.IsInitialized
                    ? $"{profileBadge} Overlay Paused (Baked Texture Retained)"
                    : $"{profileBadge} Overlay Paused (GPU Standby)";
            }

            if (!HasActiveOverlay)
            {
                return $"{profileBadge} Standby — Click 'Edit Overlay' to add PNG layers and Save";
            }

            MonitorDescriptor mon = ActiveMonitor;
            string hdrBadge = IsHdrColorSpaceActive ? "HDR" : "SDR";
            if (active.UseIndependentLayers && HasIndependentLayers)
            {
                return $"{profileBadge} Independent Layers • {mon.Width}×{mon.Height} {hdrBadge} • {IndependentLayerCount} Live Layer(s) • Hover Reveal";
            }

            int bakedCount = CountEnabledLayers(active.Layers);
            return $"{profileBadge} Baked Runtime • {mon.Width}×{mon.Height} {hdrBadge} • {bakedCount} Layer(s) • Compact Surface";
        }
    }

    public void Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        MonitorDescriptor monitor = _monitorService.ResolveTargetMonitor(Config.TargetMonitorDeviceName);
        _lastBoundMonitor = monitor;
        _overlayWindow.MoveToMonitor(monitor);
        _overlayWindow.SetExcludeFromCapture(Config.ExcludeOverlayFromCapture);

        ApplyGlobalToggleHotkey(Config.ToggleOverlayHotkey);

        // Lazy-initialize Direct3D 11 / Direct2D / DirectComposition only when the overlay starts enabled
        // so paused startup avoids allocating ~54 MB VRAM + WDDM driver RAM until first activation or Bake.
        if (Config.IsOverlayEnabled)
        {
            LoadOrBakeSavedProfile(ActiveProfile);
        }

        SyncPresentation();
        SyncEnvironmentMonitorsRunningState();
    }

    private void EnsureRendererInitialized()
    {
        if (_renderer.IsInitialized)
        {
            return;
        }

        MonitorDescriptor monitor = _lastBoundMonitor ?? _monitorService.ResolveTargetMonitor(Config.TargetMonitorDeviceName);
        _lastBoundMonitor = monitor;
        _overlayWindow.MoveToMonitor(monitor);
        _renderer.Initialize(_overlayWindow.Handle, monitor.Width, monitor.Height);
    }

    public void SaveConfigState()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _profileRepository.SaveAppConfig();
        RaiseStateChanged();
    }

    public void SaveActiveProfileMetadata()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _profileRepository.SaveProfile(ActiveProfile);
        RaiseStateChanged();
    }

    public void SetOverlayEnabled(bool enabled)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Config.IsOverlayEnabled == enabled)
        {
            return;
        }

        Config.IsOverlayEnabled = enabled;
        _profileRepository.SaveAppConfig();

        if (enabled && !_isEditMode && !HasActiveOverlay && CountEnabledLayers(ActiveProfile.Layers) > 0)
        {
            EnsureRendererInitialized();
            LoadOrBakeSavedProfile(ActiveProfile);
        }

        SyncPresentation();
        SyncEnvironmentMonitorsRunningState();
        RaiseStateChanged();
    }

    public void ToggleOverlay() => SetOverlayEnabled(!IsOverlayEnabled);

    public void SetExcludeOverlayFromCapture(bool exclude)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Config.ExcludeOverlayFromCapture == exclude)
        {
            return;
        }

        Config.ExcludeOverlayFromCapture = exclude;
        _overlayWindow.SetExcludeFromCapture(exclude);
        _profileRepository.SaveAppConfig();
        RaiseStateChanged();
    }

    /// <summary>
    /// Updates strictly global Application Settings (target monitor &amp; global hotkey) in root config.json.
    /// Never modifies any profile's settings beyond re-baking the active GPU overlay if monitor resolution changed.
    /// </summary>
    public void UpdateRuntimeSystemSettings(string targetMonitorDeviceName, HotkeyBinding toggleHotkey)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        MonitorDescriptor previousMonitor = _lastBoundMonitor ?? ActiveMonitor;
        MonitorDescriptor resolvedNewMonitor = _monitorService.ResolveTargetMonitor(targetMonitorDeviceName);

        bool settingChanged = !string.Equals(
            Config.TargetMonitorDeviceName,
            targetMonitorDeviceName,
            StringComparison.OrdinalIgnoreCase);

        bool physicalDimensionsChanged =
            previousMonitor.Width != resolvedNewMonitor.Width ||
            previousMonitor.Height != resolvedNewMonitor.Height;

        bool monitorLocationOrIdentityChanged =
            !string.Equals(previousMonitor.DeviceName, resolvedNewMonitor.DeviceName, StringComparison.OrdinalIgnoreCase) ||
            previousMonitor.Left != resolvedNewMonitor.Left ||
            previousMonitor.Top != resolvedNewMonitor.Top;

        Config.TargetMonitorDeviceName = targetMonitorDeviceName;
        ApplyGlobalToggleHotkey(toggleHotkey);
        _profileRepository.SaveAppConfig();

        if (settingChanged || physicalDimensionsChanged || monitorLocationOrIdentityChanged)
        {
            RebindTargetMonitor(resolvedNewMonitor);
            if (!_isEditMode && (_renderer.IsInitialized || Config.IsOverlayEnabled) && (physicalDimensionsChanged || !HasActiveOverlay))
            {
                LoadOrBakeSavedProfile(ActiveProfile);
            }
            SyncPresentation();
        }

        RaiseStateChanged();
    }

    public DimmingProfile EnterEditMode()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_isEditMode && _workingEditProfile is not null)
        {
            return _workingEditProfile;
        }

        _workingEditProfile = ActiveProfile.Clone();
        HydrateMissingLayerMetadata(_workingEditProfile, ActiveMonitor);
        _isEditMode = true;

        SyncPresentation();
        RaiseStateChanged();
        return _workingEditProfile;
    }

    public void SetShowUnbakedOnMonitor(bool showUnbaked)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_showUnbakedOnMonitor == showUnbaked)
        {
            return;
        }

        _showUnbakedOnMonitor = showUnbaked;
        if (_isEditMode)
        {
            SyncPresentation();
        }
        RaiseStateChanged();
    }

    public void NotifyEditWorkspaceChanged(bool notifyStateChanged = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_isEditMode || _workingEditProfile is null)
        {
            return;
        }

        if (_showUnbakedOnMonitor && IsOverlayEnabled)
        {
            SyncPresentation();
        }

        if (notifyStateChanged)
        {
            RaiseStateChanged();
        }
    }

    public bool BakeAndExitEditMode()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        DimmingProfile previousSavedProfile = ActiveProfile.Clone();
        DimmingProfile profileToBake = _workingEditProfile?.Clone() ?? ActiveProfile.Clone();
        profileToBake.Name = ActiveProfile.Name;

        HydrateMissingLayerMetadata(profileToBake, ActiveMonitor);

        // Save first so any newly added external PNGs are copied into {profileName}\Masks\ with relative paths
        _profileRepository.SaveProfile(profileToBake);

        bool ok = profileToBake.UseIndependentLayers
            ? LoadIndependentProfileInternal(profileToBake)
            : BakeSavedProfileInternal(profileToBake);

        if (Config.DeleteUnusedMaskFilesOnLayerRemove)
        {
            CleanupRemovedLayerMaskFiles(previousSavedProfile, profileToBake);
        }

        _workingEditProfile = null;
        _isEditMode = false;

        SyncPresentation();
        BakedCompleted?.Invoke(this, EventArgs.Empty);
        RaiseStateChanged();
        return ok;
    }

    private void CleanupRemovedLayerMaskFiles(DimmingProfile previousProfile, DimmingProfile savedProfile)
    {
        string masksDir = Path.GetFullPath(_profileRepository.GetMasksDirectory(savedProfile.Name));
        string masksDirWithSep = masksDir.EndsWith(Path.DirectorySeparatorChar)
            ? masksDir
            : masksDir + Path.DirectorySeparatorChar;

        var stillUsedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (MaskRegionLayer layer in savedProfile.Layers)
        {
            if (string.IsNullOrWhiteSpace(layer.PngFilePath))
            {
                continue;
            }

            string resolved = _profileRepository.ResolveLayerMaskPath(savedProfile.Name, layer.PngFilePath);
            stillUsedPaths.Add(Path.GetFullPath(resolved));
        }

        foreach (MaskRegionLayer oldLayer in previousProfile.Layers)
        {
            if (string.IsNullOrWhiteSpace(oldLayer.PngFilePath))
            {
                continue;
            }

            string resolvedOld = Path.GetFullPath(_profileRepository.ResolveLayerMaskPath(savedProfile.Name, oldLayer.PngFilePath));
            if (!resolvedOld.StartsWith(masksDirWithSep, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (stillUsedPaths.Contains(resolvedOld))
            {
                continue;
            }

            try
            {
                if (File.Exists(resolvedOld))
                {
                    File.Delete(resolvedOld);
                }
            }
            catch
            {
                // Best-effort cleanup; ignore transient file locks.
            }
        }
    }

    public void CancelEditMode()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_isEditMode)
        {
            return;
        }

        _workingEditProfile = null;
        _isEditMode = false;
        if (_renderer.IsInitialized)
        {
            _renderer.UnloadEditWorkspace();
            _renderer.TrimGpuResources();
        }

        SyncPresentation();
        RaiseStateChanged();
    }

    public bool RebakeSavedProfile()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_isEditMode)
        {
            return BakeAndExitEditMode();
        }

        bool ok = BakeSavedProfileInternal(ActiveProfile);
        SyncPresentation();
        RaiseStateChanged();
        return ok;
    }

    public bool ApplyGlobalToggleHotkey(HotkeyBinding binding)
    {
        Config.ToggleOverlayHotkey = binding;
        bool ok = _hotkeyService.Register(GlobalToggleHotkeyId, binding, out string? error);
        _lastHotkeyWarning = ok ? null : error;
        return ok;
    }

    public string ResolveLayerPath(string storedPath) =>
        _profileRepository.ResolveLayerMaskPath(ActiveProfile.Name, storedPath);

    private static int CountEnabledLayers(List<MaskRegionLayer>? layers)
    {
        if (layers is null) return 0;
        int count = 0;
        for (int i = 0; i < layers.Count; i++)
        {
            MaskRegionLayer l = layers[i];
            if (l.IsEnabled && !string.IsNullOrWhiteSpace(l.PngFilePath))
            {
                count++;
            }
        }
        return count;
    }

    private void SyncEnvironmentMonitorsRunningState()
    {
        if (Config.IsOverlayEnabled && !_disposed)
        {
            if (_environmentMonitor is not null)
            {
                if (!_environmentMonitor.IsRunning) _environmentMonitor.Start();
            }
            else
            {
                if (_activeWindowMonitor is { IsRunning: false }) _activeWindowMonitor.Start();
                if (_cursorTracker is { IsRunning: false }) _cursorTracker.Start();
            }
        }
        else
        {
            _environmentMonitor?.Stop();
            _activeWindowMonitor?.Stop();
            _cursorTracker?.Stop();
        }
    }

    private void HydrateMissingLayerMetadata(DimmingProfile profile, MonitorDescriptor fallbackMonitor)
    {
        List<MaskRegionLayer> layers = profile.Layers;
        for (int i = 0; i < layers.Count; i++)
        {
            MaskRegionLayer layer = layers[i];
            layer.ChannelMode = MaskChannelMode.AlphaChannel;

            if (layer.ReferenceMonitorWidth <= 0 || layer.ReferenceMonitorHeight <= 0)
            {
                layer.ReferenceMonitorWidth = fallbackMonitor.Width;
                layer.ReferenceMonitorHeight = fallbackMonitor.Height;
            }

            if (string.IsNullOrWhiteSpace(layer.PngFilePath))
            {
                continue;
            }

            if (layer.CachedImageWidth <= 0 || layer.CachedImageHeight <= 0)
            {
                try
                {
                    string resolved = _profileRepository.ResolveLayerMaskPath(profile.Name, layer.PngFilePath);
                    MaskImageInfo info = _maskSource.InspectImage(resolved);
                    layer.CachedImageWidth = info.Width;
                    layer.CachedImageHeight = info.Height;
                }
                catch
                {
                    // Handled during GPU load warnings.
                }
            }
        }
    }

    private bool LoadOrBakeSavedProfile(DimmingProfile profile)
    {
        MonitorDescriptor monitor = ActiveMonitor;
        HydrateMissingLayerMetadata(profile, monitor);

        bool hasEnabledLayers = CountEnabledLayers(profile.Layers) > 0;
        string bakedPngPath = _profileRepository.GetBakedOverlayPath(profile.Name);

        if (!hasEnabledLayers)
        {
            _hoverController.Clear();
            _environmentMonitor?.UpdateCursorTrackingRegion(monitor, PixelRect.Empty, 0, 0, 250);
            if (_renderer.IsInitialized)
            {
                _renderer.ClearIndependentLayers();
                _renderer.ClearBakedOverlay();
                _renderer.TrimGpuResources();
            }
            TryDeleteFileBestEffort(bakedPngPath);
            if (profile.BakedWidth != 0 || profile.BakedHeight != 0)
            {
                profile.BakedWidth = 0;
                profile.BakedHeight = 0;
                profile.BakedRegionX = 0;
                profile.BakedRegionY = 0;
                profile.BakedRegionWidth = 0;
                profile.BakedRegionHeight = 0;
                _profileRepository.SaveProfile(profile);
            }
            _lastBakeWarning = null;
            return true;
        }

        EnsureRendererInitialized();

        if (profile.UseIndependentLayers)
        {
            return LoadIndependentProfileInternal(profile);
        }

        _hoverController.Clear();
        _renderer.ClearIndependentLayers();

        // Fast path: stream pre-baked cropped PNG directly into 1 compact DirectComposition surface (zero SwapChain!)
        int regX = profile.BakedRegionWidth > 0 ? profile.BakedRegionX : 0;
        int regY = profile.BakedRegionHeight > 0 ? profile.BakedRegionY : 0;
        int regW = profile.BakedRegionWidth > 0 ? profile.BakedRegionWidth : monitor.Width;
        int regH = profile.BakedRegionHeight > 0 ? profile.BakedRegionHeight : monitor.Height;

        if (profile.BakedWidth == monitor.Width &&
            profile.BakedHeight == monitor.Height &&
            File.Exists(bakedPngPath) &&
            _renderer.TryLoadBakedOverlayFromFile(bakedPngPath, _maskSource, regX, regY, regW, regH))
        {
            _directBakedFileLoadCount++;
            _lastBakeWarning = null;
            _environmentMonitor?.UpdateCursorTrackingRegion(
                monitor,
                PixelRect.Empty,
                profile.HoverFadeOutDelayMs,
                profile.LinkHoverDelays ? profile.HoverFadeOutDelayMs : profile.HoverFadeInDelayMs,
                profile.HoverFadeDurationMs);
            return true;
        }

        // Resolution changed or baked_overlay.png missing -> re-bake from profile's Masks\ and save baked_overlay.png
        return BakeSavedProfileInternal(profile);
    }

    private bool LoadIndependentProfileInternal(DimmingProfile profile)
    {
        EnsureRendererInitialized();

        MonitorDescriptor monitor = ActiveMonitor;
        string bakedPngPath = _profileRepository.GetBakedOverlayPath(profile.Name);

        _hoverController.Clear();
        _environmentMonitor?.UpdateCursorTrackingRegion(monitor, PixelRect.Empty, 0, 0, 250);
        _renderer.ClearBakedOverlay();
        TryDeleteFileBestEffort(bakedPngPath);

        IReadOnlyList<string> warnings = _renderer.LoadIndependentLayers(
            profile,
            _maskSource,
            path => _profileRepository.ResolveLayerMaskPath(profile.Name, path));

        var trackedLayers = new List<IndependentLayerHoverController.TrackedLayer>(profile.Layers.Count);
        for (int i = 0; i < profile.Layers.Count; i++)
        {
            MaskRegionLayer layer = profile.Layers[i];
            if (!layer.IsEnabled || layer.IgnoreHover || string.IsNullOrWhiteSpace(layer.PngFilePath))
            {
                continue;
            }

            if (layer.ResolveEffectiveDimming(profile.GlobalDimmingStrength) <= 0.0005)
            {
                continue;
            }

            string resolvedPath = _profileRepository.ResolveLayerMaskPath(profile.Name, layer.PngFilePath);
            if (!File.Exists(resolvedPath))
            {
                continue;
            }

            try
            {
                (float sx, float sy, _) = layer.ComputeScaleForMonitor(monitor.Width, monitor.Height);
                int scaledX = (int)MathF.Round(layer.OffsetX * sx);
                int scaledY = (int)MathF.Round(layer.OffsetY * sy);
                int scaledW = Math.Max(1, (int)MathF.Round((layer.CachedImageWidth > 0 ? layer.CachedImageWidth : 1) * sx));
                int scaledH = Math.Max(1, (int)MathF.Round((layer.CachedImageHeight > 0 ? layer.CachedImageHeight : 1) * sy));

                LayerAlphaHitMap hitMap = _maskSource.BuildAlphaHitMap(resolvedPath, scaledX, scaledY, scaledW, scaledH);
                trackedLayers.Add(new IndependentLayerHoverController.TrackedLayer(layer.Id, hitMap));
            }
            catch
            {
                // Ignore hit-map load error; layer warning already captured by renderer.
            }
        }

        _maskSource.TrimCache();

        int fadeOutDelay = Math.Clamp(profile.HoverFadeOutDelayMs, 0, 5000);
        int fadeInDelay = profile.LinkHoverDelays ? fadeOutDelay : Math.Clamp(profile.HoverFadeInDelayMs, 0, 5000);
        int fadeDuration = Math.Clamp(profile.HoverFadeDurationMs, 50, 3000);

        _hoverController.Configure(trackedLayers, monitor, fadeOutDelay, fadeInDelay, fadeDuration);

        if (profile.BakedWidth != 0 || profile.BakedHeight != 0 || profile.BakedRegionWidth != 0)
        {
            profile.BakedWidth = 0;
            profile.BakedHeight = 0;
            profile.BakedRegionX = 0;
            profile.BakedRegionY = 0;
            profile.BakedRegionWidth = 0;
            profile.BakedRegionHeight = 0;
            _profileRepository.SaveProfile(profile);
        }

        _lastBakeWarning = warnings.Count > 0 ? string.Join(" | ", warnings) : null;
        return warnings.Count == 0;
    }

    private bool BakeSavedProfileInternal(DimmingProfile profile)
    {
        EnsureRendererInitialized();

        _hoverController.Clear();
        _renderer.ClearIndependentLayers();

        MonitorDescriptor monitor = ActiveMonitor;
        string bakedPngPath = _profileRepository.GetBakedOverlayPath(profile.Name);

        IReadOnlyList<string> warnings = _renderer.BakeProfileAndUnloadLayers(
            profile,
            _maskSource,
            path => _profileRepository.ResolveLayerMaskPath(profile.Name, path),
            bakedPngPath);

        if (!_renderer.HasBakedTexture)
        {
            profile.BakedWidth = 0;
            profile.BakedHeight = 0;
            profile.BakedRegionX = 0;
            profile.BakedRegionY = 0;
            profile.BakedRegionWidth = 0;
            profile.BakedRegionHeight = 0;
        }

        _profileRepository.SaveProfile(profile);
        _environmentMonitor?.UpdateCursorTrackingRegion(monitor, PixelRect.Empty, 0, 0, 250);

        _bakeGeneration++;
        _lastBakeWarning = warnings.Count > 0 ? string.Join(" | ", warnings) : null;
        return warnings.Count == 0;
    }

    private void RenderUnbakedWorkspaceCore(DimmingProfile workingProfile)
    {
        if (CountEnabledLayers(workingProfile.Layers) == 0)
        {
            if (_renderer.IsInitialized)
            {
                _renderer.SetVisible(false);
            }
            _overlayWindow.Hide();
            return;
        }

        EnsureRendererInitialized();
        _overlayWindow.ShowNoActivate();
        _renderer.SetVisible(true);
        IReadOnlyList<string> warnings = _renderer.RenderUnbakedEditPreview(
            workingProfile,
            _maskSource,
            _hoverState,
            path => _profileRepository.ResolveLayerMaskPath(workingProfile.Name, path));
        _lastBakeWarning = warnings.Count > 0 ? string.Join(" | ", warnings) : null;
    }

    private void RebindTargetMonitor(MonitorDescriptor monitor)
    {
        _lastBoundMonitor = monitor;
        _overlayWindow.MoveToMonitor(monitor);
        if (_renderer.IsInitialized)
        {
            _renderer.Resize(monitor.Width, monitor.Height);
            if (_renderer.HasIndependentLayers)
            {
                _hoverController.UpdateMonitorOffset(monitor);
            }
        }
    }

    private void SyncPresentation()
    {
        if (!Config.IsOverlayEnabled)
        {
            _hoverController.Stop(resetOpacitiesToVisible: true);
            if (_renderer.IsInitialized)
            {
                _renderer.SetVisible(false);
            }
            _overlayWindow.Hide();
            return;
        }

        if (_isEditMode && _showUnbakedOnMonitor && _workingEditProfile is not null)
        {
            _hoverController.Stop(resetOpacitiesToVisible: false);
            RenderUnbakedWorkspaceCore(_workingEditProfile);
            return;
        }

        if (!_renderer.IsInitialized)
        {
            _hoverController.Stop(resetOpacitiesToVisible: false);
            _overlayWindow.Hide();
            return;
        }

        if (ActiveProfile.UseIndependentLayers && _renderer.HasIndependentLayers)
        {
            _overlayWindow.ShowNoActivate();
            _renderer.SetVisible(true);
            _renderer.PresentIndependentLayers();
            _hoverController.Start();
            return;
        }

        _hoverController.Stop(resetOpacitiesToVisible: false);

        if (!_renderer.HasBakedTexture)
        {
            _renderer.SetVisible(false);
            _overlayWindow.Hide();
            return;
        }

        _overlayWindow.ShowNoActivate();
        _renderer.SetVisible(true);
        _renderer.RenderBaked(_hoverState);
    }

    private void OnDisplayEnvironmentChanged(object? sender, EventArgs e)
    {
        if (Interlocked.CompareExchange(ref _displayChangeQueued, 1, 0) == 0)
        {
            _dispatcher.BeginInvoke(_applyDisplayChangeDelegate);
        }
    }

    private void ApplyCoalescedDisplayEnvironmentChange()
    {
        Interlocked.Exchange(ref _displayChangeQueued, 0);
        if (_disposed) return;

        MonitorDescriptor? prev = _lastBoundMonitor;
        MonitorDescriptor resolved = _monitorService.ResolveTargetMonitor(Config.TargetMonitorDeviceName);
        bool resolutionChanged = prev is null || prev.Width != resolved.Width || prev.Height != resolved.Height;

        RebindTargetMonitor(resolved);

        // Reuse existing D3D11/D2D/DComp devices and only re-bake if the target monitor's physical resolution changed!
        if (!_isEditMode && (_renderer.IsInitialized || Config.IsOverlayEnabled) && (resolutionChanged || (!HasActiveOverlay && CountEnabledLayers(ActiveProfile.Layers) > 0)))
        {
            LoadOrBakeSavedProfile(ActiveProfile);
        }

        SyncPresentation();
        RaiseStateChanged();
    }

    private void OnDeviceRecreated(object? sender, EventArgs e)
    {
        if (Interlocked.CompareExchange(ref _deviceRecreatedQueued, 1, 0) == 0)
        {
            _dispatcher.BeginInvoke(_applyDeviceRecreatedDelegate);
        }
    }

    private void ApplyCoalescedDeviceRecreated()
    {
        Interlocked.Exchange(ref _deviceRecreatedQueued, 0);
        if (_disposed) return;

        LoadOrBakeSavedProfile(ActiveProfile);
        SyncPresentation();
        RaiseStateChanged();
    }

    private void OnActiveProfileChanged(object? sender, DimmingProfile profile)
    {
        if (_dispatcher.CheckAccess())
        {
            ApplyProfileSwitch(profile);
            return;
        }

        lock (_eventSync)
        {
            _pendingProfileSwitch = profile;
        }

        if (Interlocked.CompareExchange(ref _profileSwitchQueued, 1, 0) == 0)
        {
            _dispatcher.BeginInvoke(_applyProfileSwitchDelegate);
        }
    }

    private void ApplyCoalescedProfileSwitch()
    {
        Interlocked.Exchange(ref _profileSwitchQueued, 0);
        DimmingProfile? target;
        lock (_eventSync)
        {
            target = _pendingProfileSwitch;
            _pendingProfileSwitch = null;
        }
        if (target is not null)
        {
            ApplyProfileSwitch(target);
        }
    }

    private void ApplyProfileSwitch(DimmingProfile profile)
    {
        if (_disposed) return;

        if (!_isApplyingAutoProfileSwitch)
        {
            _autoSwitchFallbackProfileName = null;
        }

        // Reset any stale hover reveal state from the outgoing profile before loading the incoming profile.
        _hoverState = HoverRevealState.Inactive;
        lock (_eventSync)
        {
            _pendingHoverState = HoverRevealState.Inactive;
        }

        if (_isEditMode)
        {
            _workingEditProfile = null;
            _isEditMode = false;
            if (_renderer.IsInitialized)
            {
                _renderer.UnloadEditWorkspace();
            }
        }

        // NEVER change TargetMonitorDeviceName or any Application Settings when switching profiles!
        if (_renderer.IsInitialized || Config.IsOverlayEnabled)
        {
            LoadOrBakeSavedProfile(profile);
        }
        SyncPresentation();
        RaiseStateChanged();
    }

    private void OnHotkeyPressed(object? sender, int hotkeyId)
    {
        if (hotkeyId == GlobalToggleHotkeyId)
        {
            ToggleOverlay();
        }
    }

    private void OnForegroundWindowChanged(object? sender, ForegroundWindowInfo info)
    {
        // Fast zero-allocation synchronous execution when WinEventHook fires directly on the WPF STA thread!
        if (_dispatcher.CheckAccess())
        {
            HandleForegroundWindowCore(info);
            return;
        }

        lock (_eventSync)
        {
            _latestForegroundInfo = info;
        }

        if (Interlocked.CompareExchange(ref _foregroundQueued, 1, 0) == 0)
        {
            _dispatcher.BeginInvoke(_applyForegroundDelegate);
        }
    }

    private void ApplyCoalescedForegroundWindowChange()
    {
        Interlocked.Exchange(ref _foregroundQueued, 0);
        ForegroundWindowInfo info;
        lock (_eventSync)
        {
            info = _latestForegroundInfo;
        }
        HandleForegroundWindowCore(info);
    }

    private void HandleForegroundWindowCore(ForegroundWindowInfo info)
    {
        if (_disposed || !IsOverlayEnabled)
        {
            return;
        }

        if (!_isEditMode)
        {
            string? matchedProfile = _profileRepository.ResolveProfileForForegroundApp(info.ProcessName, info.WindowTitle);
            if (matchedProfile is not null)
            {
                if (!string.Equals(ActiveProfile.Name, matchedProfile, StringComparison.OrdinalIgnoreCase))
                {
                    _autoSwitchFallbackProfileName ??= ActiveProfile.Name;
                    _isApplyingAutoProfileSwitch = true;
                    try
                    {
                        _profileRepository.SetActiveProfile(matchedProfile);
                    }
                    finally
                    {
                        _isApplyingAutoProfileSwitch = false;
                    }
                }
            }
            else if (_autoSwitchFallbackProfileName is not null)
            {
                string fallback = _autoSwitchFallbackProfileName;
                _autoSwitchFallbackProfileName = null;
                if (!string.Equals(ActiveProfile.Name, fallback, StringComparison.OrdinalIgnoreCase))
                {
                    _isApplyingAutoProfileSwitch = true;
                    try
                    {
                        _profileRepository.SetActiveProfile(fallback);
                    }
                    finally
                    {
                        _isApplyingAutoProfileSwitch = false;
                    }
                }
            }
        }

        if (HasActiveOverlay && info.WindowHandle != _overlayWindow.Handle)
        {
            _overlayWindow.EnsureTopmost();
        }
    }

    private void OnHoverStateChanged(object? sender, HoverRevealState hoverState)
    {
        if (_dispatcher.CheckAccess())
        {
            ApplyHoverStateCore(hoverState);
            return;
        }

        lock (_eventSync)
        {
            _pendingHoverState = hoverState;
        }

        if (Interlocked.CompareExchange(ref _hoverQueued, 1, 0) == 0)
        {
            _dispatcher.BeginInvoke(_applyHoverDelegate);
        }
    }

    private void ApplyCoalescedHoverStateChange()
    {
        Interlocked.Exchange(ref _hoverQueued, 0);
        HoverRevealState state;
        lock (_eventSync)
        {
            state = _pendingHoverState;
        }
        ApplyHoverStateCore(state);
    }

    private void ApplyHoverStateCore(HoverRevealState hoverState)
    {
        if (_disposed) return;
        if (_hoverState == hoverState) return;

        _hoverState = hoverState;
        if (IsOverlayEnabled)
        {
            SyncPresentation();
        }
    }

    private static void TryDeleteFileBestEffort(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore transient lock
        }
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _overlayWindow.DisplayEnvironmentChanged -= OnDisplayEnvironmentChanged;
        _renderer.DeviceRecreated -= OnDeviceRecreated;
        _profileRepository.ActiveProfileChanged -= OnActiveProfileChanged;
        _hotkeyService.HotkeyPressed -= OnHotkeyPressed;

        if (_environmentMonitor is not null)
        {
            _environmentMonitor.ForegroundWindowChanged -= OnForegroundWindowChanged;
            _environmentMonitor.HoverStateChanged -= OnHoverStateChanged;
            _environmentMonitor.Dispose();
        }
        else
        {
            if (_activeWindowMonitor is not null)
            {
                _activeWindowMonitor.ForegroundWindowChanged -= OnForegroundWindowChanged;
                _activeWindowMonitor.Dispose();
            }

            if (_cursorTracker is not null)
            {
                _cursorTracker.HoverStateChanged -= OnHoverStateChanged;
                _cursorTracker.Dispose();
            }
        }

        _hoverController.Dispose();
        _maskEditorService?.Dispose();
        _hotkeyService.Dispose();
        _maskSource.Dispose();
        _renderer.Dispose();
        _overlayWindow.Dispose();
    }
}
