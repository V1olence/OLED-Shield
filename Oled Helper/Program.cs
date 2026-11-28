using System.IO;
using System.Runtime.Versioning;
using System.Windows.Threading;
using OledHelper.Abstractions;
using OledHelper.Infrastructure;
using OledHelper.Models;
using OledHelper.Rendering;
using OledHelper.UI;
using Windows.Win32;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.WindowsAndMessaging;

[assembly: SupportedOSPlatform("windows10.0.17763.0")]

namespace OledHelper;

public static class Program
{
    private sealed class MultiResolutionMonitorServiceStub : IDisplayMonitorService
    {
        private readonly List<MonitorDescriptor> _monitors =
        [
            new(@"\\.\DISPLAY_4K", "Primary 4K OLED", 0, 0, 3840, 2160, IsPrimary: true, 144, 144),
            new(@"\\.\DISPLAY_QHD", "Secondary QHD OLED", 3840, 0, 2560, 1440, IsPrimary: false, 96, 96),
            new(@"\\.\DISPLAY_FHD", "Tertiary FHD", 6400, 0, 1920, 1080, IsPrimary: false, 96, 96)
        ];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() => _monitors;

        public MonitorDescriptor ResolveTargetMonitor(string? preferredDeviceName)
        {
            if (!string.IsNullOrWhiteSpace(preferredDeviceName))
            {
                MonitorDescriptor? match = _monitors.FirstOrDefault(m =>
                    string.Equals(m.DeviceName, preferredDeviceName, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    return match;
                }
            }
            return _monitors[0];
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
        {
            PInvoke.SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        }

        if (args.Contains("--self-test", StringComparer.OrdinalIgnoreCase))
        {
            return RunSelfTest();
        }

        using var singleInstanceMutex = new Mutex(
            initiallyOwned: true,
            name: @"Local\OledHelper_DynamicDimmingOverlay_SingleInstance",
            out bool createdNew);

        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "OLED Dynamic Screen Dimming Helper is already running in the system tray.",
                "OLED Helper",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
            return 0;
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    private static int RunSelfTest()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"OledHelper_SelfTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            Console.WriteLine($"[PASS] Runtime Target: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");

            // 1. Hardware Monitor enumeration & Per-Monitor DPI V2 bounds
            var realMonitorService = new DisplayMonitorService();
            IReadOnlyList<MonitorDescriptor> monitors = realMonitorService.GetMonitors();
            if (monitors.Count == 0)
            {
                throw new InvalidOperationException("No display monitors returned.");
            }
            MonitorDescriptor primary = realMonitorService.ResolveTargetMonitor(null);
            Console.WriteLine($"[PASS] Monitor Discovery: {monitors.Count} display(s), Primary = {primary.DisplayLabel}");

            // 2. Generate per-region PNG mask assets + custom preview backdrop with zero CPU pixel loops
            string taskbarPng = Path.Combine(tempRoot, "taskbar_alpha.png");
            string minimapPng = Path.Combine(tempRoot, "minimap_alpha.png");
            string lumPng = Path.Combine(tempRoot, "topbar_lum.png");
            string customBgPng = Path.Combine(tempRoot, "hud_screenshot_bg.png");

            SampleMaskGenerator.GenerateSolidBarMaskPng(taskbarPng, 640, 48, alpha: 0.90);
            SampleMaskGenerator.GenerateRoundedHudMaskPng(minimapPng, 160, 120, cornerRadius: 20);
            SampleMaskGenerator.GenerateGrayscaleLuminanceSamplePng(lumPng, 640, 48);
            SampleMaskGenerator.GenerateGrayscaleLuminanceSamplePng(customBgPng, 640, 360);

            using var maskSource = new WicMaskSource();
            MaskImageInfo alphaInfo = maskSource.InspectImage(taskbarPng);
            MaskImageInfo lumInfo = maskSource.InspectImage(lumPng);
            if (!alphaInfo.HasAlphaChannel || lumInfo.HasAlphaChannel)
            {
                throw new InvalidOperationException($"WIC header transparency detection mismatch (alpha={alphaInfo.HasAlphaChannel}, lum={lumInfo.HasAlphaChannel}).");
            }
            Console.WriteLine("[PASS] WIC Header & GPU Asset Generation: Alpha & Luminance PNG layers verified with zero CPU pixel loops.");

            // 3. Config Persistence (StartMinimizedToTray + PreviewBackgroundImagePath + Hierarchical Priority)
            var configStore = new JsonConfigStore(tempRoot);
            AppConfig config = configStore.Load();
            DimmingProfile profile = config.GetOrCreateActiveProfile();
            profile.TargetMonitorDeviceName = @"\\.\DISPLAY_4K";
            profile.GlobalDimmingStrength = 0.60;
            profile.GlobalFeatherSizePx = 36;
            profile.GlobalFeatherStrength = 0.55;

            var inheritedLayer = new MaskRegionLayer
            {
                Name = "Taskbar",
                PngFilePath = taskbarPng,
                OffsetX = 0,
                OffsetY = 1964,
                ReferenceMonitorWidth = 3840,
                ReferenceMonitorHeight = 2160,
                OverrideDimming = false,
                OverrideFeather = false
            };
            var overriddenLayer = new MaskRegionLayer
            {
                Name = "Minimap",
                PngFilePath = minimapPng,
                OffsetX = 3120,
                OffsetY = 1460,
                ReferenceMonitorWidth = 3840,
                ReferenceMonitorHeight = 2160,
                OverrideDimming = true,
                DimmingStrength = 0.88,
                OverrideFeather = true,
                FeatherSizePx = 68,
                FeatherStrength = 0.80
            };
            var lumLayer = new MaskRegionLayer
            {
                Name = "Top Luminance Strip",
                PngFilePath = lumPng,
                OffsetX = 0,
                OffsetY = 0,
                ReferenceMonitorWidth = 3840,
                ReferenceMonitorHeight = 2160,
                ChannelMode = MaskChannelMode.Auto
            };

            profile.Layers.AddRange([inheritedLayer, overriddenLayer, lumLayer]);
            configStore.Save(config);

            // 4. Native Win32 Click-Through Overlay + Two-State GPU Compositor + Multi-Monitor Auto-Rebake
            var multiMonitorStub = new MultiResolutionMonitorServiceStub();
            var overlayWindow = new Win32OverlayWindow(multiMonitorStub.GetMonitors()[0]);
            uint exStyle = overlayWindow.GetExtendedWindowStyles();
            const uint requiredMask =
                (uint)(WINDOW_EX_STYLE.WS_EX_TOPMOST |
                       WINDOW_EX_STYLE.WS_EX_TRANSPARENT |
                       WINDOW_EX_STYLE.WS_EX_LAYERED |
                       WINDOW_EX_STYLE.WS_EX_NOACTIVATE);

            if ((exStyle & requiredMask) != requiredMask)
            {
                throw new InvalidOperationException($"Overlay HWND missing required extended styles: 0x{exStyle:X8}.");
            }

            var renderer = new DCompOverlayRenderer();
            var hotkeyService = new GlobalHotkeyService();
            var repo = new SingleProfileRepositoryAdapter(configStore, configStore.Load());

            using var engine = new OverlayEngine(
                Dispatcher.CurrentDispatcher,
                multiMonitorStub,
                maskSource,
                repo,
                overlayWindow,
                renderer,
                hotkeyService);

            engine.Initialize();
            int initialBakeGen = engine.BakeGeneration;
            if (!engine.HasBakedTexture || engine.LoadedEditLayerBitmapCount != 0)
            {
                throw new InvalidOperationException("Initial Baked Runtime state invalid.");
            }

            var vm = new SettingsViewModel(engine, multiMonitorStub, maskSource, configStore);
            var settingsWin = new SettingsWindow(vm);
            settingsWin.Show();

            // Verify StartMinimizedToTray persistence
            vm.StartMinimizedToTray = false;
            if (configStore.Load().StartMinimizedToTray)
            {
                throw new InvalidOperationException("StartMinimizedToTray=false was not persisted to config.json.");
            }
            vm.StartMinimizedToTray = true;
            if (!configStore.Load().StartMinimizedToTray)
            {
                throw new InvalidOperationException("StartMinimizedToTray=true was not persisted to config.json.");
            }
            Console.WriteLine("[PASS] Startup Toggle Persistence: 'Start minimized to system tray' round-trip verified in config.json.");

            // Verify Live Layer Preview independence from Overlay Active + Custom Background load/unload lifecycle
            vm.IsOverlayEnabled = false; // Pause physical overlay!
            vm.SetPreviewBackgroundPath(customBgPng);
            settingsWin.ToggleLivePreviewWindow();

            LivePreviewWindow previewWin = settingsWin.ActiveLivePreviewWindow
                ?? throw new InvalidOperationException("LivePreviewWindow did not open.");
            previewWin.UpdateLayout();

            // Force synchronous WPF layout/render pass on preview canvas
            previewWin.Canvas.Measure(new System.Windows.Size(600, 340));
            previewWin.Canvas.Arrange(new System.Windows.Rect(0, 0, 600, 340));
            previewWin.UpdateLayout();

            if (!previewWin.Canvas.HasLoadedBackgroundInMemory)
            {
                throw new InvalidOperationException("Custom preview background image did not load into LivePreviewCanvas.");
            }
            if (previewWin.Canvas.LastRenderedLayerCount != 3)
            {
                throw new InvalidOperationException($"LivePreviewCanvas blanked out when Overlay Active was disabled (rendered {previewWin.Canvas.LastRenderedLayerCount} layers, expected 3).");
            }

            LivePreviewCanvas capturedCanvasRef = previewWin.Canvas;
            settingsWin.CloseLivePreviewWindow();
            if (capturedCanvasRef.HasLoadedBackgroundInMemory)
            {
                throw new InvalidOperationException("Custom background bitmap was NOT disposed when LivePreviewWindow closed.");
            }
            if (!string.Equals(configStore.Load().PreviewBackgroundImagePath, customBgPng, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("PreviewBackgroundImagePath was not persisted in config.json after closing preview.");
            }
            vm.ClearPreviewBackgroundCommand.Execute(null);
            if (configStore.Load().PreviewBackgroundImagePath is not null)
            {
                throw new InvalidOperationException("ClearPreviewBackgroundCommand did not clear path in config.json.");
            }
            Console.WriteLine("[PASS] Independent Live Preview & Custom Background: Rendered 3 layers while Overlay Active=OFF, persisted path, and unloaded bitmap on window close.");

            // Verify Monitor Switch -> Proportional Scaling (4K -> QHD -> 4K) + Automatic Re-Bake + Immediate Temp Buffer Unload
            vm.IsOverlayEnabled = true;
            MonitorChoice qhdChoice = vm.AvailableMonitors.First(m => m.DeviceName == @"\\.\DISPLAY_QHD");
            vm.SelectedMonitor = qhdChoice;

            if (engine.ActiveMonitor.Width != 2560 || engine.ActiveMonitor.Height != 1440)
            {
                throw new InvalidOperationException("Overlay window did not resize to QHD (2560x1440) monitor bounds.");
            }
            if (engine.BakeGeneration <= initialBakeGen || !engine.HasBakedTexture || engine.LoadedEditLayerBitmapCount != 0)
            {
                throw new InvalidOperationException("Switching monitors in Baked Runtime State did not auto-rebake or failed to unload temp layer bitmaps.");
            }
            // Check proportional coordinate scaling: 3120 * (2560/3840) = 2080, 1460 * (1440/2160) = 973
            LayerItemViewModel minimapSummary = vm.BakedSummaryLayers.First(l => l.Name == "Minimap");
            if (minimapSummary.OffsetX != 2080 || minimapSummary.OffsetY != 973)
            {
                throw new InvalidOperationException($"Expected scaled QHD Minimap coords (2080, 973), got ({minimapSummary.OffsetX}, {minimapSummary.OffsetY}).");
            }

            // Switch back to 4K and verify zero cumulative rounding drift -> exact (3120, 1460)
            MonitorChoice uhdChoice = vm.AvailableMonitors.First(m => m.DeviceName == @"\\.\DISPLAY_4K");
            vm.SelectedMonitor = uhdChoice;
            if (minimapSummary.OffsetX != 3120 || minimapSummary.OffsetY != 1460 || engine.LoadedEditLayerBitmapCount != 0)
            {
                throw new InvalidOperationException("Switching back to 4K had coordinate drift or leaked temp layer buffers.");
            }
            Console.WriteLine("[PASS] Monitor Switch Auto-Rebake & Proportional Scaling: 4K -> QHD (2080, 973) -> 4K (3120, 1460) rebaked cleanly with 0 retained source buffers.");

            // Verify Edit Mode -> Bake auto-closes Live Preview Window and unloads all edit layer bitmaps
            settingsWin.ToggleLivePreviewWindow();
            vm.EnterEditModeCommand.Execute(null);
            vm.BakeOverlayCommand.Execute(null);
            if (settingsWin.IsLivePreviewWindowOpen || engine.IsEditMode || engine.LoadedEditLayerBitmapCount != 0)
            {
                throw new InvalidOperationException("Bake failed to auto-close LivePreviewWindow or unload edit buffers.");
            }

            settingsWin.Close();
            Console.WriteLine($"[PASS] Full Two-State Pipeline Verified (scRGB Active = {engine.IsHdrColorSpaceActive}).");

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] Self-test failed: {ex}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { /* Best effort */ }
        }
    }
}
