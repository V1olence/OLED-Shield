using System.IO;
using System.Windows.Threading;
using OledHelper.Abstractions;
using OledHelper.Infrastructure;
using OledHelper.Models;

namespace OledHelper.Rendering;

/// <summary>
/// Event-driven coordinator connecting the native Win32 overlay window, the DirectComposition scRGB renderer,
/// mask loading/watching, profile settings, and optional Phase 3–5 extension services.
/// Zero idle overhead: renders strictly in response to state transitions.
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

    // Optional future-phase extension hooks (Phases 3–5)
    private readonly IMaskEditorService? _maskEditorService;
    private readonly IActiveWindowMonitor? _activeWindowMonitor;
    private readonly ICursorTracker? _cursorTracker;

    private MaskBuffer? _currentMask;
    private HoverRevealState _hoverState = HoverRevealState.Inactive;
    private string? _lastMaskError;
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
        _maskSource.MaskFileChanged += OnMaskFileChanged;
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

    public AppConfig Config => _profileRepository.CurrentConfig;
    public DimmingProfile ActiveProfile => _profileRepository.GetActive();
    public MonitorDescriptor ActiveMonitor => _overlayWindow.CurrentMonitor ?? _monitorService.ResolveTargetMonitor(ActiveProfile.TargetMonitorDeviceName);
    public MaskBuffer? CurrentMask => _currentMask;
    public bool IsOverlayEnabled => Config.IsOverlayEnabled;
    public bool IsHdrColorSpaceActive => _renderer.IsHdrColorSpaceActive;
    public string? LastMaskError => _lastMaskError;
    public string? LastHotkeyWarning => _lastHotkeyWarning;

    public string StatusSummary
    {
        get
        {
            if (!IsOverlayEnabled)
            {
                return "Overlay Paused";
            }

            if (_lastMaskError is not null)
            {
                return $"Mask Error: {_lastMaskError}";
            }

            if (_currentMask is null)
            {
                return "Ready — No mask image selected";
            }

            MonitorDescriptor mon = ActiveMonitor;
            string hdrBadge = IsHdrColorSpaceActive ? "scRGB FP16 (HDR-Safe)" : "FP16 Linear";
            int pct = (int)Math.Round(ActiveProfile.MasterDimmingStrength * 100.0);
            return $"Active • {mon.Width}×{mon.Height} • {hdrBadge} • {Path.GetFileName(_currentMask.SourcePath)} ({pct}%)";
        }
    }

    public void Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        DimmingProfile profile = ActiveProfile;
        MonitorDescriptor monitor = _monitorService.ResolveTargetMonitor(profile.TargetMonitorDeviceName);
        _overlayWindow.MoveToMonitor(monitor);
        _renderer.Initialize(_overlayWindow.Handle, monitor.Width, monitor.Height);

        ApplyGlobalToggleHotkey(Config.ToggleOverlayHotkey);
        LoadMaskForProfile(profile);
        SyncVisibilityAndCompose();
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
        SyncVisibilityAndCompose();
        RaiseStateChanged();
    }

    public void ToggleOverlay() => SetOverlayEnabled(!IsOverlayEnabled);

    public bool ReloadMask()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        bool ok = LoadMaskForProfile(ActiveProfile);
        SyncVisibilityAndCompose();
        RaiseStateChanged();
        return ok;
    }

    /// <summary>
    /// Adjusts the live master dimming opacity on the GPU without touching disk or re-uploading the mask texture.
    /// </summary>
    public void PreviewMasterDimmingStrength(double strength)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ActiveProfile.MasterDimmingStrength = Math.Clamp(strength, 0.0, 1.0);
        if (IsOverlayEnabled && _currentMask is not null)
        {
            ComposeCurrentFrame();
        }
        RaiseStateChanged();
    }

    public void ApplySettings(
        DimmingProfile updatedProfile,
        HotkeyBinding toggleHotkey,
        bool watchMaskFileChanges,
        bool isOverlayEnabled)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(updatedProfile);

        DimmingProfile previous = ActiveProfile.Clone();
        Config.IsOverlayEnabled = isOverlayEnabled;
        Config.WatchMaskFileChanges = watchMaskFileChanges;
        Config.ToggleOverlayHotkey = toggleHotkey;

        ApplyGlobalToggleHotkey(toggleHotkey);

        bool monitorChanged = !string.Equals(
            previous.TargetMonitorDeviceName,
            updatedProfile.TargetMonitorDeviceName,
            StringComparison.OrdinalIgnoreCase);

        bool maskReloadRequired =
            !string.Equals(previous.MaskFilePath, updatedProfile.MaskFilePath, StringComparison.OrdinalIgnoreCase) ||
            previous.ChannelMode != updatedProfile.ChannelMode ||
            _currentMask is null;

        _profileRepository.SaveProfile(updatedProfile);

        if (monitorChanged)
        {
            RebindTargetMonitor(updatedProfile.TargetMonitorDeviceName);
        }

        if (maskReloadRequired)
        {
            LoadMaskForProfile(updatedProfile);
        }
        else
        {
            _maskSource.WatchFile(updatedProfile.MaskFilePath, Config.WatchMaskFileChanges);
        }

        SyncVisibilityAndCompose();
        RaiseStateChanged();
    }

    public bool ApplyGlobalToggleHotkey(HotkeyBinding binding)
    {
        Config.ToggleOverlayHotkey = binding;
        bool ok = _hotkeyService.Register(GlobalToggleHotkeyId, binding, out string? error);
        _lastHotkeyWarning = ok ? null : error;
        return ok;
    }

    private bool LoadMaskForProfile(DimmingProfile profile)
    {
        _lastMaskError = null;

        if (string.IsNullOrWhiteSpace(profile.MaskFilePath))
        {
            _currentMask = null;
            _renderer.SetMask(null);
            _maskSource.WatchFile(null, false);
            return true;
        }

        try
        {
            MaskBuffer mask = _maskSource.LoadFromFile(profile.MaskFilePath, profile.ChannelMode);
            _currentMask = mask;
            _renderer.SetMask(mask);
            _maskSource.WatchFile(profile.MaskFilePath, Config.WatchMaskFileChanges);
            return true;
        }
        catch (Exception ex)
        {
            _currentMask = null;
            _renderer.SetMask(null);
            _maskSource.WatchFile(profile.MaskFilePath, Config.WatchMaskFileChanges);
            _lastMaskError = ex.Message;
            return false;
        }
    }

    private void RebindTargetMonitor(string? targetDeviceName)
    {
        MonitorDescriptor monitor = _monitorService.ResolveTargetMonitor(targetDeviceName);
        _overlayWindow.MoveToMonitor(monitor);
        _renderer.Resize(monitor.Width, monitor.Height);
    }

    private void SyncVisibilityAndCompose()
    {
        bool shouldShow = Config.IsOverlayEnabled && _currentMask is not null;

        if (!shouldShow)
        {
            _renderer.SetVisible(false);
            _overlayWindow.Hide();
            return;
        }

        _overlayWindow.ShowNoActivate();
        _renderer.SetVisible(true);
        ComposeCurrentFrame();
    }

    private void ComposeCurrentFrame()
    {
        DimmingProfile profile = ActiveProfile;
        var renderParams = new OverlayRenderParams(
            MasterOpacity: (float)Math.Clamp(profile.MasterDimmingStrength, 0.0, 1.0),
            ScaleMode: profile.ScaleMode,
            HoverState: _hoverState);

        _renderer.Render(renderParams);
    }

    private void OnDisplayEnvironmentChanged(object? sender, EventArgs e)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            RebindTargetMonitor(ActiveProfile.TargetMonitorDeviceName);
            SyncVisibilityAndCompose();
            RaiseStateChanged();
        });
    }

    private void OnDeviceRecreated(object? sender, EventArgs e)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            _renderer.SetMask(_currentMask);
            SyncVisibilityAndCompose();
            RaiseStateChanged();
        });
    }

    private void OnMaskFileChanged(object? sender, string changedPath)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            ReloadMask();
        });
    }

    private void OnActiveProfileChanged(object? sender, DimmingProfile profile)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            RebindTargetMonitor(profile.TargetMonitorDeviceName);
            LoadMaskForProfile(profile);
            SyncVisibilityAndCompose();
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
        // Phase 4 extension hook: match ForegroundWindowInfo.ProcessName / WindowTitle to bound profiles,
        // and re-assert topmost z-order when borderless fullscreen windows change focus.
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !IsOverlayEnabled || _currentMask is null) return;
            _overlayWindow.EnsureTopmost();
        });
    }

    private void OnHoverStateChanged(object? sender, HoverRevealState hoverState)
    {
        // Phase 5 extension hook: event-driven opacity modulation when cursor enters dimmed regions.
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            _hoverState = hoverState;
            if (IsOverlayEnabled && _currentMask is not null)
            {
                ComposeCurrentFrame();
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
        _maskSource.MaskFileChanged -= OnMaskFileChanged;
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
