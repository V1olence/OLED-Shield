using System.IO;

namespace OledShield.Infrastructure;

/// <summary>
/// Centralizes profile folder layout, naming constraints, and Windows reserved-name validation.
/// </summary>
internal sealed class ProfilePathPolicy {
  public const string DefaultProfileName = "Default";
  public const string ProfileJsonFileName = "profile.json";
  public const string BakedOverlayFileName = "baked_overlay.png";
  public const string PreviewBackgroundBaseName = "preview_background";
  public const string MasksFolderName = "Masks";

  private static readonly HashSet<string> ReservedFolderNames = new(StringComparer.OrdinalIgnoreCase) {
    "CON", "PRN", "AUX", "NUL",
    "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
    "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    MasksFolderName
  };

  private readonly string _rootDirectory;

  public ProfilePathPolicy(string rootDirectory) {
    ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
    _rootDirectory = rootDirectory;
  }

  public string RootDirectory => _rootDirectory;

  public string GetProfileDirectory(string profileName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
    return Path.Combine(_rootDirectory, profileName.Trim());
  }

  public string GetProfileConfigPath(string profileName) =>
      Path.Combine(GetProfileDirectory(profileName), ProfileJsonFileName);

  public string GetBakedOverlayPath(string profileName) =>
      Path.Combine(GetProfileDirectory(profileName), BakedOverlayFileName);

  public string GetMasksDirectory(string profileName) =>
      Path.Combine(GetProfileDirectory(profileName), MasksFolderName);

  public bool IsIgnoredFolderName(string? folderName) =>
      string.IsNullOrWhiteSpace(folderName) ||
      folderName.StartsWith('.') ||
      ReservedFolderNames.Contains(folderName);

  public bool TryValidateProfileName(
      string? proposedName,
      out string sanitizedName,
      out string? errorMessage,
      string? ignoreCurrentName = null) {
    sanitizedName = (proposedName ?? string.Empty).Trim().TrimEnd('.');
    if (string.IsNullOrWhiteSpace(sanitizedName)) {
      errorMessage = "Please enter a profile name.";
      return false;
    }

    if (sanitizedName.Length > 64) {
      errorMessage = "Profile name must not exceed 64 characters.";
      return false;
    }

    char[] invalidChars = Path.GetInvalidFileNameChars();
    if (sanitizedName.IndexOfAny(invalidChars) >= 0 ||
        sanitizedName.Contains('/') ||
        sanitizedName.Contains('\\') ||
        sanitizedName is "." or "..") {
      errorMessage = "Profile name contains characters that are invalid for a folder name.";
      return false;
    }

    if (ReservedFolderNames.Contains(sanitizedName)) {
      errorMessage = $"The name '{sanitizedName}' is reserved by the system.";
      return false;
    }

    bool isSameAsIgnored = !string.IsNullOrWhiteSpace(ignoreCurrentName) &&
        string.Equals(sanitizedName, ignoreCurrentName.Trim(), StringComparison.OrdinalIgnoreCase);

    if (!isSameAsIgnored && Directory.Exists(GetProfileDirectory(sanitizedName))) {
      errorMessage = $"Profile '{sanitizedName}' already exists.";
      return false;
    }

    errorMessage = null;
    return true;
  }

  public static string EnsureTrailingSeparator(string path) =>
      path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;
}
