using System.IO;
using System.Windows.Threading;
using OledHelper.Abstractions;
using OledHelper.Models;

namespace OledHelper.Rendering;

/// <summary>
/// Event-driven coordinator implementing the Two-State Overlay Architecture with per-folder profiles:
/// 1) Baked Runtime State (Default): Renders 1 flattened GPU FP16 texture loaded from or saved to
///    <c>{profileName}\baked_overlay.png</c>; 0 per-layer bitmaps in RAM/VRAM.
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

    // Optional Phase 3–5 extension hooks
    private readonly IMaskEditorService? _maskEditorService;
    private readonly IActiveWindowMonitor? _activeWindowMonitor;
    private readonly ICursorTracker? _cursorTracker;

    private DimmingProfile? _workingEditProfile;
    private HoverRevealState _hoverState = HoverRevealState.Inactive;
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
        ICursorTracker? cursorTracker = null)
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

        _overlayWindow.DisplayEnvironmentChanged += OnDisplayEnvironmentChanged;
        _renderer.DeviceRecreated += OnDeviceRecreated;
        _profileRepository.ActiveProfileChanged += OnActiveProfileChanged;
        _hotkeyService.HotkeyPressed += OnHotkeyPressed;

        if (_activeWindowMonitor is not null)
        {
            _activeWindowMonitor.ForegroundWindowChanged += OnForegroundWindowChanged;
        }

        if (_cursorTracker is not null)
        {
            _cursorTracker.HoverStateChanged += OnHoverStateChanged;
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
            string profileBadge = $"[{ActiveProfile.Name}]";
            if (_isEditMode)
            {
                int editActive = _workingEditProfile?.Layers.Count(l => l.IsEnabled && !string.IsNullOrWhiteSpace(l.PngFilePath)) ?? 0;
                string syncNote = _showUnbakedOnMonitor ? "Live Target Monitor Sync ON" : "Target Monitor Showing Previous Bake";
                return $"{profileBadge} EDIT MODE • {editActive} Active Layer(s) • {syncNote}";
            }

            if (!IsOverlayEnabled)
            {
                return $"{profileBadge} Overlay Paused (Baked Texture Retained)";
            }

            if (!HasActiveOverlay)
            {
                return $"{profileBadge} Standby — Click 'Edit Overlay' to add PNG layers and Save";
            }

            MonitorDescriptor mon = ActiveMonitor;
            string hdrBadge = IsHdrColorSpaceActive ? "HDR" : "SDR";
            if (ActiveProfile.UseIndependentLayers && HasIndependentLayers)
            {
                return $"{profileBadge} Independent Layers • {mon.Width}×{mon.Height} {hdrBadge} • {IndependentLayerCount} Live Layer(s) • Hover Reveal";
            }

            int bakedCount = ActiveProfile.Layers.Count(l => l.IsEnabled && !string.IsNullOrWhiteSpace(l.PngFilePath));
            return $"{profileBadge} Baked Runtime • {mon.Width}×{mon.Height} {hdrBadge} • {bakedCount} Layer(s) • Compact Surface";
        }
    }

    public void Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        MonitorDescriptor monitor = _monitorService.ResolveTargetMonitor(Config.TargetMonitorDeviceName);
        _overlayWindow.MoveToMonitor(monitor);
        _renderer.Initialize(_overlayWindow.Handle, monitor.Width, monitor.Height);

        ApplyGlobalToggleHotkey(Config.ToggleOverlayHotkey);
        LoadOrBakeSavedProfile(ActiveProfile);
        SyncPresentation();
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
        SyncPresentation();
        RaiseStateChanged();
    }

    public void ToggleOverlay() => SetOverlayEnabled(!IsOverlayEnabled);

    /// <summary>
    /// Updates strictly global Application Settings (target monitor &amp; global hotkey) in root config.json.
    /// Never modifies any profile's settings beyond re-baking the active GPU overlay if monitor resolution changed.
    /// </summary>
    public void UpdateRuntimeSystemSettings(string targetMonitorDeviceName, HotkeyBinding toggleHotkey)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        MonitorDescriptor previousMonitor = ActiveMonitor;
        MonitorDescriptor resolvedNewMonitor = _monitorService.ResolveTargetMonitor(targetMonitorDeviceName);

        bool settingChanged = !string.Equals(
            Config.TargetMonitorDeviceName,
            targetMonitorDeviceName,
            StringComparison.OrdinalIgnoreCase);

        bool physicalMonitorChanged =
            !string.Equals(previousMonitor.DeviceName, resolvedNewMonitor.DeviceName, StringComparison.OrdinalIgnoreCase) ||
            previousMonitor.Width != resolvedNewMonitor.Width ||
            previousMonitor.Height != resolvedNewMonitor.Height ||
            previousMonitor.Left != resolvedNewMonitor.Left ||
            previousMonitor.Top != resolvedNewMonitor.Top;

        Config.TargetMonitorDeviceName = targetMonitorDeviceName;
        ApplyGlobalToggleHotkey(toggleHotkey);
        _profileRepository.SaveAppConfig();

        if (settingChanged || physicalMonitorChanged)
        {
            RebindTargetMonitor(targetMonitorDeviceName);
            if (!_isEditMode)
            {
                LoadOrBakeSavedProfile(ActiveProfile);
            }
            SyncPresentation();
        }

        RaiseStateChanged();
    }

    /// <summary>
    /// Enters Edit Mode, cloning the saved profile into an editable workspace so individual PNG layers
    /// can be loaded, positioned, overridden, and previewed before baking.
    /// </summary>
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

    /// <summary>
    /// Triggered strictly on user input changes while in Edit Mode.
    /// If <see cref="ShowUnbakedOnMonitor"/> is enabled, composites the unbaked workspace onto the target monitor.
    /// </summary>
    public void NotifyEditWorkspaceChanged()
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

        RaiseStateChanged();
    }

    /// <summary>
    /// Executes the 3-step Bake sequence for the active profile:
    /// 1) Imports masks into {profileName}\Masks\ and persists layer definitions to {profileName}\profile.json.
    /// 2) Flattens all enabled layers into 1 FP16 GPU texture AND writes {profileName}\baked_overlay.png on GPU.
    /// 3) Unloads all individual layer GPU bitmaps and Direct2D effects from RAM &amp; VRAM.
    /// </summary>
    public bool BakeAndExitEditMode()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        DimmingProfile profileToBake = _workingEditProfile?.Clone() ?? ActiveProfile.Clone();
        profileToBake.Name = ActiveProfile.Name;

        HydrateMissingLayerMetadata(profileToBake, ActiveMonitor);

        // Save first so any newly added external PNGs are copied into {profileName}\Masks\ with relative paths
        _profileRepository.SaveProfile(profileToBake);

        bool ok = profileToBake.UseIndependentLayers
            ? LoadIndependentProfileInternal(profileToBake)
            : BakeSavedProfileInternal(profileToBake);

        _workingEditProfile = null;
        _isEditMode = false;

        SyncPresentation();
        BakedCompleted?.Invoke(this, EventArgs.Empty);
        RaiseStateChanged();
        return ok;
    }

    /// <summary>
    /// Discards unsaved Edit Mode changes, unloads all individual layer GPU bitmaps, and restores the previous baked overlay.
    /// </summary>
    public void CancelEditMode()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_isEditMode)
        {
            return;
        }

        _workingEditProfile = null;
        _isEditMode = false;
        _renderer.UnloadEditWorkspace();
        _renderer.TrimGpuResources();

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

    private void HydrateMissingLayerMetadata(DimmingProfile profile, MonitorDescriptor fallbackMonitor)
    {
        foreach (MaskRegionLayer layer in profile.Layers)
        {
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

        bool hasEnabledLayers = profile.Layers.Any(l => l.IsEnabled && !string.IsNullOrWhiteSpace(l.PngFilePath));
        string bakedPngPath = _profileRepository.GetBakedOverlayPath(profile.Name);

        if (!hasEnabledLayers)
        {
            _hoverController.Clear();
            _renderer.ClearIndependentLayers();
            _renderer.ClearBakedOverlay();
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
            _renderer.TrimGpuResources();
            _lastBakeWarning = null;
            return true;
        }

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
            return true;
        }

        // Resolution changed or baked_overlay.png missing -> re-bake from profile's Masks\ and save baked_overlay.png
        return BakeSavedProfileInternal(profile);
    }

    private bool LoadIndependentProfileInternal(DimmingProfile profile)
    {
        MonitorDescriptor monitor = ActiveMonitor;
        string bakedPngPath = _profileRepository.GetBakedOverlayPath(profile.Name);

        _hoverController.Clear();
        _renderer.ClearBakedOverlay();
        TryDeleteFileBestEffort(bakedPngPath);

        IReadOnlyList<string> warnings = _renderer.LoadIndependentLayers(
            profile,
            _maskSource,
            path => _profileRepository.ResolveLayerMaskPath(profile.Name, path));

        var trackedLayers = new List<IndependentLayerHoverController.TrackedLayer>();
        foreach (MaskRegionLayer layer in profile.Layers)
        {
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

        _bakeGeneration++;
        _lastBakeWarning = warnings.Count > 0 ? string.Join(" | ", warnings) : null;
        return warnings.Count == 0;
    }

    private void RenderUnbakedWorkspaceCore(DimmingProfile workingProfile)
    {
        bool anyEnabledLayer = workingProfile.Layers.Any(l =>
            l.IsEnabled && !string.IsNullOrWhiteSpace(l.PngFilePath));

        if (!anyEnabledLayer)
        {
            _renderer.SetVisible(false);
            _overlayWindow.Hide();
            return;
        }

        _overlayWindow.ShowNoActivate();
        _renderer.SetVisible(true);
        IReadOnlyList<string> warnings = _renderer.RenderUnbakedEditPreview(
            workingProfile,
            _maskSource,
            _hoverState,
            path => _profileRepository.ResolveLayerMaskPath(workingProfile.Name, path));
        _lastBakeWarning = warnings.Count > 0 ? string.Join(" | ", warnings) : null;
    }

    private void RebindTargetMonitor(string? targetDeviceName)
    {
        MonitorDescriptor monitor = _monitorService.ResolveTargetMonitor(targetDeviceName);
        _overlayWindow.MoveToMonitor(monitor);
        _renderer.Resize(monitor.Width, monitor.Height);
    }

    private void SyncPresentation()
    {
        if (!Config.IsOverlayEnabled)
        {
            _hoverController.Stop(resetOpacitiesToVisible: true);
            _renderer.SetVisible(false);
            _overlayWindow.Hide();
            return;
        }

        if (_isEditMode && _showUnbakedOnMonitor && _workingEditProfile is not null)
        {
            _hoverController.Stop(resetOpacitiesToVisible: false);
            RenderUnbakedWorkspaceCore(_workingEditProfile);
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
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            RebindTargetMonitor(Config.TargetMonitorDeviceName);
            if (!_isEditMode)
            {
                LoadOrBakeSavedProfile(ActiveProfile);
            }
            SyncPresentation();
            RaiseStateChanged();
        });
    }

    private void OnDeviceRecreated(object? sender, EventArgs e)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            LoadOrBakeSavedProfile(ActiveProfile);
            SyncPresentation();
            RaiseStateChanged();
        });
    }

    private void OnActiveProfileChanged(object? sender, DimmingProfile profile)
    {
        void ApplySwitch()
        {
            if (_disposed) return;
            if (_isEditMode)
            {
                _workingEditProfile = null;
                _isEditMode = false;
                _renderer.UnloadEditWorkspace();
            }

            // NEVER change TargetMonitorDeviceName or any Application Settings when switching profiles!
            LoadOrBakeSavedProfile(profile);
            SyncPresentation();
            RaiseStateChanged();
        }

        if (_dispatcher.CheckAccess())
        {
            ApplySwitch();
        }
        else
        {
            _dispatcher.BeginInvoke(ApplySwitch);
        }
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
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !IsOverlayEnabled || !HasActiveOverlay) return;
            _overlayWindow.EnsureTopmost();
        });
    }

    private void OnHoverStateChanged(object? sender, HoverRevealState hoverState)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            _hoverState = hoverState;
            if (IsOverlayEnabled)
            {
                SyncPresentation();
            }
        });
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

        _hoverController.Dispose();
        _maskEditorService?.Dispose();
        _hotkeyService.Dispose();
        _maskSource.Dispose();
        _renderer.Dispose();
        _overlayWindow.Dispose();
    }
}
