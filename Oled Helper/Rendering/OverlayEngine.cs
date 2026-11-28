using System.Windows.Threading;
using OledHelper.Abstractions;
using OledHelper.Infrastructure;
using OledHelper.Models;

namespace OledHelper.Rendering;

/// <summary>
/// Event-driven coordinator implementing the Two-State Overlay Architecture:
/// 1) Baked Runtime State (Default): Renders 1 flattened GPU FP16 texture; 0 per-layer bitmaps in RAM/VRAM.
/// 2) Edit Mode State: Loads per-layer PNGs into GPU workspace for positioning, overrides, and outward feathering,
///    optionally mirroring unbaked edits to the target monitor until <see cref="BakeAndExitEditMode"/> flattens and unloads them.
/// </summary>
public sealed class OverlayEngine : IDisposable
{
    public const int GlobalToggleHotkeyId = 1001;

    private readonly Dispatcher _dispatcher;
    private readonly IDisplayMonitorService _monitorService;
    private readonly IMaskSource _maskSource;
    private readonly SingleProfileRepositoryAdapter _profileRepository;
    private readonly IOverlayWindow _overlayWindow;
    private readonly IOverlayRenderer _renderer;
    private readonly IGlobalHotkeyService _hotkeyService;

    // Optional Phase 3–5 extension hooks
    private readonly IMaskEditorService? _maskEditorService;
    private readonly IActiveWindowMonitor? _activeWindowMonitor;
    private readonly ICursorTracker? _cursorTracker;

    private DimmingProfile? _workingEditProfile;
    private HoverRevealState _hoverState = HoverRevealState.Inactive;
    private bool _isEditMode;
    private bool _showUnbakedOnMonitor = true;
    private int _bakeGeneration;
    private string? _lastBakeWarning;
    private string? _lastHotkeyWarning;
    private bool _disposed;

    public OverlayEngine(
        Dispatcher dispatcher,
        IDisplayMonitorService monitorService,
        IMaskSource maskSource,
        SingleProfileRepositoryAdapter profileRepository,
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

    public AppConfig Config => _profileRepository.CurrentConfig;
    public DimmingProfile ActiveProfile => _profileRepository.GetActive();
    public DimmingProfile? WorkingEditProfile => _workingEditProfile;
    public MonitorDescriptor ActiveMonitor => _overlayWindow.CurrentMonitor ?? _monitorService.ResolveTargetMonitor(ActiveProfile.TargetMonitorDeviceName);

    public bool IsOverlayEnabled => Config.IsOverlayEnabled;
    public bool IsEditMode => _isEditMode;
    public bool ShowUnbakedOnMonitor => _showUnbakedOnMonitor;
    public bool IsHdrColorSpaceActive => _renderer.IsHdrColorSpaceActive;
    public bool HasBakedTexture => _renderer.HasBakedTexture;
    public int LoadedEditLayerBitmapCount => _renderer.LoadedEditLayerBitmapCount;
    public int BakeGeneration => _bakeGeneration;
    public string? LastBakeWarning => _lastBakeWarning;
    public string? LastHotkeyWarning => _lastHotkeyWarning;

    public string StatusSummary
    {
        get
        {
            if (_isEditMode)
            {
                int editActive = _workingEditProfile?.Layers.Count(l => l.IsEnabled && !string.IsNullOrWhiteSpace(l.PngFilePath)) ?? 0;
                string syncNote = _showUnbakedOnMonitor ? "Live Target Monitor Sync ON" : "Target Monitor Showing Previous Bake";
                return $"EDIT MODE • {editActive} Active Layer(s) • {syncNote}";
            }

            if (!IsOverlayEnabled)
            {
                return "Overlay Paused (Baked Texture Retained)";
            }

            if (!HasBakedTexture)
            {
                return "Standby — Click 'Edit Overlay' to add PNG layers and Bake";
            }

            MonitorDescriptor mon = ActiveMonitor;
            string hdrBadge = IsHdrColorSpaceActive ? "scRGB FP16" : "FP16 Linear";
            int bakedCount = ActiveProfile.Layers.Count(l => l.IsEnabled && !string.IsNullOrWhiteSpace(l.PngFilePath));
            return $"Baked Runtime • {mon.Width}×{mon.Height} {hdrBadge} • {bakedCount} Layer(s) Flattened • 0 Edit Buffers";
        }
    }

    public void Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        DimmingProfile profile = ActiveProfile;
        MonitorDescriptor monitor = _monitorService.ResolveTargetMonitor(profile.TargetMonitorDeviceName);
        HydrateMissingLayerMetadata(profile, monitor);
        _overlayWindow.MoveToMonitor(monitor);
        _renderer.Initialize(_overlayWindow.Handle, monitor.Width, monitor.Height);

        ApplyGlobalToggleHotkey(Config.ToggleOverlayHotkey);
        BakeSavedProfileInternal(profile);
        SyncPresentation();
    }

    public void SaveConfigState()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _profileRepository.SaveConfigState();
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
        _profileRepository.SaveConfigState();
        SyncPresentation();
        RaiseStateChanged();
    }

    public void ToggleOverlay() => SetOverlayEnabled(!IsOverlayEnabled);

    public void UpdateRuntimeSystemSettings(string targetMonitorDeviceName, HotkeyBinding toggleHotkey)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        MonitorDescriptor previousMonitor = ActiveMonitor;
        MonitorDescriptor resolvedNewMonitor = _monitorService.ResolveTargetMonitor(targetMonitorDeviceName);

        bool settingChanged = !string.Equals(
            ActiveProfile.TargetMonitorDeviceName,
            targetMonitorDeviceName,
            StringComparison.OrdinalIgnoreCase);

        bool physicalMonitorChanged =
            !string.Equals(previousMonitor.DeviceName, resolvedNewMonitor.DeviceName, StringComparison.OrdinalIgnoreCase) ||
            previousMonitor.Width != resolvedNewMonitor.Width ||
            previousMonitor.Height != resolvedNewMonitor.Height ||
            previousMonitor.Left != resolvedNewMonitor.Left ||
            previousMonitor.Top != resolvedNewMonitor.Top;

        ActiveProfile.TargetMonitorDeviceName = targetMonitorDeviceName;
        if (_isEditMode && _workingEditProfile is not null)
        {
            _workingEditProfile.TargetMonitorDeviceName = targetMonitorDeviceName;
        }

        ApplyGlobalToggleHotkey(toggleHotkey);
        _profileRepository.SaveConfigState();

        if (settingChanged || physicalMonitorChanged)
        {
            RebindTargetMonitor(targetMonitorDeviceName);
            if (!_isEditMode)
            {
                // Automatically re-bake scaled single texture for the new monitor and unload all temp layer bitmaps.
                BakeSavedProfileInternal(ActiveProfile);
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
    /// Executes the 3-step Bake sequence:
    /// 1) Flattens all enabled layers, coordinates, dimming overrides &amp; outward gradients into 1 final FP16 GPU texture.
    /// 2) Persists all individual layer definitions to config.json for future Edit Mode sessions.
    /// 3) Unloads all individual layer GPU bitmaps and Direct2D effects from RAM &amp; VRAM.
    /// </summary>
    public bool BakeAndExitEditMode()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        DimmingProfile profileToBake = _workingEditProfile?.Clone() ?? ActiveProfile.Clone();

        bool monitorChanged = !string.Equals(
            ActiveProfile.TargetMonitorDeviceName,
            profileToBake.TargetMonitorDeviceName,
            StringComparison.OrdinalIgnoreCase);

        if (monitorChanged)
        {
            RebindTargetMonitor(profileToBake.TargetMonitorDeviceName);
        }

        HydrateMissingLayerMetadata(profileToBake, ActiveMonitor);

        // Persist all individual layer definitions & global defaults to JSON config
        _profileRepository.SaveProfile(profileToBake);

        // Flatten into 1 GPU texture & deterministically unload all individual layer bitmaps/effects
        bool ok = BakeSavedProfileInternal(profileToBake);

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

        RebindTargetMonitor(ActiveProfile.TargetMonitorDeviceName);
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

    private void HydrateMissingLayerMetadata(DimmingProfile profile, MonitorDescriptor fallbackMonitor)
    {
        foreach (MaskRegionLayer layer in profile.Layers)
        {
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
                    MaskImageInfo info = _maskSource.InspectImage(layer.PngFilePath);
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

    private bool BakeSavedProfileInternal(DimmingProfile profile)
    {
        IReadOnlyList<string> warnings = _renderer.BakeProfileAndUnloadLayers(profile, _maskSource);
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
        IReadOnlyList<string> warnings = _renderer.RenderUnbakedEditPreview(workingProfile, _maskSource, _hoverState);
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
            _renderer.SetVisible(false);
            _overlayWindow.Hide();
            return;
        }

        if (_isEditMode && _showUnbakedOnMonitor && _workingEditProfile is not null)
        {
            RenderUnbakedWorkspaceCore(_workingEditProfile);
            return;
        }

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
            RebindTargetMonitor(ActiveProfile.TargetMonitorDeviceName);
            if (!_isEditMode)
            {
                BakeSavedProfileInternal(ActiveProfile);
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
            BakeSavedProfileInternal(ActiveProfile);
            SyncPresentation();
            RaiseStateChanged();
        });
    }

    private void OnActiveProfileChanged(object? sender, DimmingProfile profile)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || _isEditMode) return;
            RebindTargetMonitor(profile.TargetMonitorDeviceName);
            BakeSavedProfileInternal(profile);
            SyncPresentation();
            RaiseStateChanged();
        });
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
            if (_disposed || !IsOverlayEnabled || !HasBakedTexture) return;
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

        _maskEditorService?.Dispose();
        _hotkeyService.Dispose();
        _maskSource.Dispose();
        _renderer.Dispose();
        _overlayWindow.Dispose();
    }
}
