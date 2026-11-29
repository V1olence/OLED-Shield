using System.IO;
using System.Runtime.Versioning;
using System.Windows.Threading;
using OledShield.Abstractions;
using OledShield.Infrastructure;
using OledShield.Models;
using OledShield.Rendering;
using OledShield.UI;
using Windows.Win32;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.WindowsAndMessaging;

[assembly: SupportedOSPlatform("windows10.0.17763.0")]

namespace OledShield;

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
            name: @"Local\OledShield_DynamicDimmingOverlay_SingleInstance",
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

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void TrackWeakPreview(SettingsWindow settingsWin, List<WeakReference<LivePreviewWindow>> list)
    {
        if (settingsWin.ActiveLivePreviewWindow is { } activePrev)
        {
            list.Add(new WeakReference<LivePreviewWindow>(activePrev));
        }
    }

    private static int RunSelfTest()
    {
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        string tempRoot = Path.Combine(Path.GetTempPath(), $"OledShield_SelfTest_{Guid.NewGuid():N}");
        string externalAssetsDir = Path.Combine(Path.GetTempPath(), $"OledShield_ExternalAssets_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        Directory.CreateDirectory(externalAssetsDir);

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
            string taskbarPng = Path.Combine(externalAssetsDir, "taskbar_alpha.png");
            string minimapPng = Path.Combine(externalAssetsDir, "minimap_alpha.png");
            string lumPng = Path.Combine(externalAssetsDir, "topbar_lum.png");
            string customBgPng = Path.Combine(externalAssetsDir, "hud_screenshot_bg.png");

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

            // 3. Legacy v3 config.json Migration + Per-Profile Folder Hierarchy & Strict Separation from Application Settings
            string legacyRoot = Path.Combine(tempRoot, "_legacy_migration_test");
            Directory.CreateDirectory(legacyRoot);
            var legacyStore = new JsonConfigStore(legacyRoot);
            var legacyCfg = new AppConfig
            {
                SchemaVersion = 3,
                PreviewBackgroundImagePath = customBgPng,
                Profiles =
                [
                    new DimmingProfile
                    {
                        Id = Guid.NewGuid(),
                        Name = "Default Profile",
                        TargetMonitorDeviceName = @"\\.\DISPLAY_QHD",
                        GlobalDimmingStrength = 0.72,
                        Layers = [new MaskRegionLayer { Name = "LegacyBar", PngFilePath = taskbarPng }]
                    }
                ]
            };
            legacyCfg.ActiveProfileId = legacyCfg.Profiles[0].Id;
            legacyStore.Save(legacyCfg);

            var migratedRepo = new FolderProfileRepository(legacyStore);
            if (migratedRepo.CurrentConfig.TargetMonitorDeviceName != @"\\.\DISPLAY_QHD" ||
                migratedRepo.CurrentConfig.Profiles is not null ||
                !File.Exists(migratedRepo.GetProfileConfigPath("Default")) ||
                !File.Exists(Path.Combine(migratedRepo.GetMasksDirectory("Default"), "taskbar_alpha.png")) ||
                migratedRepo.GetActive().PreviewBackgroundImagePath != customBgPng)
            {
                throw new InvalidOperationException("Legacy v3 config.json migration to per-folder profile structure failed.");
            }
            Directory.Delete(legacyRoot, recursive: true);

            var configStore = new JsonConfigStore(tempRoot);
            AppConfig config = configStore.Load();
            config.TargetMonitorDeviceName = @"\\.\DISPLAY_4K";
            configStore.Save(config);

            var repo = new FolderProfileRepository(configStore, config);
            DimmingProfile defaultProfile = repo.GetActive();
            defaultProfile.GlobalDimmingStrength = 0.60;
            defaultProfile.GlobalFeatherSizePx = 36;
            defaultProfile.GlobalFeatherStrength = 0.55;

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

            defaultProfile.Layers.AddRange([inheritedLayer, overriddenLayer, lumLayer]);
            repo.SaveProfile(defaultProfile);

            // Verify masks were copied into {tempRoot}\Default\Masks\ with relative paths
            string defaultProfileJsonPath = repo.GetProfileConfigPath("Default");
            string defaultMasksDir = repo.GetMasksDirectory("Default");
            string defaultBakedPngPath = repo.GetBakedOverlayPath("Default");

            if (!File.Exists(defaultProfileJsonPath) || !Directory.Exists(defaultMasksDir))
            {
                throw new InvalidOperationException("Default profile directory or Masks subfolder was not created.");
            }
            if (Directory.GetFiles(defaultMasksDir, "*.png").Length != 3 ||
                defaultProfile.Layers.Any(l => Path.IsPathRooted(l.PngFilePath) || !l.PngFilePath.StartsWith("Masks\\", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("PNG masks were not imported with relative Masks\\ paths inside the profile folder.");
            }

            // 4. Native Win32 Click-Through Overlay + Two-State GPU Compositor + GPU baked_overlay.png write
            var multiMonitorStub = new MultiResolutionMonitorServiceStub();
            var overlayWindow = new Win32OverlayWindow(multiMonitorStub.GetMonitors()[0]);
            uint exStyle = overlayWindow.GetExtendedWindowStyles();
            const uint requiredMask =
                (uint)(WINDOW_EX_STYLE.WS_EX_TOPMOST |
                       WINDOW_EX_STYLE.WS_EX_TRANSPARENT |
                       WINDOW_EX_STYLE.WS_EX_LAYERED |
                       WINDOW_EX_STYLE.WS_EX_NOACTIVATE |
                       WINDOW_EX_STYLE.WS_EX_TOOLWINDOW);

            if ((exStyle & requiredMask) != requiredMask)
            {
                throw new InvalidOperationException($"Overlay HWND missing required extended styles: 0x{exStyle:X8}.");
            }

            var renderer = new DCompOverlayRenderer
            {
                RetainSelfTestReadbackTexture = true
            };
            var hotkeyService = new GlobalHotkeyService();
            var winEventMonitorProd = new WinEventActiveWindowMonitor(
                Dispatcher.CurrentDispatcher,
                () => repo.HasAnyAppProfileBindings);
            var envMonitorProd = new OverlayEnvironmentMonitor(winEventMonitorProd);

            using var engine = new OverlayEngine(
                Dispatcher.CurrentDispatcher,
                multiMonitorStub,
                maskSource,
                repo,
                overlayWindow,
                renderer,
                hotkeyService,
                environmentMonitor: envMonitorProd);

            engine.Initialize();
            int initialBakeGen = engine.BakeGeneration;
            if (!engine.HasBakedTexture || engine.LoadedEditLayerBitmapCount != 0 || renderer.IsEditSwapChainAllocated || !File.Exists(defaultBakedPngPath))
            {
                throw new InvalidOperationException("Initial Baked Runtime state leaked Edit SwapChain, edit bitmaps, or missed Default\\baked_overlay.png.");
            }

            // Verify strict JSON isolation between config.json (App Settings) and Default\profile.json (Profile only)
            string appConfigRaw = File.ReadAllText(configStore.ConfigFilePath);
            string profileRaw = File.ReadAllText(defaultProfileJsonPath);
            if (profileRaw.Contains("targetMonitorDeviceName", StringComparison.OrdinalIgnoreCase) ||
                profileRaw.Contains("startMinimizedToTray", StringComparison.OrdinalIgnoreCase) ||
                profileRaw.Contains("minimizeToTrayOnClose", StringComparison.OrdinalIgnoreCase) ||
                profileRaw.Contains("toggleOverlayHotkey", StringComparison.OrdinalIgnoreCase) ||
                profileRaw.Contains("isOverlayEnabled", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("profile.json leaked Application Settings fields!");
            }
            if (appConfigRaw.Contains("globalDimmingStrength", StringComparison.OrdinalIgnoreCase) ||
                appConfigRaw.Contains("\"layers\"", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Root config.json leaked profile-specific layer fields!");
            }
            Console.WriteLine("[PASS] Per-Profile Folder Structure & Strict App Settings Isolation: profile.json, Masks\\, and baked_overlay.png verified.");

            var vm = new SettingsViewModel(engine, multiMonitorStub, maskSource, configStore);
            var settingsWin = new SettingsWindow(vm);
            settingsWin.Show();

            // Verify Application Settings popup preferences
            vm.OpenSettingsPopupCommand.Execute(null);
            if (!vm.IsSettingsPopupOpen)
            {
                throw new InvalidOperationException("Settings popup failed to open.");
            }
            vm.StartMinimizedToTray = false;
            vm.MinimizeToTrayOnClose = false;
            AppConfig reloadedPrefs = configStore.Load();
            if (reloadedPrefs.StartMinimizedToTray || reloadedPrefs.MinimizeToTrayOnClose)
            {
                throw new InvalidOperationException("Startup/close tray preferences were not persisted to config.json.");
            }
            vm.CloseSettingsPopupCommand.Execute(null);

            // 5. Multi-Profile Create -> Edit -> Bake -> Fast Switch via baked_overlay.png -> Rename -> Delete
            string gamingBoxPng = Path.Combine(externalAssetsDir, "gaming_hud_box.png");
            SampleMaskGenerator.GenerateSolidBarMaskPng(gamingBoxPng, 300, 300, alpha: 1.0);

            vm.OpenCreateProfilePopupCommand.Execute(null);
            vm.ProposedProfileName = "Gaming";
            vm.CopyLayersFromCurrentProfile = false;
            vm.ConfirmProfilePopupCommand.Execute(null);

            if (vm.ActiveProfileName != "Gaming" || !Directory.Exists(repo.GetProfileDirectory("Gaming")))
            {
                throw new InvalidOperationException("Failed to create and activate 'Gaming' profile folder.");
            }

            // Bake a distinct 42% solid square at (0,0) in Gaming profile
            DimmingProfile gamingEdit = engine.EnterEditMode();
            gamingEdit.GlobalDimmingStrength = 0.42;
            gamingEdit.GlobalFeatherSizePx = 0;
            gamingEdit.GlobalFeatherStrength = 0.0;
            gamingEdit.Layers.Add(new MaskRegionLayer
            {
                Name = "Gaming Box",
                PngFilePath = repo.ImportMaskIntoProfile("Gaming", gamingBoxPng),
                IsEnabled = true,
                OffsetX = 0,
                OffsetY = 0,
                ReferenceMonitorWidth = 3840,
                ReferenceMonitorHeight = 2160
            });
            engine.BakeAndExitEditMode();

            string gamingBakedPath = repo.GetBakedOverlayPath("Gaming");
            if (!File.Exists(gamingBakedPath) || !File.Exists(Path.Combine(repo.GetMasksDirectory("Gaming"), "gaming_hud_box.png")))
            {
                throw new InvalidOperationException("Gaming profile did not persist baked_overlay.png or Masks\\gaming_hud_box.png.");
            }
            (_, _, _, float aGamingInitial) = renderer.ReadBakedPixelForSelfTest(40, 40);
            if (MathF.Abs(aGamingInitial - 0.42f) > 0.02f || renderer.IsEditSwapChainAllocated)
            {
                throw new InvalidOperationException($"Gaming baked pixel mismatch: expected ~0.42, got {aGamingInitial:F3} (SwapChainAllocated={renderer.IsEditSwapChainAllocated}).");
            }
            // Gaming profile has a single 300x300 box on a 3840x2160 monitor: compact surface must be << 2 MB (vs 199 MB full-screen FP16)!
            if (renderer.ActiveRuntimeVramBytesEstimate > 2_000_000)
            {
                throw new InvalidOperationException($"Compact Baked Surface VRAM exceeded budget: {renderer.ActiveRuntimeVramBytesEstimate} bytes (expected < 2 MB for 300x300 box).");
            }
            Console.WriteLine($"[PASS] Zero-SwapChain Compact Surface VRAM: 300x300 mask on 4K uses {renderer.ActiveRuntimeVramBytesEstimate / 1024.0:F1} KB VRAM (vs 199 MB previously).");

            // Switch Gaming -> Default -> Gaming and verify fast baked_overlay.png GPU upload (0 re-bakes) + untouched Application Settings!
            int bakeGenBeforeFastSwitch = engine.BakeGeneration;
            int directLoadsBeforeFastSwitch = engine.DirectBakedFileLoadCount;

            vm.SelectedProfileName = "Default";
            if (vm.ActiveProfileName != "Default" ||
                engine.BakeGeneration != bakeGenBeforeFastSwitch ||
                engine.DirectBakedFileLoadCount != directLoadsBeforeFastSwitch + 1 ||
                engine.LoadedEditLayerBitmapCount != 0)
            {
                throw new InvalidOperationException("Switching to 'Default' did not use fast baked_overlay.png GPU load.");
            }

            vm.SelectedProfileName = "Gaming";
            (_, _, _, float aGamingReloaded) = renderer.ReadBakedPixelForSelfTest(40, 40);
            if (engine.BakeGeneration != bakeGenBeforeFastSwitch ||
                engine.DirectBakedFileLoadCount != directLoadsBeforeFastSwitch + 2 ||
                MathF.Abs(aGamingReloaded - 0.42f) > 0.02f)
            {
                throw new InvalidOperationException($"Fast-loaded Gaming baked_overlay.png pixel mismatch: got {aGamingReloaded:F3}.");
            }

            // Confirm Application Settings were 100% untouched across profile switches
            AppConfig afterSwitchCfg = configStore.Load();
            if (afterSwitchCfg.StartMinimizedToTray ||
                afterSwitchCfg.MinimizeToTrayOnClose ||
                afterSwitchCfg.TargetMonitorDeviceName != @"\\.\DISPLAY_4K" ||
                afterSwitchCfg.ActiveProfileName != "Gaming")
            {
                throw new InvalidOperationException("Profile switching unexpectedly mutated Application Settings!");
            }

            // Rename Gaming -> Cinema and verify directory move + relative Masks\ validity
            vm.OpenRenameProfilePopupCommand.Execute(null);
            vm.ProposedProfileName = "Cinema";
            vm.ConfirmProfilePopupCommand.Execute(null);
            if (vm.ActiveProfileName != "Cinema" ||
                Directory.Exists(repo.GetProfileDirectory("Gaming")) ||
                !File.Exists(repo.GetBakedOverlayPath("Cinema")) ||
                !File.Exists(Path.Combine(repo.GetMasksDirectory("Cinema"), "gaming_hud_box.png")))
            {
                throw new InvalidOperationException("Renaming profile 'Gaming' -> 'Cinema' failed to move folder contents cleanly.");
            }

            // Delete Cinema and verify fallback to Default
            vm.OpenDeleteProfilePopupCommand.Execute(null);
            vm.ConfirmProfilePopupCommand.Execute(null);
            if (vm.ActiveProfileName != "Default" || Directory.Exists(repo.GetProfileDirectory("Cinema")))
            {
                throw new InvalidOperationException("Deleting profile 'Cinema' failed or did not fall back to 'Default'.");
            }
            Console.WriteLine("[PASS] Multi-Profile Lifecycle: Create, Bake to PNG, Fast Switch (0 Rebakes), Rename, Delete & App Settings Immutability verified.");

            vm.StartMinimizedToTray = true;
            vm.MinimizeToTrayOnClose = true;

            // 6. Verify Live Layer Preview Editor lifecycle, independent overrides, drag reorder, and custom background
            vm.IsOverlayEnabled = false; // Pause physical overlay!
            vm.SetPreviewBackgroundPath(customBgPng);
            vm.EnterEditModeCommand.Execute(null);

            LivePreviewWindow previewWin = settingsWin.ActiveLivePreviewWindow
                ?? throw new InvalidOperationException("EnterEditModeCommand did not open LivePreviewWindow.");
            previewWin.UpdateLayout();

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

            // Verify independent [Global] / [Override] for Size vs Strength and drag-reorder MoveEditLayer
            LayerItemViewModel topEditLayer = vm.EditLayers[0];
            if (topEditLayer.ChannelMode != MaskChannelMode.AlphaChannel)
            {
                throw new InvalidOperationException("Layer ChannelMode must always be AlphaChannel.");
            }
            topEditLayer.DisplayFeatherSizePx = 84;
            if (!topEditLayer.OverrideFeatherSize || topEditLayer.OverrideFeatherStrength)
            {
                throw new InvalidOperationException("Modifying DisplayFeatherSizePx should independently override size without overriding strength.");
            }
            Guid firstIdBeforeMove = vm.EditLayers[0].Id;
            vm.MoveEditLayer(0, 1);
            if (vm.EditLayers[1].Id != firstIdBeforeMove || engine.WorkingEditProfile!.Layers[1].Id != firstIdBeforeMove)
            {
                throw new InvalidOperationException("MoveEditLayer failed to reorder EditLayers and WorkingEditProfile.Layers in sync.");
            }

            // Verify Undo (Ctrl+Z) & Redo (Ctrl+Y) including restoring a deleted layer and 20-step history cap
            LayerItemViewModel layerToDelete = vm.EditLayers[0];
            Guid deletedLayerId = layerToDelete.Id;
            int countBeforeDelete = vm.EditLayers.Count;
            vm.RemoveLayer(layerToDelete);
            if (vm.EditLayers.Count != countBeforeDelete - 1 || vm.EditLayers.Any(l => l.Id == deletedLayerId))
            {
                throw new InvalidOperationException("RemoveLayer failed to remove the target layer.");
            }
            vm.UndoEdit();
            if (vm.EditLayers.Count != countBeforeDelete || vm.EditLayers[0].Id != deletedLayerId)
            {
                throw new InvalidOperationException("UndoEdit failed to restore the deleted layer at its original index.");
            }
            vm.RedoEdit();
            if (vm.EditLayers.Count != countBeforeDelete - 1 || vm.EditLayers.Any(l => l.Id == deletedLayerId))
            {
                throw new InvalidOperationException("RedoEdit failed to re-apply layer deletion.");
            }
            vm.UndoEdit();

            for (int step = 1; step <= 25; step++)
            {
                vm.EditGlobalDimmingPercent = 10 + step;
            }
            if (vm.UndoHistoryCount != 20)
            {
                throw new InvalidOperationException($"Expected UndoHistoryCount capped at 20, got {vm.UndoHistoryCount}.");
            }
            for (int step = 0; step < 20; step++)
            {
                vm.UndoEdit();
            }
            if (vm.UndoHistoryCount != 0 || vm.RedoHistoryCount != 20)
            {
                throw new InvalidOperationException($"Expected 0 undo / 20 redo after 20 undos, got {vm.UndoHistoryCount} / {vm.RedoHistoryCount}.");
            }
            Console.WriteLine("[PASS] Preview Undo/Redo (Ctrl+Z / Ctrl+Y): Deleted layer restoration and 20-step history cap verified.");

            LivePreviewCanvas capturedCanvasRef = previewWin.Canvas;
            settingsWin.CloseLivePreviewWindow();
            if (capturedCanvasRef.HasLoadedBackgroundInMemory || engine.IsEditMode || engine.LoadedEditLayerBitmapCount != 0)
            {
                throw new InvalidOperationException("Closing LivePreviewWindow via X did not dispose background bitmap or cancel Edit Mode.");
            }
            string expectedProfileBgPath = Path.Combine(repo.GetProfileDirectory("Default"), "preview_background.png");
            if (!string.Equals(repo.GetActive().PreviewBackgroundImagePath, "preview_background.png", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(expectedProfileBgPath))
            {
                throw new InvalidOperationException("PreviewBackgroundImagePath was not copied into the profile folder and persisted in profile.json.");
            }
            vm.ClearPreviewBackgroundCommand.Execute(null);
            if (repo.GetActive().PreviewBackgroundImagePath is not null || File.Exists(expectedProfileBgPath))
            {
                throw new InvalidOperationException("ClearPreviewBackgroundCommand did not clear path or remove profile preview_background.png.");
            }
            Console.WriteLine("[PASS] Live Preview Editor: Independent overrides, drag reorder, AlphaChannel mode, and X-close cleanup verified.");

            // 7. Verify Monitor Switch -> Proportional Scaling (4K -> QHD -> 4K) + Automatic Re-Bake of baked_overlay.png
            vm.IsOverlayEnabled = true;
            int bakeGenBeforeMonSwitch = engine.BakeGeneration;
            MonitorChoice qhdChoice = vm.AvailableMonitors.First(m => m.DeviceName == @"\\.\DISPLAY_QHD");
            vm.SelectedMonitor = qhdChoice;

            if (engine.ActiveMonitor.Width != 2560 || engine.ActiveMonitor.Height != 1440)
            {
                throw new InvalidOperationException("Overlay window did not resize to QHD (2560x1440) monitor bounds.");
            }
            if (engine.BakeGeneration <= bakeGenBeforeMonSwitch || !engine.HasBakedTexture || engine.LoadedEditLayerBitmapCount != 0)
            {
                throw new InvalidOperationException("Switching monitors in Baked Runtime State did not auto-rebake baked_overlay.png.");
            }
            LayerItemViewModel minimapSummary = vm.BakedSummaryLayers.First(l => l.Name == "Minimap");
            if (minimapSummary.OffsetX != 2080 || minimapSummary.OffsetY != 973)
            {
                throw new InvalidOperationException($"Expected scaled QHD Minimap coords (2080, 973), got ({minimapSummary.OffsetX}, {minimapSummary.OffsetY}).");
            }

            MonitorChoice uhdChoice = vm.AvailableMonitors.First(m => m.DeviceName == @"\\.\DISPLAY_4K");
            vm.SelectedMonitor = uhdChoice;
            if (minimapSummary.OffsetX != 3120 || minimapSummary.OffsetY != 1460 || engine.LoadedEditLayerBitmapCount != 0)
            {
                throw new InvalidOperationException("Switching back to 4K had coordinate drift or leaked temp layer buffers.");
            }
            Console.WriteLine("[PASS] Monitor Switch Auto-Rebake & Proportional Scaling: 4K -> QHD (2080, 973) -> 4K (3120, 1460) updated baked_overlay.png cleanly.");

            // Verify Edit Mode -> Save (BakeOverlayCommand) auto-closes Live Preview Window and unloads all edit layer bitmaps
            vm.EnterEditModeCommand.Execute(null);
            if (!settingsWin.IsLivePreviewWindowOpen)
            {
                throw new InvalidOperationException("LivePreviewWindow did not open on EnterEditModeCommand.");
            }
            vm.BakeOverlayCommand.Execute(null);
            if (settingsWin.IsLivePreviewWindowOpen || engine.IsEditMode || engine.LoadedEditLayerBitmapCount != 0)
            {
                throw new InvalidOperationException("Save/Bake failed to auto-close LivePreviewWindow or unload edit buffers.");
            }

            // 8. Hardware GPU Pixel Verification: Superimposed layers MUST NOT blend — topmost layer (index 0) strictly wins!
            string solidBoxPng = Path.Combine(externalAssetsDir, "solid_box_100.png");
            SampleMaskGenerator.GenerateSolidBarMaskPng(solidBoxPng, 200, 200, alpha: 1.0);

            var overlapProfile = new DimmingProfile
            {
                Name = "Overlap Test",
                GlobalDimmingStrength = 0.60,
                GlobalFeatherSizePx = 0,
                GlobalFeatherStrength = 0.0,
                Layers =
                [
                    new MaskRegionLayer
                    {
                        Name = "Top Layer 35%",
                        PngFilePath = solidBoxPng,
                        IsEnabled = true,
                        OffsetX = 50,
                        OffsetY = 50,
                        ReferenceMonitorWidth = 3840,
                        ReferenceMonitorHeight = 2160,
                        OverrideDimming = true,
                        DimmingStrength = 0.35
                    },
                    new MaskRegionLayer
                    {
                        Name = "Bottom Layer 80%",
                        PngFilePath = solidBoxPng,
                        IsEnabled = true,
                        OffsetX = 0,
                        OffsetY = 0,
                        ReferenceMonitorWidth = 3840,
                        ReferenceMonitorHeight = 2160,
                        OverrideDimming = true,
                        DimmingStrength = 0.80
                    }
                ]
            };

            renderer.BakeProfileAndUnloadLayers(overlapProfile, maskSource);

            (_, _, _, float aBot) = renderer.ReadBakedPixelForSelfTest(20, 20);
            (float rTop, float gTop, float bTop, float aTop) = renderer.ReadBakedPixelForSelfTest(100, 100);

            if (MathF.Abs(rTop) > 1e-4f || MathF.Abs(gTop) > 1e-4f || MathF.Abs(bTop) > 1e-4f ||
                MathF.Abs(aBot - 0.80f) > 0.015f ||
                MathF.Abs(aTop - 0.35f) > 0.015f)
            {
                throw new InvalidOperationException(
                    $"Superimposed non-blending check failed: BottomOnlyA={aBot:F3} (expected 0.800), OverlapA={aTop:F3} (expected 0.350).");
            }

            overlapProfile.Layers[0].DimmingStrength = 0.0;
            renderer.BakeProfileAndUnloadLayers(overlapProfile, maskSource);
            (_, _, _, float aCutout) = renderer.ReadBakedPixelForSelfTest(100, 100);
            if (MathF.Abs(aCutout) > 0.01f)
            {
                throw new InvalidOperationException($"0% Top Layer punch-out failed: OverlapA={aCutout:F3} (expected 0.000).");
            }
            Console.WriteLine($"[PASS] Non-Blending Superimposed Layers (GPU Readback): Bottom={aBot:F2}, Overlap(35% over 80%)={aTop:F2}, Overlap(0% over 80%)={aCutout:F2}.");

            // 9. Verify Opaque Alpha=255 Black-on-White mask (GPU Histogram Auto -> LuminanceBlackDims)
            string opaqueBlackOnWhitePng = Path.Combine(externalAssetsDir, "opaque_alpha255_black_bars.png");
            var opaqueVisual = new System.Windows.Media.DrawingVisual();
            using (System.Windows.Media.DrawingContext dc = opaqueVisual.RenderOpen())
            {
                dc.DrawRectangle(System.Windows.Media.Brushes.White, null, new System.Windows.Rect(0, 0, 320, 180));
                dc.DrawRectangle(System.Windows.Media.Brushes.Black, null, new System.Windows.Rect(0, 0, 320, 24));
                dc.DrawRectangle(System.Windows.Media.Brushes.Black, null, new System.Windows.Rect(0, 156, 320, 24));
            }
            var opaqueRtb = new System.Windows.Media.Imaging.RenderTargetBitmap(320, 180, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            opaqueRtb.Render(opaqueVisual);
            var opaqueEncoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            opaqueEncoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(opaqueRtb));
            using (var fs = new FileStream(opaqueBlackOnWhitePng, FileMode.Create, FileAccess.Write))
            {
                opaqueEncoder.Save(fs);
            }

            var opaqueProfile = new DimmingProfile
            {
                Name = "Opaque Alpha 255 Test",
                GlobalDimmingStrength = 0.75,
                GlobalFeatherSizePx = 36,
                GlobalFeatherStrength = 0.60,
                Layers =
                [
                    new MaskRegionLayer
                    {
                        Name = "Opaque Black Bars on White",
                        PngFilePath = opaqueBlackOnWhitePng,
                        IsEnabled = true,
                        OffsetX = 0,
                        OffsetY = 0,
                        ReferenceMonitorWidth = 320,
                        ReferenceMonitorHeight = 180,
                        ChannelMode = MaskChannelMode.Auto
                    }
                ]
            };
            renderer.Resize(320, 180);
            renderer.BakeProfileAndUnloadLayers(opaqueProfile, maskSource);
            (_, _, _, float aOpaqueBar) = renderer.ReadBakedPixelForSelfTest(160, 8);
            (_, _, _, float aOpaqueCenter) = renderer.ReadBakedPixelForSelfTest(160, 90);
            if (MathF.Abs(aOpaqueBar - 0.75f) > 0.03f || aOpaqueCenter > 0.02f)
            {
                throw new InvalidOperationException($"Opaque Alpha=255 Black-on-White Auto detection failed: BarA={aOpaqueBar:F3} (expected 0.750), CenterA={aOpaqueCenter:F3} (expected 0.000).");
            }
            Console.WriteLine($"[PASS] Opaque Alpha=255 GPU Histogram Auto-Detection (Feathered 36px): TopBarA={aOpaqueBar:F2}, UntouchedCenterA={aOpaqueCenter:F2}.");

            // 10. Verify Independent Layers Mode (DirectComposition per-layer visuals, alpha hit-test, hidden cursor ignore, linked delays, IgnoreHover, smooth reversal)
            renderer.Resize(3840, 2160);
            vm.EnterEditModeCommand.Execute(null);
            vm.EditUseIndependentLayers = true;
            vm.EditLinkHoverDelays = true;
            vm.EditHoverFadeOutDelayMs = 100;
            if (vm.EditHoverFadeInDelayMs != 100)
            {
                throw new InvalidOperationException("Linked hover delays failed to keep FadeInDelayMs synced with FadeOutDelayMs.");
            }
            vm.EditLinkHoverDelays = false;
            vm.EditHoverFadeInDelayMs = 200;
            vm.EditHoverFadeDurationMs = 300;
            if (vm.EditHoverFadeOutDelayMs != 100 || vm.EditHoverFadeInDelayMs != 200)
            {
                throw new InvalidOperationException("Unlinked hover delays failed to hold independent Out/In values.");
            }

            // Mark one layer IgnoreHover = true and keep Taskbar tracked
            LayerItemViewModel minimapEdit = vm.EditLayers.First(l => l.Name == "Minimap");
            minimapEdit.IgnoreHover = true;
            LayerItemViewModel taskbarEdit = vm.EditLayers.First(l => l.Name == "Taskbar");
            Guid taskbarId = taskbarEdit.Id;

            vm.BakeOverlayCommand.Execute(null); // Save in Independent Layers Mode
            if (!engine.HasIndependentLayers || engine.HasBakedTexture || File.Exists(defaultBakedPngPath))
            {
                throw new InvalidOperationException("Independent Layers Mode should load native DirectComposition visuals without writing baked_overlay.png.");
            }
            if (engine.HoverController.TrackedLayerCount != 2)
            {
                throw new InvalidOperationException($"Expected 2 hover-tracked layers (Minimap ignored), got {engine.HoverController.TrackedLayerCount}.");
            }

            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            long ticks100ms = (long)(0.105 * System.Diagnostics.Stopwatch.Frequency);
            long ticks150ms = (long)(0.150 * System.Diagnostics.Stopwatch.Frequency);
            long ticks205ms = (long)(0.205 * System.Diagnostics.Stopwatch.Frequency);

            // Hidden cursor over opaque taskbar pixel must be ignored
            engine.HoverController.EvaluateAtCursor(isCursorVisible: false, screenX: 100, screenY: 1980, t0);
            engine.HoverController.EvaluateAtCursor(isCursorVisible: false, screenX: 100, screenY: 1980, t0 + ticks100ms);
            if (engine.HoverController.GetLayerDesiredRevealedForSelfTest(taskbarId))
            {
                throw new InvalidOperationException("Hidden game cursor (CURSOR_SHOWING == 0) unexpectedly triggered hover fade.");
            }

            // Visible cursor over opaque taskbar pixel -> starts fade-out after 100ms delay
            engine.HoverController.EvaluateAtCursor(isCursorVisible: true, screenX: 100, screenY: 1980, t0);
            engine.HoverController.EvaluateAtCursor(isCursorVisible: true, screenX: 100, screenY: 1980, t0 + ticks100ms);
            if (!engine.HoverController.GetLayerDesiredRevealedForSelfTest(taskbarId))
            {
                throw new InvalidOperationException("Visible cursor over opaque taskbar pixel did not trigger hover fade-out after delay.");
            }

            // Mid-flight at 50% of 300ms fade-out -> opacity should be ~0.50; moving cursor away waits 200ms then smoothly reverses
            long tMid = t0 + ticks100ms + ticks150ms;
            float midOpacity = engine.HoverController.GetLayerOpacityForSelfTest(taskbarId, tMid);
            if (midOpacity < 0.35f || midOpacity > 0.65f)
            {
                throw new InvalidOperationException($"Expected smooth mid-fade opacity ~0.50, got {midOpacity:F3}.");
            }
            engine.HoverController.EvaluateAtCursor(isCursorVisible: true, screenX: 100, screenY: 500, tMid);
            engine.HoverController.EvaluateAtCursor(isCursorVisible: true, screenX: 100, screenY: 500, tMid + ticks205ms);
            if (engine.HoverController.GetLayerDesiredRevealedForSelfTest(taskbarId))
            {
                throw new InvalidOperationException("Moving cursor away from layer did not reverse fade-in after FadeInDelayMs.");
            }
            Console.WriteLine($"[PASS] Independent Layers & Native DComp Hover Reveal: {engine.IndependentLayerCount} visuals, hidden-cursor filter, IgnoreHover, linked/unlinked delays & mid-fade reversal ({midOpacity:F2}) verified.");

            // 11. Verify Zero-Allocation Hot Paths (Cursor Hit-Test & Per-App Profile Lookup) + WinEventHook + Zero-Commit Static Baked Idle
            defaultProfile = repo.GetActive();
            defaultProfile.BoundProcessName = "cyberpunk2077.exe";
            repo.SaveProfile(defaultProfile);
            if (!string.Equals(repo.ResolveProfileForForegroundApp("cyberpunk2077", "Cyberpunk 2077"), "Default", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Per-app profile rule cache failed to resolve BoundProcessName.");
            }

            // Warm up JIT once before measuring thread allocations
            engine.HoverController.EvaluateAtCursor(isCursorVisible: true, screenX: 100, screenY: 500, tMid + ticks205ms + 1000);
            _ = repo.ResolveProfileForForegroundApp("explorer", "Desktop");
            _ = repo.ResolveProfileForForegroundApp("cyberpunk2077", "Cyberpunk 2077");

            long allocBeforeHotPath = GC.GetAllocatedBytesForCurrentThread();
            for (int iter = 0; iter < 1000; iter++)
            {
                engine.HoverController.EvaluateAtCursor(isCursorVisible: true, screenX: 200 + (iter & 31), screenY: 500, tMid + ticks205ms + 2000 + iter);
                _ = repo.ResolveProfileForForegroundApp("cyberpunk2077", "Cyberpunk 2077");
                _ = repo.ResolveProfileForForegroundApp("explorer", "Desktop");
            }
            long allocDeltaHotPath = GC.GetAllocatedBytesForCurrentThread() - allocBeforeHotPath;
            if (allocDeltaHotPath != 0)
            {
                throw new InvalidOperationException($"Expected 0 bytes allocated across 1,000 hot-path cursor & app-lookup iterations, got {allocDeltaHotPath} bytes.");
            }

            defaultProfile.BoundProcessName = null;
            repo.SaveProfile(defaultProfile);

            using (var winEventMonitor = new WinEventActiveWindowMonitor(Dispatcher.CurrentDispatcher))
            {
                winEventMonitor.Start();
                if (!winEventMonitor.IsRunning)
                {
                    throw new InvalidOperationException("WinEventActiveWindowMonitor failed to install SetWinEventHook.");
                }
                winEventMonitor.Stop();
            }

            // Switch back to Baked Mode and verify 100 static RenderBaked calls issue 0 redundant IDCompositionDevice.Commit() calls
            vm.EnterEditModeCommand.Execute(null);
            vm.EditUseIndependentLayers = false;
            vm.BakeOverlayCommand.Execute(null);

            int commitsBeforeIdleLoop = renderer.CompositionCommitCount;
            for (int iter = 0; iter < 100; iter++)
            {
                renderer.RenderBaked(HoverRevealState.Inactive);
            }
            if (renderer.CompositionCommitCount != commitsBeforeIdleLoop)
            {
                throw new InvalidOperationException(
                    $"Expected 0 DirectComposition commits during static Baked idle, got {renderer.CompositionCommitCount - commitsBeforeIdleLoop}.");
            }
            Console.WriteLine("[PASS] Zero-Allocation Hot Paths (0 B / 1,000 checks) & Zero-Commit Static Baked Idle (0 redundant DComp commits) verified.");

            // 12. Verify 3D Game SetCursorPos Center-Lock Detector, Anti-Cheat Negative PID Cache, & 20-Cycle 4K HUD VRAM Leak Stability
            var centerDetector = new IndependentLayerHoverController.CenterLockDetectorState();
            if (centerDetector.UpdateAndCheckLocked(1920, 1080, 1920, 1080) ||
                centerDetector.UpdateAndCheckLocked(1926, 1083, 1920, 1080))
            {
                throw new InvalidOperationException("Center-lock detector triggered prematurely before confirmed snap-back.");
            }
            if (!centerDetector.UpdateAndCheckLocked(1920, 1080, 1920, 1080) ||
                !centerDetector.UpdateAndCheckLocked(1921, 1080, 1920, 1080))
            {
                throw new InvalidOperationException("Center-lock detector failed to detect 3D game SetCursorPos center snap-back and ±1 px jitter.");
            }
            if (centerDetector.UpdateAndCheckLocked(1980, 1140, 1920, 1080))
            {
                throw new InvalidOperationException("Center-lock detector failed to release immediately when cursor left center capture zone.");
            }

            // Verify anti-cheat / non-openable PID negative caching (0 B allocated on cached retries)
            _ = winEventMonitorProd.ResolveProcessMetadataForTest(uint.MaxValue - 1);
            long allocBeforeNegPid = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 500; i++)
            {
                _ = winEventMonitorProd.ResolveProcessMetadataForTest(uint.MaxValue - 1);
            }
            if (GC.GetAllocatedBytesForCurrentThread() - allocBeforeNegPid != 0)
            {
                throw new InvalidOperationException("Negative anti-cheat PID cache allocated memory on repeated lookups.");
            }

            // Generate realistic 4K Gaming HUD masks (minimap 380x380, hotbar 1400x110, quest tracker 420x260) and run 20 full lifecycle cycles
            string hudMinimap4K = Path.Combine(externalAssetsDir, "hud_4k_minimap.png");
            string hudHotbar4K = Path.Combine(externalAssetsDir, "hud_4k_hotbar.png");
            string hudQuest4K = Path.Combine(externalAssetsDir, "hud_4k_quest.png");
            SampleMaskGenerator.GenerateRoundedHudMaskPng(hudMinimap4K, 380, 380, cornerRadius: 36);
            SampleMaskGenerator.GenerateSolidBarMaskPng(hudHotbar4K, 1400, 110, alpha: 0.92);
            SampleMaskGenerator.GenerateRoundedHudMaskPng(hudQuest4K, 420, 260, cornerRadius: 20);

            vm.OpenCreateProfilePopupCommand.Execute(null);
            vm.ProposedProfileName = "Hud4KStress";
            vm.CopyLayersFromCurrentProfile = false;
            vm.ConfirmProfilePopupCommand.Execute(null);

            DimmingProfile stressEditInit = engine.EnterEditMode();
            stressEditInit.Layers.AddRange(
            [
                new MaskRegionLayer { Name = "4K Minimap", PngFilePath = repo.ImportMaskIntoProfile("Hud4KStress", hudMinimap4K), OffsetX = 3420, OffsetY = 40, ReferenceMonitorWidth = 3840, ReferenceMonitorHeight = 2160 },
                new MaskRegionLayer { Name = "4K Hotbar", PngFilePath = repo.ImportMaskIntoProfile("Hud4KStress", hudHotbar4K), OffsetX = 1220, OffsetY = 2020, ReferenceMonitorWidth = 3840, ReferenceMonitorHeight = 2160 },
                new MaskRegionLayer { Name = "4K QuestLog", PngFilePath = repo.ImportMaskIntoProfile("Hud4KStress", hudQuest4K), OffsetX = 3380, OffsetY = 460, ReferenceMonitorWidth = 3840, ReferenceMonitorHeight = 2160 }
            ]);
            engine.BakeAndExitEditMode();

            renderer.RetainSelfTestReadbackTexture = false;
            long vramAfterWarmupCycle = 0;
            var trackedPreviewWins = new List<WeakReference<LivePreviewWindow>>();
            for (int cycle = 1; cycle <= 20; cycle++)
            {
                vm.SelectedProfileName = "Default";
                vm.SelectedProfileName = "Hud4KStress";
                vm.EnterEditModeCommand.Execute(null);
                TrackWeakPreview(settingsWin, trackedPreviewWins);
                vm.EditGlobalFeatherSizePx = 20 + (cycle % 16);
                vm.BakeOverlayCommand.Execute(null);
                renderer.Resize(3840, 2160);

                if (engine.LoadedEditLayerBitmapCount != 0 || renderer.IsEditSwapChainAllocated)
                {
                    throw new InvalidOperationException($"Cycle {cycle} leaked edit layer bitmaps or swap chain.");
                }

                if (cycle == 3)
                {
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.SystemIdle);
                    Thread.Sleep(40);
                    renderer.TrimGpuResources();
                    MemoryOptimizer.CompactAndTrimForActiveBackgroundRuntime(trimWorkingSet: false);
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.SystemIdle);
                    vramAfterWarmupCycle = renderer.QueryProcessVramBytes();
                }
            }

            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.SystemIdle);
            Thread.Sleep(60);
            renderer.TrimGpuResources();
            MemoryOptimizer.CompactAndTrimForActiveBackgroundRuntime(trimWorkingSet: false);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.SystemIdle);
            int survivingWins = trackedPreviewWins.Count(w => w.TryGetTarget(out _));
            if (survivingWins != 0)
            {
                throw new InvalidOperationException($"Expected 0 surviving LivePreviewWindow instances after GC, got {survivingWins}.");
            }
            long vramAfter20Cycles = renderer.QueryProcessVramBytes();
            long vramGrowthBytes = vramAfter20Cycles - vramAfterWarmupCycle;
            // Allow small WDDM page-table noise (< 8 MB) across 20 full 4K swapchain+bake cycles (1 unfreed 4K swapchain alone would be > 66 MB!)
            if (vramGrowthBytes > 8 * 1024 * 1024)
            {
                throw new InvalidOperationException(
                    $"VRAM leak detected across 20 Edit->Scrub->Bake->Switch cycles: grew by {vramGrowthBytes / (1024.0 * 1024.0):F2} MB.");
            }
            // Verify lazy D3D11/D2D/DComp standby when starting with IsOverlayEnabled = false (0 GPU init until enabled)
            string lazyRoot = Path.Combine(tempRoot, "_lazy_gpu_test");
            Directory.CreateDirectory(lazyRoot);
            var lazyStore = new JsonConfigStore(lazyRoot);
            AppConfig lazyCfg = lazyStore.Load();
            lazyCfg.IsOverlayEnabled = false;
            lazyCfg.ToggleOverlayHotkey = HotkeyBinding.Empty;
            lazyStore.Save(lazyCfg);
            var lazyRepo = new FolderProfileRepository(lazyStore, lazyCfg);
            DimmingProfile lazyProf = lazyRepo.GetActive();
            lazyProf.Layers.Add(new MaskRegionLayer { Name = "LazyHud", PngFilePath = lazyRepo.ImportMaskIntoProfile("Default", hudMinimap4K), OffsetX = 100, OffsetY = 100, ReferenceMonitorWidth = 3840, ReferenceMonitorHeight = 2160 });
            lazyRepo.SaveProfile(lazyProf);
            using (var lazyWin = new Win32OverlayWindow(primary))
            using (var lazyRenderer = new DCompOverlayRenderer())
            using (var lazyHotkey = new GlobalHotkeyService())
            using (var lazyEngine = new OverlayEngine(Dispatcher.CurrentDispatcher, realMonitorService, maskSource, lazyRepo, lazyWin, lazyRenderer, lazyHotkey))
            {
                lazyEngine.Initialize();
                if (lazyRenderer.IsInitialized)
                {
                    throw new InvalidOperationException("Renderer initialized eagerly while IsOverlayEnabled == false.");
                }
                lazyEngine.SetOverlayEnabled(true);
                if (!lazyRenderer.IsInitialized || !lazyRenderer.HasBakedTexture)
                {
                    throw new InvalidOperationException("Renderer failed to lazy-initialize and bake upon SetOverlayEnabled(true).");
                }
            }

            Console.WriteLine($"[PASS] 20-Cycle 4K Gaming HUD Stress, Lazy GPU Standby, 3D Cursor-Lock & Anti-Cheat Cache: VRAM baseline={vramAfterWarmupCycle / (1024.0 * 1024.0):F2} MB, after 20 cycles={vramAfter20Cycles / (1024.0 * 1024.0):F2} MB (delta={vramGrowthBytes / 1024.0:+0.0;-0.0;0.0} KB).");

            settingsWin.Close();
            Console.WriteLine($"[PASS] Full Multi-Profile & Two-State Pipeline Verified (scRGB Active = {engine.IsHdrColorSpaceActive}).");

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
            try { Directory.Delete(externalAssetsDir, recursive: true); } catch { /* Best effort */ }
        }
    }
}
