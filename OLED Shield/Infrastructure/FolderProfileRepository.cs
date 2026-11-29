using System.Diagnostics;
using System.IO;
using System.Text.Json;
using OledShield.Abstractions;
using OledShield.Models;

namespace OledShield.Infrastructure;

/// <summary>
/// Per-folder profile repository managing %LocalAppData%\OLED Shield\{profileName}\:
/// - {profileName}\profile.json       (profile-specific dimming &amp; layer manifest ONLY)
/// - {profileName}\baked_overlay.png  (flattened GPU overlay texture saved as PNG)
/// - {profileName}\Masks\             (all PNG masks belonging to this profile)
/// </summary>
public sealed class FolderProfileRepository : IProfileRepository {
  public const string DefaultProfileName = ProfilePathPolicy.DefaultProfileName;
  public const string ProfileJsonFileName = ProfilePathPolicy.ProfileJsonFileName;
  public const string BakedOverlayFileName = ProfilePathPolicy.BakedOverlayFileName;
  public const string PreviewBackgroundBaseName = ProfilePathPolicy.PreviewBackgroundBaseName;
  public const string MasksFolderName = ProfilePathPolicy.MasksFolderName;

  private readonly IConfigStore _configStore;
  private readonly AppConfig _config;
  private readonly ProfilePathPolicy _paths;
  private readonly ProfileAssetStore _assets;
  private readonly AppProfileRuleIndex _ruleIndex = new();
  private readonly object _sync = new();
  private DimmingProfile _activeProfile;

  public FolderProfileRepository(IConfigStore configStore, AppConfig? loadedConfig = null) {
    _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
    _config = loadedConfig ?? _configStore.Load();
    _paths = new ProfilePathPolicy(_configStore.RootDirectory);
    _assets = new ProfileAssetStore(_paths);

    _activeProfile = EnsureActiveProfileLoaded();
    RebuildAppBindingRulesCore();
  }

  public event EventHandler<DimmingProfile>? ActiveProfileChanged;
  public event EventHandler? ProfilesChanged;

  public AppConfig CurrentConfig => _config;
  public bool HasAnyAppProfileBindings => _ruleIndex.HasAnyBindings;

  public IReadOnlyList<string> GetProfileNames() {
    lock (_sync) {
      return DiscoverProfileNamesCore();
    }
  }

  public DimmingProfile GetActive() {
    lock (_sync) {
      return _activeProfile;
    }
  }

  public string GetProfileDirectory(string profileName) => _paths.GetProfileDirectory(profileName);
  public string GetProfileConfigPath(string profileName) => _paths.GetProfileConfigPath(profileName);
  public string GetBakedOverlayPath(string profileName) => _paths.GetBakedOverlayPath(profileName);
  public string GetMasksDirectory(string profileName) => _paths.GetMasksDirectory(profileName);

  public bool TryValidateProfileName(
      string? proposedName,
      out string sanitizedName,
      out string? errorMessage,
      string? ignoreCurrentName = null) =>
      _paths.TryValidateProfileName(proposedName, out sanitizedName, out errorMessage, ignoreCurrentName);

  public string ImportMaskIntoProfile(string profileName, string sourceFilePath) =>
      _assets.ImportMaskIntoProfile(profileName, sourceFilePath);

  public string ResolveLayerMaskPath(string profileName, string storedPath) =>
      _assets.ResolveLayerMaskPath(profileName, storedPath);

  public string? ImportPreviewBackgroundIntoProfile(string profileName, string? sourceFilePath) =>
      _assets.ImportPreviewBackgroundIntoProfile(profileName, sourceFilePath);

  public void CleanupUnusedMaskFiles(DimmingProfile previousProfile, DimmingProfile savedProfile) =>
      _assets.CleanupUnusedMaskFiles(previousProfile, savedProfile);

  public DimmingProfile CreateProfile(string profileName, bool copyFromActive = false) {
    if (!_paths.TryValidateProfileName(profileName, out string cleanName, out string? error)) {
      throw new InvalidOperationException(error ?? "Invalid profile name.");
    }

    DimmingProfile created;
    lock (_sync) {
      Directory.CreateDirectory(_paths.GetProfileDirectory(cleanName));
      Directory.CreateDirectory(_paths.GetMasksDirectory(cleanName));

      if (copyFromActive) {
        DimmingProfile source = _activeProfile;
        created = source.Clone();
        created.Name = cleanName;
        _assets.CopyAssetsFromProfile(source, created);
      } else {
        created = new DimmingProfile { Name = cleanName };
      }

      SaveProfileCore(created);
      _activeProfile = created;
      _config.ActiveProfileName = cleanName;
      _configStore.Save(_config);
      RebuildAppBindingRulesCore();
    }

    ProfilesChanged?.Invoke(this, EventArgs.Empty);
    ActiveProfileChanged?.Invoke(this, created);
    return created;
  }

  public DimmingProfile RenameProfile(string currentName, string newName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(currentName);
    if (!_paths.TryValidateProfileName(newName, out string cleanNewName, out string? error, ignoreCurrentName: currentName)) {
      throw new InvalidOperationException(error ?? "Invalid profile name.");
    }

    DimmingProfile updated;
    bool wasActive;
    lock (_sync) {
      string oldDir = _paths.GetProfileDirectory(currentName);
      if (!Directory.Exists(oldDir)) {
        throw new DirectoryNotFoundException($"Profile directory not found: '{oldDir}'.");
      }

      string newDir = _paths.GetProfileDirectory(cleanNewName);
      wasActive = string.Equals(_activeProfile.Name, currentName, StringComparison.OrdinalIgnoreCase);

      if (!string.Equals(oldDir, newDir, StringComparison.Ordinal)) {
        if (string.Equals(oldDir, newDir, StringComparison.OrdinalIgnoreCase)) {
          // Case-only rename on Windows NTFS requires an intermediate folder hop.
          string tempHopDir = Path.Combine(_paths.RootDirectory, $".rename_{Guid.NewGuid():N}");
          Directory.Move(oldDir, tempHopDir);
          Directory.Move(tempHopDir, newDir);
        } else {
          Directory.Move(oldDir, newDir);
        }
      }

      updated = LoadProfileFromDiskOrCreate(cleanNewName);
      updated.Name = cleanNewName;
      SaveProfileCore(updated);

      if (wasActive) {
        _activeProfile = updated;
        _config.ActiveProfileName = cleanNewName;
        _configStore.Save(_config);
      }

      RebuildAppBindingRulesCore();
    }

    ProfilesChanged?.Invoke(this, EventArgs.Empty);
    if (wasActive) {
      ActiveProfileChanged?.Invoke(this, updated);
    }
    return updated;
  }

  public bool DeleteProfile(string profileName) {
    if (string.IsNullOrWhiteSpace(profileName)) {
      return false;
    }

    DimmingProfile? switchedActive = null;
    lock (_sync) {
      List<string> allNames = DiscoverProfileNamesCore();
      if (allNames.Count <= 1) {
        return false;
      }

      string? exactMatch = allNames.FirstOrDefault(n =>
          string.Equals(n, profileName.Trim(), StringComparison.OrdinalIgnoreCase));
      if (exactMatch is null) {
        return false;
      }

      string dirToDelete = _paths.GetProfileDirectory(exactMatch);
      bool deletingActive = string.Equals(_activeProfile.Name, exactMatch, StringComparison.OrdinalIgnoreCase);

      if (Directory.Exists(dirToDelete)) {
        Directory.Delete(dirToDelete, recursive: true);
      }

      if (deletingActive) {
        List<string> remaining = DiscoverProfileNamesCore();
        string nextName = remaining.FirstOrDefault() ?? DefaultProfileName;
        switchedActive = LoadProfileFromDiskOrCreate(nextName);
        _activeProfile = switchedActive;
        _config.ActiveProfileName = switchedActive.Name;
        _configStore.Save(_config);
      }

      RebuildAppBindingRulesCore();
    }

    ProfilesChanged?.Invoke(this, EventArgs.Empty);
    if (switchedActive is not null) {
      ActiveProfileChanged?.Invoke(this, switchedActive);
    }
    return true;
  }

  public bool SetActiveProfile(string profileName) {
    if (string.IsNullOrWhiteSpace(profileName)) {
      return false;
    }

    DimmingProfile activated;
    lock (_sync) {
      List<string> allNames = DiscoverProfileNamesCore();
      string? exactMatch = allNames.FirstOrDefault(n =>
          string.Equals(n, profileName.Trim(), StringComparison.OrdinalIgnoreCase));
      if (exactMatch is null) {
        return false;
      }

      if (string.Equals(_activeProfile.Name, exactMatch, StringComparison.OrdinalIgnoreCase) &&
          string.Equals(_config.ActiveProfileName, exactMatch, StringComparison.OrdinalIgnoreCase)) {
        return true;
      }

      activated = LoadProfileFromDiskOrCreate(exactMatch);
      _activeProfile = activated;
      _config.ActiveProfileName = activated.Name;
      _configStore.Save(_config);
    }

    ActiveProfileChanged?.Invoke(this, activated);
    return true;
  }

  public void SaveProfile(DimmingProfile profile) {
    ArgumentNullException.ThrowIfNull(profile);
    lock (_sync) {
      SaveProfileCore(profile);
      if (string.Equals(_activeProfile.Name, profile.Name, StringComparison.OrdinalIgnoreCase)) {
        _activeProfile = profile;
      }
      RebuildAppBindingRulesCore();
    }
  }

  public void SaveAppConfig() {
    lock (_sync) {
      _config.SchemaVersion = 4;
      _configStore.Save(_config);
    }
  }

  public string? ResolveProfileForForegroundApp(string processName, string windowTitle) =>
      _ruleIndex.ResolveProfile(processName, windowTitle);

  private DimmingProfile EnsureActiveProfileLoaded() {
    List<string> names = DiscoverProfileNamesCore();
    if (names.Count == 0) {
      string initialName = _paths.TryValidateProfileName(_config.ActiveProfileName, out string validCfgName, out _)
          ? validCfgName
          : DefaultProfileName;

      var initial = new DimmingProfile { Name = initialName };
      SaveProfileCore(initial);
      _config.ActiveProfileName = initialName;
      _config.SchemaVersion = 4;
      _configStore.Save(_config);
      return initial;
    }

    string match = names.FirstOrDefault(n =>
        string.Equals(n, _config.ActiveProfileName, StringComparison.OrdinalIgnoreCase))
        ?? names[0];

    DimmingProfile loaded = LoadProfileFromDiskOrCreate(match);
    if (!string.Equals(_config.ActiveProfileName, loaded.Name, StringComparison.Ordinal)) {
      _config.ActiveProfileName = loaded.Name;
      _configStore.Save(_config);
    }

    return loaded;
  }

  private List<string> DiscoverProfileNamesCore() {
    if (!Directory.Exists(_paths.RootDirectory)) {
      return [];
    }

    var names = new List<string>();
    foreach (string subDir in Directory.GetDirectories(_paths.RootDirectory)) {
      string folderName = Path.GetFileName(subDir);
      if (_paths.IsIgnoredFolderName(folderName)) {
        continue;
      }

      if (File.Exists(Path.Combine(subDir, ProfileJsonFileName))) {
        names.Add(folderName);
      }
    }

    names.Sort(StringComparer.OrdinalIgnoreCase);
    return names;
  }

  private DimmingProfile LoadProfileFromDiskOrCreate(string profileName) {
    string profileDir = _paths.GetProfileDirectory(profileName);
    string masksDir = _paths.GetMasksDirectory(profileName);
    string jsonPath = _paths.GetProfileConfigPath(profileName);

    Directory.CreateDirectory(profileDir);
    Directory.CreateDirectory(masksDir);

    if (!File.Exists(jsonPath)) {
      var created = new DimmingProfile { Name = profileName };
      SaveProfileCore(created);
      return created;
    }

    try {
      string json = File.ReadAllText(jsonPath);
      DimmingProfile profile = JsonSerializer.Deserialize(json, OledShieldJsonContext.Default.DimmingProfile)
          ?? new DimmingProfile { Name = profileName };

      profile.Name = profileName;
      profile.SanitizeForProfileSave();
      return profile;
    } catch (Exception ex) {
      Debug.WriteLine($"[FolderProfileRepository] Corrupt profile JSON '{jsonPath}': {ex.Message}");
      string backupPath = $"{jsonPath}.corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}.bak";
      try {
        File.Copy(jsonPath, backupPath, overwrite: true);
      } catch (Exception backupEx) {
        Debug.WriteLine($"[FolderProfileRepository] Failed to back up corrupt profile '{jsonPath}': {backupEx.Message}");
      }

      var fallback = new DimmingProfile { Name = profileName };
      SaveProfileCore(fallback);
      return fallback;
    }
  }

  private void SaveProfileCore(DimmingProfile profile) {
    string cleanName = string.IsNullOrWhiteSpace(profile.Name) ? DefaultProfileName : profile.Name.Trim();
    profile.Name = cleanName;
    profile.SanitizeForProfileSave();

    Directory.CreateDirectory(_paths.GetProfileDirectory(cleanName));
    Directory.CreateDirectory(_paths.GetMasksDirectory(cleanName));
    _assets.ImportAllLayerMasks(profile);

    string jsonPath = _paths.GetProfileConfigPath(cleanName);
    string tempPath = $"{jsonPath}.tmp";
    string json = JsonSerializer.Serialize(profile, OledShieldJsonContext.Default.DimmingProfile);
    File.WriteAllText(tempPath, json);
    File.Move(tempPath, jsonPath, overwrite: true);
  }

  private void RebuildAppBindingRulesCore() =>
      _ruleIndex.Rebuild(DiscoverProfileNamesCore(), _activeProfile, _paths.GetProfileConfigPath);
}
