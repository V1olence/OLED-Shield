using System.Windows;
using OledHelper.Abstractions;
using OledHelper.Infrastructure;
using OledHelper.Models;
using OledHelper.Rendering;
using OledHelper.UI;

namespace OledHelper;

/// <summary>
/// Background host application coordinating the system tray, settings UI, and native DirectComposition overlay engine.
/// </summary>
public partial class App : Application
{
    private IConfigStore? _configStore;
    private IProfileRepository? _profileRepository;
    private IDisplayMonitorService? _monitorService;
    private IMaskSource? _maskSource;
    private OverlayEngine? _overlayEngine;
    private TrayIconManager? _trayIconManager;
    private SettingsWindow? _settingsWindow;
    private bool _isShuttingDown;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Force WPF configuration/preview windows onto MIL software rendering so WPF never spins up a parallel
        // Direct3D 9Ex (d3d9.dll) GPU context that permanently hoards VRAM after closing to tray or interferes with game VRR.
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        base.OnStartup(e);

        _configStore = new JsonConfigStore();
        AppConfig config = _configStore.Load();
        _profileRepository = new FolderProfileRepository(_configStore, config);

        _monitorService = new DisplayMonitorService();
        MonitorDescriptor targetMonitor = _monitorService.ResolveTargetMonitor(_profileRepository.CurrentConfig.TargetMonitorDeviceName);

        _maskSource = new WicMaskSource();
        var hotkeyService = new GlobalHotkeyService();
        var overlayWindow = new Win32OverlayWindow(targetMonitor);
        var renderer = new DCompOverlayRenderer();
        var activeWindowMonitor = new WinEventActiveWindowMonitor(
            Dispatcher,
            () => _profileRepository.HasAnyAppProfileBindings);
        var environmentMonitor = new OverlayEnvironmentMonitor(activeWindowMonitor);

        _overlayEngine = new OverlayEngine(
            Dispatcher,
            _monitorService,
            _maskSource,
            _profileRepository,
            overlayWindow,
            renderer,
            hotkeyService,
            environmentMonitor: environmentMonitor);

        _overlayEngine.Initialize();

        _trayIconManager = new TrayIconManager(
            _overlayEngine,
            OpenSettingsWindow,
            ExitApplication);

        bool forceSettings = e.Args.Contains("--settings", StringComparer.OrdinalIgnoreCase);
        if (!_profileRepository.CurrentConfig.StartMinimizedToTray || forceSettings)
        {
            OpenSettingsWindow();
            MemoryOptimizer.ScheduleDeferredCompactAndTrim(Dispatcher, trimWorkingSet: true, delayMs: 350);
        }
        else
        {
            MemoryOptimizer.ScheduleDeferredCompactAndTrim(Dispatcher, trimWorkingSet: true, delayMs: 250);
        }
    }

    private void OpenSettingsWindow()
    {
        if (_overlayEngine is null || _monitorService is null || _maskSource is null || _configStore is null)
        {
            return;
        }

        if (_settingsWindow is { IsLoaded: true })
        {
            if (_settingsWindow.WindowState == WindowState.Minimized)
            {
                _settingsWindow.WindowState = WindowState.Normal;
            }
            _settingsWindow.Activate();
            return;
        }

        var viewModel = new SettingsViewModel(_overlayEngine, _monitorService, _maskSource, _configStore);
        _settingsWindow = new SettingsWindow(viewModel);
        _settingsWindow.Closed += (_, _) =>
        {
            if (_overlayEngine.IsEditMode)
            {
                _overlayEngine.CancelEditMode();
            }
            _settingsWindow = null;

            if (!_isShuttingDown && !_overlayEngine.Config.MinimizeToTrayOnClose)
            {
                ExitApplication();
                return;
            }

            if (!_isShuttingDown)
            {
                // Minimized to tray -> defer compaction & working-set trim until SettingsWindow has fully unwound off the WPF stack.
                MemoryOptimizer.ScheduleDeferredCompactAndTrim(Dispatcher, trimWorkingSet: true, delayMs: 220);
            }
        };
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void ExitApplication()
    {
        if (_isShuttingDown)
        {
            return;
        }

        _isShuttingDown = true;
        _settingsWindow?.Close();
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayIconManager?.Dispose();
        _trayIconManager = null;

        _overlayEngine?.Dispose();
        _overlayEngine = null;

        base.OnExit(e);
    }
}
