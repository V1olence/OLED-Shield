using OledShield.Models;

namespace OledShield.Abstractions;

/// <summary>
/// Manages isolated per-profile directories under %LocalAppData%\OLED Shield\{profileName}\,
/// each containing <c>profile.json</c>, <c>baked_overlay.png</c>, and <c>Masks\</c>.
/// Never stores or mutates Application Settings during profile operations.
/// </summary>
public interface IProfileRepository {
  event EventHandler<DimmingProfile>? ActiveProfileChanged;
  event EventHandler? ProfilesChanged;

  AppConfig CurrentConfig { get; }

  IReadOnlyList<string> GetProfileNames();
  DimmingProfile GetActive();

  string GetProfileDirectory(string profileName);
  string GetProfileConfigPath(string profileName);
  string GetBakedOverlayPath(string profileName);
  string GetMasksDirectory(string profileName);

  string ImportMaskIntoProfile(string profileName, string sourceFilePath);
  string ResolveLayerMaskPath(string profileName, string storedPath);
  string? ImportPreviewBackgroundIntoProfile(string profileName, string? sourceFilePath);
  void CleanupUnusedMaskFiles(DimmingProfile previousProfile, DimmingProfile savedProfile);

  bool TryValidateProfileName(string? proposedName, out string sanitizedName, out string? errorMessage, string? ignoreCurrentName = null);

  DimmingProfile CreateProfile(string profileName, bool copyFromActive = false);
  DimmingProfile RenameProfile(string currentName, string newName);
  bool DeleteProfile(string profileName);
  bool SetActiveProfile(string profileName);

  void SaveProfile(DimmingProfile profile);
  void SaveAppConfig();

  /// <summary>
  /// True when at least one profile defines <see cref="DimmingProfile.BoundProcessName"/> or
  /// <see cref="DimmingProfile.BoundWindowTitlePattern"/>; allows skipping process/title Win32 queries when false.
  /// </summary>
  bool HasAnyAppProfileBindings { get; }

  /// <summary>
  /// Fast zero-allocation in-memory lookup matching a foreground process/window against
  /// any profile's <see cref="DimmingProfile.BoundProcessName"/> or <see cref="DimmingProfile.BoundWindowTitlePattern"/>.
  /// Returns <c>null</c> immediately when no per-app profile bindings are configured.
  /// </summary>
  string? ResolveProfileForForegroundApp(string processName, string windowTitle);
}
