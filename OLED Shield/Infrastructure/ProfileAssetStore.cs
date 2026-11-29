using System.Diagnostics;
using System.IO;
using OledShield.Models;

namespace OledShield.Infrastructure;

/// <summary>
/// Manages per-profile file assets: PNG mask import/deduplication, relative path resolution,
/// preview background storage, and duplicating assets when cloning a profile.
/// </summary>
internal sealed class ProfileAssetStore {
  private readonly ProfilePathPolicy _paths;

  public ProfileAssetStore(ProfilePathPolicy paths) {
    _paths = paths ?? throw new ArgumentNullException(nameof(paths));
  }

  public string ResolveLayerMaskPath(string profileName, string storedPath) {
    if (string.IsNullOrWhiteSpace(storedPath)) {
      return string.Empty;
    }

    if (Path.IsPathRooted(storedPath)) {
      return Path.GetFullPath(storedPath);
    }

    string profileDir = _paths.GetProfileDirectory(profileName);
    return Path.GetFullPath(Path.Combine(profileDir, storedPath));
  }

  public string ImportMaskIntoProfile(string profileName, string sourceFilePath) {
    ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
    ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);

    string resolvedSource = ResolveLayerMaskPath(profileName, sourceFilePath);
    if (!File.Exists(resolvedSource)) {
      return sourceFilePath;
    }

    string masksDir = _paths.GetMasksDirectory(profileName);
    Directory.CreateDirectory(masksDir);

    string fullMasksDirWithSep = ProfilePathPolicy.EnsureTrailingSeparator(Path.GetFullPath(masksDir));
    string fullSource = Path.GetFullPath(resolvedSource);

    if (fullSource.StartsWith(fullMasksDirWithSep, StringComparison.OrdinalIgnoreCase)) {
      return Path.Combine(ProfilePathPolicy.MasksFolderName, Path.GetFileName(fullSource));
    }

    string baseName = Path.GetFileNameWithoutExtension(fullSource);
    string ext = Path.GetExtension(fullSource);
    if (string.IsNullOrWhiteSpace(ext)) {
      ext = ".png";
    }

    string candidateFileName = $"{baseName}{ext}";
    string destPath = Path.Combine(masksDir, candidateFileName);

    int suffix = 2;
    while (File.Exists(destPath) && !AreFilesIdenticalSizeAndTime(fullSource, destPath)) {
      candidateFileName = $"{baseName}_{suffix}{ext}";
      destPath = Path.Combine(masksDir, candidateFileName);
      suffix++;
    }

    if (!File.Exists(destPath)) {
      File.Copy(fullSource, destPath, overwrite: true);
    }

    return Path.Combine(ProfilePathPolicy.MasksFolderName, candidateFileName);
  }

  public string? ImportPreviewBackgroundIntoProfile(string profileName, string? sourceFilePath) {
    ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
    string profileDir = _paths.GetProfileDirectory(profileName);
    Directory.CreateDirectory(profileDir);

    if (string.IsNullOrWhiteSpace(sourceFilePath)) {
      DeleteExistingPreviewBackgroundFiles(profileDir, keepFilePath: null);
      return null;
    }

    string resolvedSource = ResolveLayerMaskPath(profileName, sourceFilePath);
    if (!File.Exists(resolvedSource)) {
      return null;
    }

    string ext = Path.GetExtension(resolvedSource);
    if (string.IsNullOrWhiteSpace(ext)) {
      ext = ".png";
    }

    string fileName = $"{ProfilePathPolicy.PreviewBackgroundBaseName}{ext.ToLowerInvariant()}";
    string destPath = Path.GetFullPath(Path.Combine(profileDir, fileName));

    if (!string.Equals(Path.GetFullPath(resolvedSource), destPath, StringComparison.OrdinalIgnoreCase)) {
      File.Copy(resolvedSource, destPath, overwrite: true);
    }

    DeleteExistingPreviewBackgroundFiles(profileDir, keepFilePath: destPath);
    return fileName;
  }

  public void ImportAllLayerMasks(DimmingProfile profile) {
    foreach (MaskRegionLayer layer in profile.Layers) {
      if (!string.IsNullOrWhiteSpace(layer.PngFilePath)) {
        string resolved = ResolveLayerMaskPath(profile.Name, layer.PngFilePath);
        if (File.Exists(resolved)) {
          layer.PngFilePath = ImportMaskIntoProfile(profile.Name, resolved);
        }
      }
    }
  }

  public void CopyAssetsFromProfile(DimmingProfile source, DimmingProfile target) {
    string targetMasksDir = _paths.GetMasksDirectory(target.Name);
    Directory.CreateDirectory(targetMasksDir);

    string srcMasksDir = _paths.GetMasksDirectory(source.Name);
    if (Directory.Exists(srcMasksDir)) {
      foreach (string maskFile in Directory.GetFiles(srcMasksDir)) {
        string destMask = Path.Combine(targetMasksDir, Path.GetFileName(maskFile));
        File.Copy(maskFile, destMask, overwrite: true);
      }
    }

    foreach (MaskRegionLayer layer in target.Layers) {
      if (!string.IsNullOrWhiteSpace(layer.PngFilePath)) {
        string resolvedFromSource = ResolveLayerMaskPath(source.Name, layer.PngFilePath);
        if (File.Exists(resolvedFromSource)) {
          layer.PngFilePath = ImportMaskIntoProfile(target.Name, resolvedFromSource);
        }
      }
    }

    string srcBaked = _paths.GetBakedOverlayPath(source.Name);
    string dstBaked = _paths.GetBakedOverlayPath(target.Name);
    if (File.Exists(srcBaked)) {
      File.Copy(srcBaked, dstBaked, overwrite: true);
    } else {
      target.BakedWidth = 0;
      target.BakedHeight = 0;
    }

    if (!string.IsNullOrWhiteSpace(source.PreviewBackgroundImagePath)) {
      string resolvedBg = ResolveLayerMaskPath(source.Name, source.PreviewBackgroundImagePath);
      target.PreviewBackgroundImagePath = File.Exists(resolvedBg)
          ? ImportPreviewBackgroundIntoProfile(target.Name, resolvedBg)
          : null;
    }
  }

  public void CleanupUnusedMaskFiles(DimmingProfile previousProfile, DimmingProfile savedProfile) {
    string masksDir = Path.GetFullPath(_paths.GetMasksDirectory(savedProfile.Name));
    string masksDirWithSep = ProfilePathPolicy.EnsureTrailingSeparator(masksDir);

    var stillUsedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (MaskRegionLayer layer in savedProfile.Layers) {
      if (string.IsNullOrWhiteSpace(layer.PngFilePath)) {
        continue;
      }

      string resolved = ResolveLayerMaskPath(savedProfile.Name, layer.PngFilePath);
      stillUsedPaths.Add(Path.GetFullPath(resolved));
    }

    foreach (MaskRegionLayer oldLayer in previousProfile.Layers) {
      if (string.IsNullOrWhiteSpace(oldLayer.PngFilePath)) {
        continue;
      }

      string resolvedOld = Path.GetFullPath(ResolveLayerMaskPath(savedProfile.Name, oldLayer.PngFilePath));
      if (!resolvedOld.StartsWith(masksDirWithSep, StringComparison.OrdinalIgnoreCase) ||
          stillUsedPaths.Contains(resolvedOld)) {
        continue;
      }

      try {
        if (File.Exists(resolvedOld)) {
          File.Delete(resolvedOld);
        }
      } catch (Exception ex) {
        Debug.WriteLine($"[ProfileAssetStore] Failed to delete unused mask '{resolvedOld}': {ex.Message}");
      }
    }
  }

  private static void DeleteExistingPreviewBackgroundFiles(string profileDir, string? keepFilePath) {
    if (!Directory.Exists(profileDir)) {
      return;
    }

    foreach (string existing in Directory.GetFiles(profileDir, $"{ProfilePathPolicy.PreviewBackgroundBaseName}.*")) {
      if (keepFilePath is not null &&
          string.Equals(Path.GetFullPath(existing), keepFilePath, StringComparison.OrdinalIgnoreCase)) {
        continue;
      }

      try {
        File.Delete(existing);
      } catch (Exception ex) {
        Debug.WriteLine($"[ProfileAssetStore] Failed to delete old preview background '{existing}': {ex.Message}");
      }
    }
  }

  private static bool AreFilesIdenticalSizeAndTime(string pathA, string pathB) {
    try {
      var infoA = new FileInfo(pathA);
      var infoB = new FileInfo(pathB);
      return infoA.Length == infoB.Length && infoA.LastWriteTimeUtc == infoB.LastWriteTimeUtc;
    } catch {
      return false;
    }
  }
}
