using System.IO;
using OledShield.Abstractions;
using OledShield.Infrastructure;
using OledShield.Models;
using OledShield.Rendering;
using OledShield.Tests.TestHelpers;
using Xunit;

namespace OledShield.Tests;

public sealed class ProfileAndConfigTests {
  [Fact]
  public void MonitorDiscovery_ReturnsAtLeastOneMonitor() {
    var service = new DisplayMonitorService();
    IReadOnlyList<MonitorDescriptor> monitors = service.GetMonitors();

    Assert.NotEmpty(monitors);
    MonitorDescriptor primary = service.ResolveTargetMonitor(null);
    Assert.False(string.IsNullOrWhiteSpace(primary.DisplayLabel));
  }

  [Fact]
  public void WicMaskSource_DetectsAlphaAndLuminanceChannels() {
    string dir = Path.Combine(Path.GetTempPath(), $"OledShield_WicTest_{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    try {
      string alphaPng = Path.Combine(dir, "taskbar_alpha.png");
      string lumPng = Path.Combine(dir, "topbar_lum.png");

      SampleMaskGenerator.GenerateSolidBarMaskPng(alphaPng, 640, 48, alpha: 0.90);
      SampleMaskGenerator.GenerateGrayscaleLuminanceSamplePng(lumPng, 640, 48);

      using var maskSource = new WicMaskSource();
      MaskImageInfo alphaInfo = maskSource.InspectImage(alphaPng);
      MaskImageInfo lumInfo = maskSource.InspectImage(lumPng);

      Assert.True(alphaInfo.HasAlphaChannel);
      Assert.False(lumInfo.HasAlphaChannel);
    } finally {
      try { Directory.Delete(dir, recursive: true); } catch { /* Best effort */ }
    }
  }

  [Fact]
  public void FolderProfileRepository_MigratesLegacyV3Config() {
    string dir = Path.Combine(Path.GetTempPath(), $"OledShield_MigrationTest_{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    try {
      string taskbarPng = Path.Combine(dir, "taskbar_alpha.png");
      string customBgPng = Path.Combine(dir, "hud_screenshot_bg.png");
      SampleMaskGenerator.GenerateSolidBarMaskPng(taskbarPng, 640, 48, alpha: 0.90);
      SampleMaskGenerator.GenerateGrayscaleLuminanceSamplePng(customBgPng, 640, 360);

      string legacyRoot = Path.Combine(dir, "legacy");
      Directory.CreateDirectory(legacyRoot);

      var legacyStore = new JsonConfigStore(legacyRoot);
      var legacyCfg = new AppConfig {
        SchemaVersion = 3,
        PreviewBackgroundImagePath = customBgPng,
        Profiles = [
          new DimmingProfile {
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

      Assert.Equal(@"\\.\DISPLAY_QHD", migratedRepo.CurrentConfig.TargetMonitorDeviceName);
      Assert.Null(migratedRepo.CurrentConfig.Profiles);
      Assert.True(File.Exists(migratedRepo.GetProfileConfigPath("Default")));
      Assert.True(File.Exists(Path.Combine(migratedRepo.GetMasksDirectory("Default"), "taskbar_alpha.png")));
      Assert.Equal(customBgPng, migratedRepo.GetActive().PreviewBackgroundImagePath);
    } finally {
      try { Directory.Delete(dir, recursive: true); } catch { /* Best effort */ }
    }
  }

  [Fact]
  public void CenterLockDetector_DetectsSnapBackAndReleasesOnLeave() {
    var detector = new IndependentLayerHoverController.CenterLockDetectorState();

    Assert.False(detector.UpdateAndCheckLocked(1920, 1080, 1920, 1080));
    Assert.False(detector.UpdateAndCheckLocked(1926, 1083, 1920, 1080));
    Assert.True(detector.UpdateAndCheckLocked(1920, 1080, 1920, 1080));
    Assert.True(detector.UpdateAndCheckLocked(1921, 1080, 1920, 1080));
    Assert.False(detector.UpdateAndCheckLocked(1980, 1140, 1920, 1080));
  }
}
