using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OledShield.Abstractions;
using OledShield.Infrastructure;
using OledShield.Models;
using OledShield.Rendering;
using OledShield.Tests.TestHelpers;
using OledShield.UI;
using Windows.Win32.UI.WindowsAndMessaging;
using Xunit;

namespace OledShield.Tests;

public sealed class OverlayEndToEndTests {
  [Fact]
  public void FullPipeline_ProfilesPreviewGpuHoverAndStress_Passes() {
    StaTestRunner.Run(RunFullPipeline);
  }

  [MethodImpl(MethodImplOptions.NoInlining)]
  private static void TrackWeakPreview(
      SettingsWindow settingsWin,
      List<WeakReference<LivePreviewWindow>> list) {
    if (settingsWin.ActiveLivePreviewWindow is { } activePrev) {
      list.Add(new WeakReference<LivePreviewWindow>(activePrev));
    }
  }

  private static void RunFullPipeline() {
    string tempRoot = Path.Combine(Path.GetTempPath(), $"OledShield_SelfTest_{Guid.NewGuid():N}");
    string externalAssetsDir = Path.Combine(Path.GetTempPath(), $"OledShield_ExternalAssets_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempRoot);
    Directory.CreateDirectory(externalAssetsDir);

    try {
      var realMonitorService = new DisplayMonitorService();
      MonitorDescriptor primary = realMonitorService.ResolveTargetMonitor(null);

      // Generate sample PNG mask assets & custom preview backdrop
      string taskbarPng = Path.Combine(externalAssetsDir, "taskbar_alpha.png");
      string minimapPng = Path.Combine(externalAssetsDir, "minimap_alpha.png");
      string lumPng = Path.Combine(externalAssetsDir, "topbar_lum.png");
      string customBgPng = Path.Combine(externalAssetsDir, "hud_screenshot_bg.png");

      SampleMaskGenerator.GenerateSolidBarMaskPng(taskbarPng, 640, 48, alpha: 0.90);
      SampleMaskGenerator.GenerateRoundedHudMaskPng(minimapPng, 160, 120, cornerRadius: 20);
      SampleMaskGenerator.GenerateGrayscaleLuminanceSamplePng(lumPng, 640, 48);
      SampleMaskGenerator.GenerateGrayscaleLuminanceSamplePng(customBgPng, 640, 360);

      using var maskSource = new WicMaskSource();

      var configStore = new JsonConfigStore(tempRoot);
      AppConfig config = configStore.Load();
      config.TargetMonitorDeviceName = @"\\.\DISPLAY_4K";
      configStore.Save(config);

      var repo = new FolderProfileRepository(configStore, config);
      SeedDefaultProfile(repo, taskbarPng, minimapPng, lumPng);

      // Verify Win32 click-through overlay styles & initial baked runtime state
      var multiMonitorStub = new MultiResolutionMonitorServiceStub();
      var overlayWindow = new Win32OverlayWindow(multiMonitorStub.GetMonitors()[0]);
      VerifyOverlayWindowStyles(overlayWindow);

      var renderer = new DCompOverlayRenderer { RetainSelfTestReadbackTexture = true };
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
      string defaultBakedPngPath = repo.GetBakedOverlayPath("Default");
      Assert.True(engine.HasBakedTexture);
      Assert.Equal(0, engine.LoadedEditLayerBitmapCount);
      Assert.False(renderer.IsEditSwapChainAllocated);
      Assert.True(File.Exists(defaultBakedPngPath));

      VerifyStrictConfigIsolation(configStore.ConfigFilePath, repo.GetProfileConfigPath("Default"));

      var vm = new SettingsViewModel(engine, multiMonitorStub, maskSource, configStore);
      var bindingErrors = new List<string>();
      var bindingListener = new DelegateBindingTraceListener(msg => bindingErrors.Add(msg));
      PresentationTraceSources.Refresh();
      PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
      PresentationTraceSources.DataBindingSource.Listeners.Add(bindingListener);

      var settingsWin = new SettingsWindow(vm);
      settingsWin.Show();

      try {
        VerifySettingsPopupPersistence(vm, configStore);
        VerifyMultiProfileLifecycle(vm, engine, repo, renderer, configStore, externalAssetsDir);
        VerifyLivePreviewAndUndoRedo(vm, engine, repo, settingsWin, customBgPng);
        VerifyMonitorSwitchScaling(vm, engine, settingsWin);
        VerifyGpuNonBlendingAndHistogram(renderer, maskSource, externalAssetsDir);
        VerifyIndependentLayersAndZeroAlloc(
            vm, engine, repo, renderer, defaultBakedPngPath);
        VerifyStressAndLazyGpuStandby(
            vm, engine, repo, renderer, settingsWin, winEventMonitorProd,
            realMonitorService, primary, maskSource, tempRoot, externalAssetsDir);
        VerifyRepeatedToggleMemoryStability(engine);

        vm.About.OpenAboutPopupCommand.Execute(null);
        settingsWin.UpdateLayout();
        vm.About.OpenThirdPartyLicensesPopupCommand.Execute(null);
        settingsWin.UpdateLayout();
        vm.About.CloseThirdPartyLicensesPopupCommand.Execute(null);
        vm.About.CloseAboutPopupCommand.Execute(null);

        Assert.True(
            bindingErrors.All(err => err.Contains("target element is 'ComboBoxItem'", StringComparison.Ordinal)),
            string.Join(Environment.NewLine, bindingErrors));
        settingsWin.Close();
      } finally {
        PresentationTraceSources.DataBindingSource.Listeners.Remove(bindingListener);
      }
    } finally {
      try { Directory.Delete(tempRoot, recursive: true); } catch { /* Best effort */ }
      try { Directory.Delete(externalAssetsDir, recursive: true); } catch { /* Best effort */ }
    }
  }

  private static void SeedDefaultProfile(
      FolderProfileRepository repo,
      string taskbarPng,
      string minimapPng,
      string lumPng) {
    DimmingProfile defaultProfile = repo.GetActive();
    defaultProfile.GlobalDimmingStrength = 0.60;
    defaultProfile.GlobalFeatherSizePx = 36;
    defaultProfile.GlobalFeatherStrength = 0.55;

    defaultProfile.Layers.AddRange([
      new MaskRegionLayer {
        Name = "Taskbar",
        PngFilePath = taskbarPng,
        OffsetX = 0,
        OffsetY = 1964,
        ReferenceMonitorWidth = 3840,
        ReferenceMonitorHeight = 2160,
        OverrideDimming = false,
        OverrideFeatherSize = false,
        OverrideFeatherStrength = false
      },
      new MaskRegionLayer {
        Name = "Minimap",
        PngFilePath = minimapPng,
        OffsetX = 3120,
        OffsetY = 1460,
        ReferenceMonitorWidth = 3840,
        ReferenceMonitorHeight = 2160,
        OverrideDimming = true,
        DimmingStrength = 0.88,
        OverrideFeatherSize = true,
        OverrideFeatherStrength = true,
        FeatherSizePx = 68,
        FeatherStrength = 0.80
      },
      new MaskRegionLayer {
        Name = "Top Luminance Strip",
        PngFilePath = lumPng,
        OffsetX = 0,
        OffsetY = 0,
        ReferenceMonitorWidth = 3840,
        ReferenceMonitorHeight = 2160,
        ChannelMode = MaskChannelMode.Auto
      }
    ]);
    repo.SaveProfile(defaultProfile);

    string defaultMasksDir = repo.GetMasksDirectory("Default");
    Assert.True(File.Exists(repo.GetProfileConfigPath("Default")));
    Assert.True(Directory.Exists(defaultMasksDir));
    Assert.Equal(3, Directory.GetFiles(defaultMasksDir, "*.png").Length);
    Assert.All(defaultProfile.Layers, l => {
      Assert.False(Path.IsPathRooted(l.PngFilePath));
      Assert.StartsWith("Masks\\", l.PngFilePath, StringComparison.OrdinalIgnoreCase);
    });
  }

  private static void VerifyOverlayWindowStyles(Win32OverlayWindow overlayWindow) {
    uint exStyle = overlayWindow.GetExtendedWindowStyles();
    const uint requiredMask = (uint)(
        WINDOW_EX_STYLE.WS_EX_TOPMOST |
        WINDOW_EX_STYLE.WS_EX_TRANSPARENT |
        WINDOW_EX_STYLE.WS_EX_LAYERED |
        WINDOW_EX_STYLE.WS_EX_NOACTIVATE |
        WINDOW_EX_STYLE.WS_EX_TOOLWINDOW);
    Assert.Equal(requiredMask, exStyle & requiredMask);
  }

  private static void VerifyStrictConfigIsolation(string configFilePath, string profileJsonPath) {
    string appConfigRaw = File.ReadAllText(configFilePath);
    string profileRaw = File.ReadAllText(profileJsonPath);

    Assert.DoesNotContain("targetMonitorDeviceName", profileRaw, StringComparison.OrdinalIgnoreCase);
    Assert.DoesNotContain("startMinimizedToTray", profileRaw, StringComparison.OrdinalIgnoreCase);
    Assert.DoesNotContain("minimizeToTrayOnClose", profileRaw, StringComparison.OrdinalIgnoreCase);
    Assert.DoesNotContain("toggleOverlayHotkey", profileRaw, StringComparison.OrdinalIgnoreCase);
    Assert.DoesNotContain("isOverlayEnabled", profileRaw, StringComparison.OrdinalIgnoreCase);

    Assert.DoesNotContain("globalDimmingStrength", appConfigRaw, StringComparison.OrdinalIgnoreCase);
    Assert.DoesNotContain("\"layers\"", appConfigRaw, StringComparison.OrdinalIgnoreCase);
  }

  private static void VerifySettingsPopupPersistence(SettingsViewModel vm, JsonConfigStore configStore) {
    vm.AppSettings.OpenSettingsPopupCommand.Execute(null);
    Assert.True(vm.AppSettings.IsSettingsPopupOpen);

    vm.AppSettings.StartMinimizedToTray = false;
    vm.AppSettings.MinimizeToTrayOnClose = false;

    AppConfig reloaded = configStore.Load();
    Assert.False(reloaded.StartMinimizedToTray);
    Assert.False(reloaded.MinimizeToTrayOnClose);

    vm.AppSettings.CloseSettingsPopupCommand.Execute(null);
  }

  private static void VerifyMultiProfileLifecycle(
      SettingsViewModel vm,
      OverlayEngine engine,
      FolderProfileRepository repo,
      DCompOverlayRenderer renderer,
      JsonConfigStore configStore,
      string externalAssetsDir) {
    string gamingBoxPng = Path.Combine(externalAssetsDir, "gaming_hud_box.png");
    SampleMaskGenerator.GenerateSolidBarMaskPng(gamingBoxPng, 300, 300, alpha: 1.0);

    vm.Profiles.OpenCreateProfilePopupCommand.Execute(null);
    vm.Profiles.ProposedProfileName = "Gaming";
    vm.Profiles.CopyLayersFromCurrentProfile = false;
    vm.Profiles.ConfirmProfilePopupCommand.Execute(null);

    Assert.Equal("Gaming", vm.Profiles.ActiveProfileName);
    Assert.True(Directory.Exists(repo.GetProfileDirectory("Gaming")));

    DimmingProfile gamingEdit = engine.EnterEditMode();
    gamingEdit.GlobalDimmingStrength = 0.42;
    gamingEdit.GlobalFeatherSizePx = 0;
    gamingEdit.GlobalFeatherStrength = 0.0;
    gamingEdit.Layers.Add(new MaskRegionLayer {
      Name = "Gaming Box",
      PngFilePath = repo.ImportMaskIntoProfile("Gaming", gamingBoxPng),
      IsEnabled = true,
      OffsetX = 0,
      OffsetY = 0,
      ReferenceMonitorWidth = 3840,
      ReferenceMonitorHeight = 2160
    });
    engine.BakeAndExitEditMode();

    Assert.True(File.Exists(repo.GetBakedOverlayPath("Gaming")));
    Assert.True(File.Exists(Path.Combine(repo.GetMasksDirectory("Gaming"), "gaming_hud_box.png")));

    (_, _, _, float aGamingInitial) = renderer.ReadBakedPixelForSelfTest(40, 40);
    Assert.InRange(MathF.Abs(aGamingInitial - 0.42f), 0f, 0.02f);
    Assert.False(renderer.IsEditSwapChainAllocated);
    Assert.True(renderer.ActiveRuntimeVramBytesEstimate <= 2_000_000);

    int bakeGenBefore = engine.BakeGeneration;
    int directLoadsBefore = engine.DirectBakedFileLoadCount;

    vm.Profiles.SelectedProfileName = "Default";
    Assert.Equal("Default", vm.Profiles.ActiveProfileName);
    Assert.Equal(bakeGenBefore, engine.BakeGeneration);
    Assert.Equal(directLoadsBefore + 1, engine.DirectBakedFileLoadCount);
    Assert.Equal(0, engine.LoadedEditLayerBitmapCount);

    vm.Profiles.SelectedProfileName = "Gaming";
    (_, _, _, float aGamingReloaded) = renderer.ReadBakedPixelForSelfTest(40, 40);
    Assert.Equal(bakeGenBefore, engine.BakeGeneration);
    Assert.Equal(directLoadsBefore + 2, engine.DirectBakedFileLoadCount);
    Assert.InRange(MathF.Abs(aGamingReloaded - 0.42f), 0f, 0.02f);

    AppConfig afterSwitch = configStore.Load();
    Assert.False(afterSwitch.StartMinimizedToTray);
    Assert.False(afterSwitch.MinimizeToTrayOnClose);
    Assert.Equal(@"\\.\DISPLAY_4K", afterSwitch.TargetMonitorDeviceName);
    Assert.Equal("Gaming", afterSwitch.ActiveProfileName);

    vm.Profiles.OpenRenameProfilePopupCommand.Execute(null);
    vm.Profiles.ProposedProfileName = "Cinema";
    vm.Profiles.ConfirmProfilePopupCommand.Execute(null);
    Assert.Equal("Cinema", vm.Profiles.ActiveProfileName);
    Assert.False(Directory.Exists(repo.GetProfileDirectory("Gaming")));
    Assert.True(File.Exists(repo.GetBakedOverlayPath("Cinema")));
    Assert.True(File.Exists(Path.Combine(repo.GetMasksDirectory("Cinema"), "gaming_hud_box.png")));

    vm.Profiles.OpenDeleteProfilePopupCommand.Execute(null);
    vm.Profiles.ConfirmProfilePopupCommand.Execute(null);
    Assert.Equal("Default", vm.Profiles.ActiveProfileName);
    Assert.False(Directory.Exists(repo.GetProfileDirectory("Cinema")));

    vm.AppSettings.StartMinimizedToTray = true;
    vm.AppSettings.MinimizeToTrayOnClose = true;
  }

  private static void VerifyLivePreviewAndUndoRedo(
      SettingsViewModel vm,
      OverlayEngine engine,
      FolderProfileRepository repo,
      SettingsWindow settingsWin,
      string customBgPng) {
    vm.IsOverlayEnabled = false;
    vm.Editor.SetPreviewBackgroundPath(customBgPng);
    vm.EnterEditModeCommand.Execute(null);

    LivePreviewWindow previewWin = settingsWin.ActiveLivePreviewWindow
        ?? throw new InvalidOperationException("EnterEditModeCommand did not open LivePreviewWindow.");
    previewWin.UpdateLayout();
    previewWin.Canvas.Measure(new Size(600, 340));
    previewWin.Canvas.Arrange(new Rect(0, 0, 600, 340));
    previewWin.UpdateLayout();

    Assert.True(previewWin.Canvas.HasLoadedBackgroundInMemory);
    Assert.Equal(3, previewWin.Canvas.LastRenderedLayerCount);

    LayerItemViewModel topEditLayer = vm.Editor.EditLayers[0];
    Assert.Equal(MaskChannelMode.AlphaChannel, topEditLayer.ChannelMode);
    topEditLayer.DisplayFeatherSizePx = 84;
    Assert.True(topEditLayer.OverrideFeatherSize);
    Assert.False(topEditLayer.OverrideFeatherStrength);

    Guid firstIdBeforeMove = vm.Editor.EditLayers[0].Id;
    vm.Editor.MoveEditLayer(0, 1);
    Assert.Equal(firstIdBeforeMove, vm.Editor.EditLayers[1].Id);
    Assert.Equal(firstIdBeforeMove, engine.WorkingEditProfile!.Layers[1].Id);

    LayerItemViewModel layerToDelete = vm.Editor.EditLayers[0];
    Guid deletedLayerId = layerToDelete.Id;
    int countBeforeDelete = vm.Editor.EditLayers.Count;

    vm.Editor.RemoveLayer(layerToDelete);
    Assert.Equal(countBeforeDelete - 1, vm.Editor.EditLayers.Count);
    Assert.DoesNotContain(vm.Editor.EditLayers, l => l.Id == deletedLayerId);

    vm.Editor.UndoEdit();
    Assert.Equal(countBeforeDelete, vm.Editor.EditLayers.Count);
    Assert.Equal(deletedLayerId, vm.Editor.EditLayers[0].Id);

    vm.Editor.RedoEdit();
    Assert.Equal(countBeforeDelete - 1, vm.Editor.EditLayers.Count);
    vm.Editor.UndoEdit();

    for (int step = 1; step <= 25; step++) {
      vm.Editor.GlobalValues.EditGlobalDimmingPercent = 10 + step;
    }
    Assert.Equal(20, vm.Editor.UndoHistoryCount);
    for (int step = 0; step < 20; step++) {
      vm.Editor.UndoEdit();
    }
    Assert.Equal(0, vm.Editor.UndoHistoryCount);
    Assert.Equal(20, vm.Editor.RedoHistoryCount);

    LivePreviewCanvas capturedCanvasRef = previewWin.Canvas;
    settingsWin.CloseLivePreviewWindow();
    Assert.False(capturedCanvasRef.HasLoadedBackgroundInMemory);
    Assert.False(engine.IsEditMode);
    Assert.Equal(0, engine.LoadedEditLayerBitmapCount);

    string expectedBgPath = Path.Combine(repo.GetProfileDirectory("Default"), "preview_background.png");
    Assert.Equal("preview_background.png", repo.GetActive().PreviewBackgroundImagePath, ignoreCase: true);
    Assert.True(File.Exists(expectedBgPath));

    vm.Editor.ClearPreviewBackgroundCommand.Execute(null);
    Assert.Null(repo.GetActive().PreviewBackgroundImagePath);
    Assert.False(File.Exists(expectedBgPath));
  }

  private static void VerifyMonitorSwitchScaling(
      SettingsViewModel vm,
      OverlayEngine engine,
      SettingsWindow settingsWin) {
    vm.IsOverlayEnabled = true;
    int bakeGenBefore = engine.BakeGeneration;

    vm.AppSettings.SelectedMonitor = vm.AppSettings.AvailableMonitors.First(m => m.DeviceName == @"\\.\DISPLAY_QHD");
    Assert.Equal(2560, engine.ActiveMonitor.Width);
    Assert.Equal(1440, engine.ActiveMonitor.Height);
    Assert.True(engine.BakeGeneration > bakeGenBefore);
    Assert.True(engine.HasBakedTexture);
    Assert.Equal(0, engine.LoadedEditLayerBitmapCount);

    LayerItemViewModel minimapSummary = vm.BakedSummaryLayers.First(l => l.Name == "Minimap");
    Assert.Equal(2080, minimapSummary.OffsetX);
    Assert.Equal(973, minimapSummary.OffsetY);

    vm.AppSettings.SelectedMonitor = vm.AppSettings.AvailableMonitors.First(m => m.DeviceName == @"\\.\DISPLAY_4K");
    Assert.Equal(3120, minimapSummary.OffsetX);
    Assert.Equal(1460, minimapSummary.OffsetY);
    Assert.Equal(0, engine.LoadedEditLayerBitmapCount);

    vm.EnterEditModeCommand.Execute(null);
    Assert.True(settingsWin.IsLivePreviewWindowOpen);
    vm.Editor.BakeOverlayCommand.Execute(null);
    Assert.False(settingsWin.IsLivePreviewWindowOpen);
    Assert.False(engine.IsEditMode);
    Assert.Equal(0, engine.LoadedEditLayerBitmapCount);
  }

  private static void VerifyGpuNonBlendingAndHistogram(
      DCompOverlayRenderer renderer,
      WicMaskSource maskSource,
      string externalAssetsDir) {
    string solidBoxPng = Path.Combine(externalAssetsDir, "solid_box_100.png");
    SampleMaskGenerator.GenerateSolidBarMaskPng(solidBoxPng, 200, 200, alpha: 1.0);

    var overlapProfile = new DimmingProfile {
      Name = "Overlap Test",
      GlobalDimmingStrength = 0.60,
      GlobalFeatherSizePx = 0,
      GlobalFeatherStrength = 0.0,
      Layers = [
        new MaskRegionLayer {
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
        new MaskRegionLayer {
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

    Assert.InRange(MathF.Abs(rTop), 0f, 1e-4f);
    Assert.InRange(MathF.Abs(gTop), 0f, 1e-4f);
    Assert.InRange(MathF.Abs(bTop), 0f, 1e-4f);
    Assert.InRange(MathF.Abs(aBot - 0.80f), 0f, 0.015f);
    Assert.InRange(MathF.Abs(aTop - 0.35f), 0f, 0.015f);

    overlapProfile.Layers[0].DimmingStrength = 0.0;
    renderer.BakeProfileAndUnloadLayers(overlapProfile, maskSource);
    (_, _, _, float aCutout) = renderer.ReadBakedPixelForSelfTest(100, 100);
    Assert.InRange(MathF.Abs(aCutout), 0f, 0.01f);

    string opaqueBlackOnWhitePng = Path.Combine(externalAssetsDir, "opaque_alpha255_black_bars.png");
    var opaqueVisual = new DrawingVisual();
    using (DrawingContext dc = opaqueVisual.RenderOpen()) {
      dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 320, 180));
      dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, 320, 24));
      dc.DrawRectangle(Brushes.Black, null, new Rect(0, 156, 320, 24));
    }
    var opaqueRtb = new RenderTargetBitmap(320, 180, 96, 96, PixelFormats.Pbgra32);
    opaqueRtb.Render(opaqueVisual);
    var opaqueEncoder = new PngBitmapEncoder();
    opaqueEncoder.Frames.Add(BitmapFrame.Create(opaqueRtb));
    using (var fs = new FileStream(opaqueBlackOnWhitePng, FileMode.Create, FileAccess.Write)) {
      opaqueEncoder.Save(fs);
    }

    var opaqueProfile = new DimmingProfile {
      Name = "Opaque Alpha 255 Test",
      GlobalDimmingStrength = 0.75,
      GlobalFeatherSizePx = 36,
      GlobalFeatherStrength = 0.60,
      Layers = [
        new MaskRegionLayer {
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
    Assert.InRange(MathF.Abs(aOpaqueBar - 0.75f), 0f, 0.03f);
    Assert.InRange(aOpaqueCenter, 0f, 0.02f);
  }

  private static void VerifyIndependentLayersAndZeroAlloc(
      SettingsViewModel vm,
      OverlayEngine engine,
      FolderProfileRepository repo,
      DCompOverlayRenderer renderer,
      string defaultBakedPngPath) {
    renderer.Resize(3840, 2160);
    vm.EnterEditModeCommand.Execute(null);
    vm.Editor.GlobalValues.EditUseIndependentLayers = true;
    vm.Editor.GlobalValues.EditLinkHoverDelays = true;
    vm.Editor.GlobalValues.EditHoverFadeOutDelayMs = 100;
    Assert.Equal(100, vm.Editor.GlobalValues.EditHoverFadeInDelayMs);

    vm.Editor.GlobalValues.EditLinkHoverDelays = false;
    vm.Editor.GlobalValues.EditHoverFadeInDelayMs = 200;
    vm.Editor.GlobalValues.EditHoverFadeDurationMs = 300;
    Assert.Equal(100, vm.Editor.GlobalValues.EditHoverFadeOutDelayMs);
    Assert.Equal(200, vm.Editor.GlobalValues.EditHoverFadeInDelayMs);

    vm.Editor.EditLayers.First(l => l.Name == "Minimap").IgnoreHover = true;
    Guid taskbarId = vm.Editor.EditLayers.First(l => l.Name == "Taskbar").Id;

    vm.Editor.BakeOverlayCommand.Execute(null);
    Assert.True(engine.HasIndependentLayers);
    Assert.False(engine.HasBakedTexture);
    Assert.False(File.Exists(defaultBakedPngPath));
    Assert.Equal(2, engine.HoverController.TrackedLayerCount);

    long t0 = Stopwatch.GetTimestamp();
    long ticks100ms = (long)(0.105 * Stopwatch.Frequency);
    long ticks150ms = (long)(0.150 * Stopwatch.Frequency);
    long ticks205ms = (long)(0.205 * Stopwatch.Frequency);

    engine.HoverController.EvaluateAtCursor(false, 100, 1980, t0);
    engine.HoverController.EvaluateAtCursor(false, 100, 1980, t0 + ticks100ms);
    Assert.False(engine.HoverController.GetLayerDesiredRevealedForSelfTest(taskbarId));

    engine.HoverController.EvaluateAtCursor(true, 100, 1980, t0);
    engine.HoverController.EvaluateAtCursor(true, 100, 1980, t0 + ticks100ms);
    Assert.True(engine.HoverController.GetLayerDesiredRevealedForSelfTest(taskbarId));

    long tMid = t0 + ticks100ms + ticks150ms;
    float midOpacity = engine.HoverController.GetLayerOpacityForSelfTest(taskbarId, tMid);
    Assert.InRange(midOpacity, 0.35f, 0.65f);

    engine.HoverController.EvaluateAtCursor(true, 100, 500, tMid);
    engine.HoverController.EvaluateAtCursor(true, 100, 500, tMid + ticks205ms);
    Assert.False(engine.HoverController.GetLayerDesiredRevealedForSelfTest(taskbarId));

    // Zero-allocation hot paths
    DimmingProfile defaultProfile = repo.GetActive();
    defaultProfile.BoundProcessName = "cyberpunk2077.exe";
    repo.SaveProfile(defaultProfile);
    Assert.Equal("Default", repo.ResolveProfileForForegroundApp("cyberpunk2077", "Cyberpunk 2077"));

    engine.HoverController.EvaluateAtCursor(true, 100, 500, tMid + ticks205ms + 1000);
    _ = repo.ResolveProfileForForegroundApp("explorer", "Desktop");
    _ = repo.ResolveProfileForForegroundApp("cyberpunk2077", "Cyberpunk 2077");

    long allocBefore = GC.GetAllocatedBytesForCurrentThread();
    for (int iter = 0; iter < 1000; iter++) {
      engine.HoverController.EvaluateAtCursor(true, 200 + (iter & 31), 500, tMid + ticks205ms + 2000 + iter);
      _ = repo.ResolveProfileForForegroundApp("cyberpunk2077", "Cyberpunk 2077");
      _ = repo.ResolveProfileForForegroundApp("explorer", "Desktop");
    }
    Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocBefore);

    defaultProfile.BoundProcessName = null;
    repo.SaveProfile(defaultProfile);

    using (var winEventMonitor = new WinEventActiveWindowMonitor(Dispatcher.CurrentDispatcher)) {
      winEventMonitor.Start();
      Assert.True(winEventMonitor.IsRunning);
      winEventMonitor.Stop();
    }

    vm.EnterEditModeCommand.Execute(null);
    vm.Editor.GlobalValues.EditUseIndependentLayers = false;
    vm.Editor.BakeOverlayCommand.Execute(null);

    int commitsBefore = renderer.CompositionCommitCount;
    for (int iter = 0; iter < 100; iter++) {
      renderer.RenderBaked();
    }
    Assert.Equal(commitsBefore, renderer.CompositionCommitCount);
  }

  private static void VerifyStressAndLazyGpuStandby(
      SettingsViewModel vm,
      OverlayEngine engine,
      FolderProfileRepository repo,
      DCompOverlayRenderer renderer,
      SettingsWindow settingsWin,
      WinEventActiveWindowMonitor winEventMonitorProd,
      DisplayMonitorService realMonitorService,
      MonitorDescriptor primary,
      WicMaskSource maskSource,
      string tempRoot,
      string externalAssetsDir) {
    _ = winEventMonitorProd.ResolveProcessMetadataForTest(uint.MaxValue - 1);
    long allocBeforeNegPid = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 500; i++) {
      _ = winEventMonitorProd.ResolveProcessMetadataForTest(uint.MaxValue - 1);
    }
    Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocBeforeNegPid);

    string hudMinimap4K = Path.Combine(externalAssetsDir, "hud_4k_minimap.png");
    string hudHotbar4K = Path.Combine(externalAssetsDir, "hud_4k_hotbar.png");
    string hudQuest4K = Path.Combine(externalAssetsDir, "hud_4k_quest.png");
    SampleMaskGenerator.GenerateRoundedHudMaskPng(hudMinimap4K, 380, 380, cornerRadius: 36);
    SampleMaskGenerator.GenerateSolidBarMaskPng(hudHotbar4K, 1400, 110, alpha: 0.92);
    SampleMaskGenerator.GenerateRoundedHudMaskPng(hudQuest4K, 420, 260, cornerRadius: 20);

    vm.Profiles.OpenCreateProfilePopupCommand.Execute(null);
    vm.Profiles.ProposedProfileName = "Hud4KStress";
    vm.Profiles.CopyLayersFromCurrentProfile = false;
    vm.Profiles.ConfirmProfilePopupCommand.Execute(null);

    DimmingProfile stressEditInit = engine.EnterEditMode();
    stressEditInit.Layers.AddRange([
      new MaskRegionLayer { Name = "4K Minimap", PngFilePath = repo.ImportMaskIntoProfile("Hud4KStress", hudMinimap4K), OffsetX = 3420, OffsetY = 40, ReferenceMonitorWidth = 3840, ReferenceMonitorHeight = 2160 },
      new MaskRegionLayer { Name = "4K Hotbar", PngFilePath = repo.ImportMaskIntoProfile("Hud4KStress", hudHotbar4K), OffsetX = 1220, OffsetY = 2020, ReferenceMonitorWidth = 3840, ReferenceMonitorHeight = 2160 },
      new MaskRegionLayer { Name = "4K QuestLog", PngFilePath = repo.ImportMaskIntoProfile("Hud4KStress", hudQuest4K), OffsetX = 3380, OffsetY = 460, ReferenceMonitorWidth = 3840, ReferenceMonitorHeight = 2160 }
    ]);
    engine.BakeAndExitEditMode();

    renderer.RetainSelfTestReadbackTexture = false;
    long vramAfterWarmupCycle = 0;
    var trackedPreviewWins = new List<WeakReference<LivePreviewWindow>>();
    for (int cycle = 1; cycle <= 20; cycle++) {
      vm.Profiles.SelectedProfileName = "Default";
      vm.Profiles.SelectedProfileName = "Hud4KStress";
      vm.EnterEditModeCommand.Execute(null);
      TrackWeakPreview(settingsWin, trackedPreviewWins);
      vm.Editor.GlobalValues.EditGlobalFeatherSizePx = 20 + (cycle % 16);
      vm.Editor.BakeOverlayCommand.Execute(null);
      renderer.Resize(3840, 2160);

      Assert.Equal(0, engine.LoadedEditLayerBitmapCount);
      Assert.False(renderer.IsEditSwapChainAllocated);

      if (cycle == 3) {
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

    Assert.Equal(0, trackedPreviewWins.Count(w => w.TryGetTarget(out _)));
    long vramGrowthBytes = renderer.QueryProcessVramBytes() - vramAfterWarmupCycle;
    Assert.True(vramGrowthBytes <= 8 * 1024 * 1024);

    string lazyRoot = Path.Combine(tempRoot, "_lazy_gpu_test");
    Directory.CreateDirectory(lazyRoot);
    var lazyStore = new JsonConfigStore(lazyRoot);
    AppConfig lazyCfg = lazyStore.Load();
    lazyCfg.IsOverlayEnabled = false;
    lazyCfg.ToggleOverlayHotkey = HotkeyBinding.Empty;
    lazyStore.Save(lazyCfg);

    var lazyRepo = new FolderProfileRepository(lazyStore, lazyCfg);
    DimmingProfile lazyProf = lazyRepo.GetActive();
    lazyProf.Layers.Add(new MaskRegionLayer {
      Name = "LazyHud",
      PngFilePath = lazyRepo.ImportMaskIntoProfile("Default", hudMinimap4K),
      OffsetX = 100,
      OffsetY = 100,
      ReferenceMonitorWidth = 3840,
      ReferenceMonitorHeight = 2160
    });
    lazyRepo.SaveProfile(lazyProf);

    using var lazyWin = new Win32OverlayWindow(primary);
    using var lazyRenderer = new DCompOverlayRenderer();
    using var lazyHotkey = new GlobalHotkeyService();
    using var lazyEngine = new OverlayEngine(
        Dispatcher.CurrentDispatcher,
        realMonitorService,
        maskSource,
        lazyRepo,
        lazyWin,
        lazyRenderer,
        lazyHotkey);

    lazyEngine.Initialize();
    Assert.False(lazyRenderer.IsInitialized);

    lazyEngine.SetOverlayEnabled(true);
    Assert.True(lazyRenderer.IsInitialized);
    Assert.True(lazyRenderer.HasBakedTexture);
  }

  private static void VerifyRepeatedToggleMemoryStability(OverlayEngine engine) {
    using var tray = new TrayIconManager(engine, () => { }, () => { });

    // Warm up 4 toggle cycles
    for (int i = 0; i < 4; i++) {
      engine.SetOverlayEnabled(false);
      engine.SetOverlayEnabled(true);
    }

    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    long managedBefore = GC.GetTotalMemory(forceFullCollection: true);

    for (int i = 0; i < 40; i++) {
      engine.SetOverlayEnabled(false);
      engine.SetOverlayEnabled(true);
    }

    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    long managedAfter = GC.GetTotalMemory(forceFullCollection: true);

    // 40 full off/on toggle cycles (80 toggles) should not accumulate managed memory (< 1 MB noise allowance)
    Assert.True(
        managedAfter - managedBefore < 1024 * 1024,
        $"Managed memory grew by {(managedAfter - managedBefore) / 1024.0:F1} KB across 40 overlay toggle cycles.");
  }

  private sealed class DelegateBindingTraceListener(Action<string> onError) : TraceListener {
    private readonly System.Text.StringBuilder _buffer = new();

    public override void Write(string? message) {
      if (!string.IsNullOrEmpty(message)) {
        _buffer.Append(message);
      }
    }

    public override void WriteLine(string? message) {
      _buffer.Append(message);
      string full = _buffer.ToString();
      _buffer.Clear();
      if (!string.IsNullOrWhiteSpace(full)) {
        onError(full);
      }
    }
  }
}
