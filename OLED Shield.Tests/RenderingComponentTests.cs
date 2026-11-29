using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using OledShield.Abstractions;
using OledShield.Infrastructure;
using OledShield.Models;
using OledShield.Rendering;
using OledShield.Tests.TestHelpers;
using Xunit;

namespace OledShield.Tests;

public sealed class RenderingComponentTests {
  [Fact]
  public void LayerBoundsCalculator_CountsOnlyEnabledLayersWithPaths() {
    Assert.Equal(0, LayerBoundsCalculator.CountEnabledLayers(null));
    Assert.False(LayerBoundsCalculator.HasAnyEnabledLayer([]));

    var layers = new List<MaskRegionLayer> {
      new() { Name = "Valid", IsEnabled = true, PngFilePath = @"Masks\a.png" },
      new() { Name = "Disabled", IsEnabled = false, PngFilePath = @"Masks\b.png" },
      new() { Name = "NoPath", IsEnabled = true, PngFilePath = "   " }
    };

    Assert.Equal(1, LayerBoundsCalculator.CountEnabledLayers(layers));
    Assert.True(LayerBoundsCalculator.HasAnyEnabledLayer(layers));
  }

  [Fact]
  public void LayerBoundsCalculator_ComputesScaledBoundsFeatherPadAndClamps() {
    var profile = new DimmingProfile {
      GlobalFeatherSizePx = 20,
      GlobalFeatherStrength = 0.5
    };
    var layer = new MaskRegionLayer {
      OffsetX = 10,
      OffsetY = 10,
      ReferenceMonitorWidth = 3840,
      ReferenceMonitorHeight = 2160
    };

    LayerBoundsCalculator.ScaledLayerMetrics metrics = LayerBoundsCalculator.ComputeMetrics(
        layer, profile, monitorWidth: 1920, monitorHeight: 1080, imageWidth: 200, imageHeight: 100);

    Assert.Equal(0.5f, metrics.ScaleX, precision: 3);
    Assert.Equal(0.5f, metrics.ScaleY, precision: 3);
    Assert.Equal(10, metrics.ScaledFeatherSizePx);
    Assert.Equal(29, metrics.FeatherPadPx);
    // Left = max(0, 5 - 29) = 0, Top = max(0, 5 - 29) = 0, Right = 5 + 100 + 29 = 134, Bottom = 5 + 50 + 29 = 84
    Assert.Equal(new PixelRect(0, 0, 134, 84), metrics.ClampedSurfaceBounds);
  }

  [Fact]
  public void GameAwareCursorSampler_PacksNegativeMultiMonitorCenterAndSmoothSteps() {
    var leftMonitor = new MonitorDescriptor(@"\\.\DISPLAY2", "Left", -1920, -1080, 1920, 1080, false, 96, 96);
    long packed = GameAwareCursorSampler.PackMonitorCenter(leftMonitor);

    int cx = (int)(uint)(packed & 0xFFFFFFFF);
    int cy = (int)(uint)((ulong)packed >> 32);
    Assert.Equal(-960, cx);
    Assert.Equal(-540, cy);

    Assert.Equal(1f, GameAwareCursorSampler.SmoothStepLerp(1f, 0f, -0.5), precision: 4);
    Assert.Equal(0.5f, GameAwareCursorSampler.SmoothStepLerp(1f, 0f, 0.5), precision: 4);
    Assert.Equal(0f, GameAwareCursorSampler.SmoothStepLerp(1f, 0f, 1.5), precision: 4);
    Assert.Equal(0.5f, GameAwareCursorSampler.SmoothStepLerp(0f, 1f, 0.5), precision: 4);
  }

  [Fact]
  public void UiDispatcherCoalescer_CoalescesBurstsAndSupportsResetPending() {
    StaTestRunner.Run(() => {
      Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
      int paramlessCount = 0;
      var paramless = new UiDispatcherCoalescer(dispatcher, () => paramlessCount++);

      int payloadCalls = 0;
      int lastPayload = -1;
      var withPayload = new UiDispatcherCoalescer<int>(dispatcher, v => {
        payloadCalls++;
        lastPayload = v;
      });

      // Queue bursts from a background thread while the STA dispatcher is not pumping yet
      Task.Run(() => {
        for (int i = 0; i < 50; i++) {
          paramless.Post();
          withPayload.Post(i, executeInlineIfOnUiThread: false);
        }
      }).Wait();

      dispatcher.Invoke(() => { }, DispatcherPriority.Background);
      Assert.Equal(1, paramlessCount);
      Assert.Equal(1, payloadCalls);
      Assert.Equal(49, lastPayload);

      // Verify ResetPending suppresses stale queued value
      Task.Run(() => withPayload.Post(999, executeInlineIfOnUiThread: false)).Wait();
      withPayload.ResetPending(0);
      dispatcher.Invoke(() => { }, DispatcherPriority.Background);
      Assert.Equal(1, payloadCalls);
      Assert.Equal(49, lastPayload);
    }, initializeWpfApplication: false);
  }

  [Fact]
  public void AdaptiveBakedCursorTracker_RapidStartStopCyclesDoNotThrow() {
    var monitor = new MonitorDescriptor(@"\\.\DISPLAY1", "Primary", 0, 0, 1920, 1080, true, 96, 96);
    using var tracker = new AdaptiveBakedCursorTracker();
    tracker.ConfigureRegions(monitor, [new PixelRect(0, 0, 100, 100)], 50, 50, 100);

    for (int i = 0; i < 15; i++) {
      tracker.Start();
      Assert.True(tracker.IsRunning);
      tracker.Stop();
      Assert.False(tracker.IsRunning);
    }
  }

  [Fact]
  public void DimmingProfile_ClearBakedMetadataResetsAllFields() {
    var profile = new DimmingProfile {
      BakedWidth = 3840,
      BakedHeight = 2160,
      BakedRegionX = 10,
      BakedRegionY = 20,
      BakedRegionWidth = 300,
      BakedRegionHeight = 200
    };

    Assert.True(profile.HasBakedMetadata);
    profile.ClearBakedMetadata();
    Assert.False(profile.HasBakedMetadata);
    Assert.Equal(0, profile.BakedWidth);
    Assert.Equal(0, profile.BakedRegionHeight);
  }

  [Fact]
  public void ProfileAssetStore_CleanupUnusedMaskFilesDeletesOnlyUnreferencedProfileMasks() {
    string tempRoot = Path.Combine(Path.GetTempPath(), $"OledShield_CleanupTest_{Guid.NewGuid():N}");
    string externalDir = Path.Combine(Path.GetTempPath(), $"OledShield_ExtCleanup_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempRoot);
    Directory.CreateDirectory(externalDir);

    try {
      var policy = new ProfilePathPolicy(tempRoot);
      var assets = new ProfileAssetStore(policy);

      string removedSrc = Path.Combine(externalDir, "removed.png");
      string keptSrc = Path.Combine(externalDir, "kept.png");
      string externalSrc = Path.Combine(externalDir, "outside.png");
      File.WriteAllBytes(removedSrc, [1, 2]);
      File.WriteAllBytes(keptSrc, [3, 4]);
      File.WriteAllBytes(externalSrc, [5, 6]);

      string relRemoved = assets.ImportMaskIntoProfile("Default", removedSrc);
      string relKept = assets.ImportMaskIntoProfile("Default", keptSrc);

      var prev = new DimmingProfile {
        Name = "Default",
        Layers = [
          new MaskRegionLayer { Name = "Removed", PngFilePath = relRemoved },
          new MaskRegionLayer { Name = "Kept", PngFilePath = relKept },
          new MaskRegionLayer { Name = "External", PngFilePath = externalSrc }
        ]
      };
      var saved = new DimmingProfile {
        Name = "Default",
        Layers = [
          new MaskRegionLayer { Name = "Kept", PngFilePath = relKept }
        ]
      };

      assets.CleanupUnusedMaskFiles(prev, saved);

      Assert.False(File.Exists(assets.ResolveLayerMaskPath("Default", relRemoved)));
      Assert.True(File.Exists(assets.ResolveLayerMaskPath("Default", relKept)));
      Assert.True(File.Exists(externalSrc));
    } finally {
      try { Directory.Delete(tempRoot, recursive: true); } catch { /* Best effort */ }
      try { Directory.Delete(externalDir, recursive: true); } catch { /* Best effort */ }
    }
  }

  [Fact]
  public void HoverLayerStateMachine_HandlesDelayRevealMidFadeReversalAndReset() {
    var monitor = new MonitorDescriptor(@"\\.\DISPLAY1", "Primary", 0, 0, 1920, 1080, true, 96, 96);
    Guid layerId = Guid.NewGuid();
    byte[] fullOpaqueGrid = new byte[100 * 100];
    Array.Fill(fullOpaqueGrid, (byte)0xFF);
    var hitMap = new LayerAlphaHitMap(0, 0, 100, 100, 100, 100, fullOpaqueGrid);

    var sm = new HoverLayerStateMachine();
    sm.Configure([new IndependentLayerHoverController.TrackedLayer(layerId, hitMap)], 100, 200, 300);

    long t0 = Stopwatch.GetTimestamp();
    long ticks105ms = (long)(0.105 * Stopwatch.Frequency);
    long ticks150ms = (long)(0.150 * Stopwatch.Frequency);

    // Before delay expires: pending, not yet revealed
    Assert.False(sm.EvaluateAndQueueCommands(monitor, true, 50, 50, t0, out bool pending1, out bool any1));
    Assert.True(pending1);
    Assert.True(any1);
    Assert.False(sm.GetLayerDesiredRevealed(layerId));

    // After 105ms delay: revealed and animation command queued
    Assert.True(sm.EvaluateAndQueueCommands(monitor, true, 50, 50, t0 + ticks105ms, out _, out _));
    Assert.True(sm.GetLayerDesiredRevealed(layerId));

    Span<HoverLayerStateMachine.PendingAnimationCommand> cmdBuf = stackalloc HoverLayerStateMachine.PendingAnimationCommand[4];
    int cmdCount = sm.DrainPendingCommands(cmdBuf, out _, out int epoch);
    Assert.Equal(1, cmdCount);
    Assert.Equal(layerId, cmdBuf[0].LayerId);
    Assert.Equal(0f, cmdBuf[0].ToOpacity);
    Assert.Equal(epoch, cmdBuf[0].Epoch);

    // Mid-fade opacity ~0.5
    float mid = sm.GetLayerOpacity(layerId, t0 + ticks105ms + ticks150ms);
    Assert.InRange(mid, 0.35f, 0.65f);

    // Collect resets restores opacity to 1.0 and queues layerId
    Assert.True(sm.CollectResetsToVisible());
    Assert.False(sm.GetLayerDesiredRevealed(layerId));
    Span<Guid> resetBuf = stackalloc Guid[4];
    Assert.Equal(1, sm.DrainPendingResets(resetBuf, out _));
    Assert.Equal(layerId, resetBuf[0]);
  }

  [Fact]
  public void ForegroundProfileAutoSwitcher_SwitchesAndRestoresFallback() {
    string tempRoot = Path.Combine(Path.GetTempPath(), $"OledShield_AutoSwitch_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempRoot);
    try {
      var store = new JsonConfigStore(tempRoot);
      var repo = new FolderProfileRepository(store);

      DimmingProfile gaming = repo.CreateProfile("Gaming");
      gaming.BoundProcessName = "cyberpunk2077.exe";
      repo.SaveProfile(gaming);
      repo.SetActiveProfile("Default");

      var switcher = new ForegroundProfileAutoSwitcher(repo);

      // Focus bound game -> switches to Gaming
      switcher.OnForegroundWindowChanged(new ForegroundWindowInfo(1, 100, "cyberpunk2077", null, "Cyberpunk 2077"));
      Assert.Equal("Gaming", repo.GetActive().Name);

      // Focus unrelated app -> restores Default fallback
      switcher.OnForegroundWindowChanged(new ForegroundWindowInfo(2, 200, "notepad", null, "Untitled"));
      Assert.Equal("Default", repo.GetActive().Name);

      // Focus game again, then user manually switches -> fallback cleared
      switcher.OnForegroundWindowChanged(new ForegroundWindowInfo(1, 100, "cyberpunk2077", null, "Cyberpunk 2077"));
      Assert.Equal("Gaming", repo.GetActive().Name);
      switcher.NotifyProfileChangedExternally();
      switcher.OnForegroundWindowChanged(new ForegroundWindowInfo(2, 200, "notepad", null, "Untitled"));
      Assert.Equal("Gaming", repo.GetActive().Name);
    } finally {
      try { Directory.Delete(tempRoot, recursive: true); } catch { /* Best effort */ }
    }
  }

  [Fact]
  public void OverlayStatusFormatter_FormatsAllStates() {
    var monitor = new MonitorDescriptor(@"\\.\DISPLAY1", "Primary", 0, 0, 3840, 2160, true, 96, 96);
    var profile = new DimmingProfile {
      Name = "Gaming",
      UseIndependentLayers = true,
      Layers = [new MaskRegionLayer { Name = "HUD", IsEnabled = true, PngFilePath = @"Masks\hud.png" }]
    };

    string edit = OverlayStatusFormatter.Format(profile, profile, monitor, true, true, true, true, true, false, 0, false);
    Assert.Contains("EDIT MODE", edit);
    Assert.Contains("1 Active Layer(s)", edit);

    string pausedStandby = OverlayStatusFormatter.Format(profile, null, monitor, false, true, false, false, false, false, 0, false);
    Assert.Contains("GPU Standby", pausedStandby);

    string independent = OverlayStatusFormatter.Format(profile, null, monitor, false, true, true, true, true, true, 2, true);
    Assert.Contains("Independent Layers", independent);
    Assert.Contains("3840×2160 HDR", independent);
    Assert.Contains("2 Live Layer(s)", independent);

    profile.UseIndependentLayers = false;
    string baked = OverlayStatusFormatter.Format(profile, null, monitor, false, true, true, true, true, false, 0, false);
    Assert.Contains("Baked Runtime", baked);
    Assert.Contains("3840×2160 SDR", baked);
  }
}
