using System.IO;
using OledShield.Infrastructure;
using OledShield.Models;
using Xunit;

namespace OledShield.Tests;

public sealed class FolderProfileRepositoryTests : IDisposable {
  private readonly string _tempRoot;
  private readonly string _externalDir;

  public FolderProfileRepositoryTests() {
    _tempRoot = Path.Combine(Path.GetTempPath(), $"OledShield_RepoTests_{Guid.NewGuid():N}");
    _externalDir = Path.Combine(Path.GetTempPath(), $"OledShield_ExtAssets_{Guid.NewGuid():N}");
    Directory.CreateDirectory(_tempRoot);
    Directory.CreateDirectory(_externalDir);
  }

  public void Dispose() {
    try { Directory.Delete(_tempRoot, recursive: true); } catch { /* Best effort */ }
    try { Directory.Delete(_externalDir, recursive: true); } catch { /* Best effort */ }
  }

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("   ")]
  [InlineData("...")]
  [InlineData("CON")]
  [InlineData("nul")]
  [InlineData("COM1")]
  [InlineData("LPT9")]
  [InlineData("Masks")]
  [InlineData("bad/name")]
  [InlineData("bad\\name")]
  [InlineData("bad:name")]
  public void ProfilePathPolicy_RejectsInvalidAndReservedNames(string? invalidName) {
    var policy = new ProfilePathPolicy(_tempRoot);

    bool valid = policy.TryValidateProfileName(invalidName, out _, out string? error);

    Assert.False(valid);
    Assert.False(string.IsNullOrWhiteSpace(error));
  }

  [Fact]
  public void ProfilePathPolicy_RejectsNamesOver64CharsAndExistingDuplicates() {
    var policy = new ProfilePathPolicy(_tempRoot);
    Directory.CreateDirectory(policy.GetProfileDirectory("Existing"));

    Assert.False(policy.TryValidateProfileName(new string('a', 65), out _, out _));
    Assert.False(policy.TryValidateProfileName("Existing", out _, out _));
    Assert.True(policy.TryValidateProfileName("existing", out string clean, out _, ignoreCurrentName: "Existing"));
    Assert.Equal("existing", clean);
  }

  [Fact]
  public void ProfileAssetStore_DeduplicatesIdenticalMasksAndSuffixesCollisions() {
    var policy = new ProfilePathPolicy(_tempRoot);
    var assets = new ProfileAssetStore(policy);

    string srcA = Path.Combine(_externalDir, "hud.png");
    File.WriteAllBytes(srcA, [1, 2, 3, 4]);

    string rel1 = assets.ImportMaskIntoProfile("Default", srcA);
    string rel2 = assets.ImportMaskIntoProfile("Default", srcA);

    Assert.Equal(@"Masks\hud.png", rel1);
    Assert.Equal(@"Masks\hud.png", rel2);

    // Different content with same file name must get _2 suffix instead of overwriting
    string otherDir = Path.Combine(_externalDir, "other");
    Directory.CreateDirectory(otherDir);
    string srcB = Path.Combine(otherDir, "hud.png");
    File.WriteAllBytes(srcB, [1, 2, 3, 4, 5, 6, 7, 8]);

    string rel3 = assets.ImportMaskIntoProfile("Default", srcB);
    Assert.Equal(@"Masks\hud_2.png", rel3);
    Assert.True(File.Exists(assets.ResolveLayerMaskPath("Default", rel3)));
  }

  [Fact]
  public void ProfileAssetStore_ReplacesAndClearsPreviewBackgroundFiles() {
    var policy = new ProfilePathPolicy(_tempRoot);
    var assets = new ProfileAssetStore(policy);

    string jpgSrc = Path.Combine(_externalDir, "bg.jpg");
    string pngSrc = Path.Combine(_externalDir, "bg.png");
    File.WriteAllBytes(jpgSrc, [10, 20]);
    File.WriteAllBytes(pngSrc, [30, 40, 50]);

    string? first = assets.ImportPreviewBackgroundIntoProfile("Default", jpgSrc);
    Assert.Equal("preview_background.jpg", first);
    Assert.True(File.Exists(Path.Combine(policy.GetProfileDirectory("Default"), "preview_background.jpg")));

    string? second = assets.ImportPreviewBackgroundIntoProfile("Default", pngSrc);
    Assert.Equal("preview_background.png", second);
    Assert.False(File.Exists(Path.Combine(policy.GetProfileDirectory("Default"), "preview_background.jpg")));
    Assert.True(File.Exists(Path.Combine(policy.GetProfileDirectory("Default"), "preview_background.png")));

    string? cleared = assets.ImportPreviewBackgroundIntoProfile("Default", null);
    Assert.Null(cleared);
    Assert.False(File.Exists(Path.Combine(policy.GetProfileDirectory("Default"), "preview_background.png")));
  }

  [Fact]
  public void AppProfileRuleIndex_MatchesProcessAndWindowTitleWithZeroAllocations() {
    var store = new JsonConfigStore(_tempRoot);
    var repo = new FolderProfileRepository(store);

    DimmingProfile gaming = repo.CreateProfile("Gaming");
    gaming.BoundProcessName = "Cyberpunk2077.exe";
    repo.SaveProfile(gaming);

    DimmingProfile browser = repo.CreateProfile("Browser");
    browser.BoundProcessName = "chrome";
    browser.BoundWindowTitlePattern = "YouTube";
    repo.SaveProfile(browser);

    Assert.True(repo.HasAnyAppProfileBindings);
    Assert.Equal("Gaming", repo.ResolveProfileForForegroundApp("cyberpunk2077", "Cyberpunk 2077"));
    Assert.Equal("Browser", repo.ResolveProfileForForegroundApp("chrome", "Music - YouTube"));
    Assert.Null(repo.ResolveProfileForForegroundApp("chrome", "Docs - Google"));
    Assert.Null(repo.ResolveProfileForForegroundApp("notepad", "Untitled"));

    // Warm up and verify zero allocations on the hot path
    _ = repo.ResolveProfileForForegroundApp("cyberpunk2077", "Cyberpunk 2077");
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 1000; i++) {
      _ = repo.ResolveProfileForForegroundApp("cyberpunk2077", "Cyberpunk 2077");
      _ = repo.ResolveProfileForForegroundApp("chrome", "Music - YouTube");
      _ = repo.ResolveProfileForForegroundApp("notepad", "Untitled");
    }
    Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
  }

  [Fact]
  public void Repository_SupportsCaseOnlyRenameCloneAssetsAndRefusesLastDelete() {
    var store = new JsonConfigStore(_tempRoot);
    var repo = new FolderProfileRepository(store);

    // Cannot delete the only remaining profile
    Assert.False(repo.DeleteProfile("Default"));

    string maskSrc = Path.Combine(_externalDir, "bar.png");
    File.WriteAllBytes(maskSrc, [1, 2, 3, 4]);
    string bgSrc = Path.Combine(_externalDir, "preview.png");
    File.WriteAllBytes(bgSrc, [5, 6, 7]);

    DimmingProfile active = repo.GetActive();
    active.Layers.Add(new MaskRegionLayer { Name = "Bar", PngFilePath = maskSrc });
    active.PreviewBackgroundImagePath = repo.ImportPreviewBackgroundIntoProfile("Default", bgSrc);
    repo.SaveProfile(active);
    File.WriteAllBytes(repo.GetBakedOverlayPath("Default"), [9, 9, 9]);

    // Clone active profile with all assets
    DimmingProfile cloned = repo.CreateProfile("Gaming", copyFromActive: true);
    Assert.Equal("Gaming", cloned.Name);
    Assert.True(File.Exists(Path.Combine(repo.GetMasksDirectory("Gaming"), "bar.png")));
    Assert.True(File.Exists(repo.GetBakedOverlayPath("Gaming")));
    Assert.Equal("preview_background.png", cloned.PreviewBackgroundImagePath);
    Assert.True(File.Exists(Path.Combine(repo.GetProfileDirectory("Gaming"), "preview_background.png")));

    // Case-only rename on NTFS
    DimmingProfile renamed = repo.RenameProfile("Gaming", "gaming");
    Assert.Equal("gaming", renamed.Name);
    Assert.Equal("gaming", repo.GetActive().Name);
    Assert.True(File.Exists(repo.GetProfileConfigPath("gaming")));
  }

  [Fact]
  public void Repository_BacksUpAndRecoversCorruptProfileJson() {
    var store = new JsonConfigStore(_tempRoot);
    var repo = new FolderProfileRepository(store);
    repo.CreateProfile("Broken");
    Assert.True(repo.SetActiveProfile("Default"));

    string brokenJsonPath = repo.GetProfileConfigPath("Broken");
    File.WriteAllText(brokenJsonPath, "{ invalid json !!!");

    // Switching to the corrupted profile must back it up and recover cleanly
    Assert.True(repo.SetActiveProfile("Broken"));
    Assert.Equal("Broken", repo.GetActive().Name);

    string[] backups = Directory.GetFiles(repo.GetProfileDirectory("Broken"), "profile.json.corrupt.*.bak");
    Assert.Single(backups);
  }
}
