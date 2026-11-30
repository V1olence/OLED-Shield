using System.IO;
using Microsoft.Win32;

namespace OledShield.Infrastructure;

public enum StorageLocationKind {
  AppDataLocal,
  Portable,
  Documents,
  Custom
}

/// <summary>
/// Resolves and persists the root data directory for OLED Shield settings, profiles, and masks.
/// Supports zero-registry Portable auto-detection via {AppBase}\Data\config.json and HKCU registry persistence.
/// </summary>
public sealed class StorageLocationResolver {
  public const string RegistrySubKeyPath = @"Software\OLED Shield";
  public const string RegistryValueName = "DataDirectory";
  public const string PortableFolderName = "Data";

  private readonly string _appBaseDirectory;
  private readonly string _localAppDataDirectory;
  private readonly string _documentsDirectory;
  private readonly Func<string?> _readRegistryPath;
  private readonly Action<string> _writeRegistryPath;

  public StorageLocationResolver()
      : this(
          AppContext.BaseDirectory,
          Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
          Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
          ReadRegistryPathCore,
          WriteRegistryPathCore) {
  }

  internal StorageLocationResolver(
      string appBaseDirectory,
      string localAppDataDirectory,
      string documentsDirectory,
      Func<string?> readRegistryPath,
      Action<string> writeRegistryPath) {
    _appBaseDirectory = Path.GetFullPath(appBaseDirectory);
    _localAppDataDirectory = Path.GetFullPath(localAppDataDirectory);
    _documentsDirectory = Path.GetFullPath(documentsDirectory);
    _readRegistryPath = readRegistryPath ?? throw new ArgumentNullException(nameof(readRegistryPath));
    _writeRegistryPath = writeRegistryPath ?? throw new ArgumentNullException(nameof(writeRegistryPath));
  }

  public string AppDataLocalPath => Path.Combine(_localAppDataDirectory, "OLED Shield");
  public string PortablePath => Path.Combine(_appBaseDirectory, PortableFolderName);
  public string DocumentsPath => Path.Combine(_documentsDirectory, "OLED Shield");

  public static bool HasExistingConfig(string directoryPath) {
    if (string.IsNullOrWhiteSpace(directoryPath)) {
      return false;
    }

    try {
      return File.Exists(Path.Combine(directoryPath, "config.json"));
    } catch {
      return false;
    }
  }

  public static bool IsDirectoryWritable(string directoryPath) {
    if (string.IsNullOrWhiteSpace(directoryPath)) {
      return false;
    }

    try {
      string fullPath = Path.GetFullPath(directoryPath);
      string? probeDir = fullPath;
      while (!string.IsNullOrEmpty(probeDir) && !Directory.Exists(probeDir)) {
        probeDir = Path.GetDirectoryName(probeDir);
      }

      if (string.IsNullOrEmpty(probeDir)) {
        return false;
      }

      string probeFile = Path.Combine(probeDir, $".oled_shield_write_probe_{Guid.NewGuid():N}.tmp");
      using (new FileStream(probeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) {
      }
      return true;
    } catch {
      return false;
    }
  }

  /// <summary>
  /// Resolves a previously configured storage directory.
  /// Checks Portable ({AppBase}\Data\config.json) first, then HKCU registry.
  /// </summary>
  public bool TryResolveConfiguredDirectory(out string? resolvedDirectory) {
    if (HasExistingConfig(PortablePath) && IsDirectoryWritable(PortablePath)) {
      resolvedDirectory = PortablePath;
      return true;
    }

    string? regPath = _readRegistryPath();
    if (!string.IsNullOrWhiteSpace(regPath)) {
      try {
        string normalized = Path.GetFullPath(regPath.Trim());
        if (IsDirectoryWritable(normalized)) {
          resolvedDirectory = normalized;
          return true;
        }
      } catch {
        // Fall through to prompt the user if the stored path is invalid or inaccessible.
      }
    }

    resolvedDirectory = null;
    return false;
  }

  /// <summary>
  /// Creates the chosen directory and persists non-portable selections to HKCU registry.
  /// </summary>
  public string CommitSelection(StorageLocationKind kind, string? customPath = null) {
    string targetPath = kind switch {
      StorageLocationKind.AppDataLocal => AppDataLocalPath,
      StorageLocationKind.Portable => PortablePath,
      StorageLocationKind.Documents => DocumentsPath,
      StorageLocationKind.Custom => NormalizeCustomPath(customPath),
      _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    Directory.CreateDirectory(targetPath);

    if (kind != StorageLocationKind.Portable) {
      _writeRegistryPath(targetPath);
    }

    return targetPath;
  }

  /// <summary>
  /// Copies existing config and profile folders when moving to an empty destination directory,
  /// and deactivates Portable config.json if switching away from Portable mode.
  /// </summary>
  public void MigrateStorageData(string sourceDirectory, string destinationDirectory) {
    if (string.IsNullOrWhiteSpace(sourceDirectory) || string.IsNullOrWhiteSpace(destinationDirectory)) {
      return;
    }

    string fullSource = Path.GetFullPath(sourceDirectory);
    string fullDestination = Path.GetFullPath(destinationDirectory);
    if (string.Equals(fullSource, fullDestination, StringComparison.OrdinalIgnoreCase)) {
      return;
    }

    Directory.CreateDirectory(fullDestination);

    if (!HasExistingConfig(fullDestination) && Directory.Exists(fullSource)) {
      CopyDirectoryRecursive(fullSource, fullDestination);
    }

    if (string.Equals(fullSource, PortablePath, StringComparison.OrdinalIgnoreCase)) {
      string portableConfig = Path.Combine(PortablePath, "config.json");
      if (File.Exists(portableConfig)) {
        string backupConfig = Path.Combine(PortablePath, "config.json.migrated.bak");
        File.Move(portableConfig, backupConfig, overwrite: true);
      }
    }
  }

  private static void CopyDirectoryRecursive(string sourceDir, string destinationDir) {
    Directory.CreateDirectory(destinationDir);

    foreach (string file in Directory.GetFiles(sourceDir)) {
      if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) {
        continue;
      }

      string destFile = Path.Combine(destinationDir, Path.GetFileName(file));
      File.Copy(file, destFile, overwrite: false);
    }

    foreach (string subDir in Directory.GetDirectories(sourceDir)) {
      string destSubDir = Path.Combine(destinationDir, Path.GetFileName(subDir));
      CopyDirectoryRecursive(subDir, destSubDir);
    }
  }

  private static string NormalizeCustomPath(string? customPath) {
    if (string.IsNullOrWhiteSpace(customPath)) {
      throw new InvalidOperationException("Please select or enter a valid folder path.");
    }

    return Path.GetFullPath(customPath.Trim());
  }

  private static string? ReadRegistryPathCore() {
    try {
      using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RegistrySubKeyPath, writable: false);
      return key?.GetValue(RegistryValueName) as string;
    } catch {
      return null;
    }
  }

  private static void WriteRegistryPathCore(string path) {
    using RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistrySubKeyPath, writable: true);
    key.SetValue(RegistryValueName, path, RegistryValueKind.String);
  }
}
