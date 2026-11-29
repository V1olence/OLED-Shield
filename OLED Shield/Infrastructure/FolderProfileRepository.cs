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
public sealed class FolderProfileRepository : IProfileRepository
{
    public const string DefaultProfileName = "Default";
    public const string ProfileJsonFileName = "profile.json";
    public const string BakedOverlayFileName = "baked_overlay.png";
    public const string PreviewBackgroundBaseName = "preview_background";
    public const string MasksFolderName = "Masks";

    private static readonly HashSet<string> ReservedFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        MasksFolderName
    };

    private readonly record struct AppProfileBindingRule(
        string ProfileName,
        string? BoundProcessName,
        string? BoundWindowTitlePattern);

    private readonly IConfigStore _configStore;
    private readonly AppConfig _config;
    private readonly object _sync = new();
    private DimmingProfile _activeProfile;
    private volatile AppProfileBindingRule[] _appBindingRules = [];

    public FolderProfileRepository(IConfigStore configStore, AppConfig? loadedConfig = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _config = loadedConfig ?? _configStore.Load();

        MigrateLegacyConfigIfNeeded();
        _activeProfile = EnsureActiveProfileLoaded();
        RebuildAppBindingRulesCore();
    }

    public event EventHandler<DimmingProfile>? ActiveProfileChanged;
    public event EventHandler? ProfilesChanged;

    public AppConfig CurrentConfig => _config;
    public bool HasAnyAppProfileBindings => _appBindingRules.Length > 0;

    public IReadOnlyList<string> GetProfileNames()
    {
        lock (_sync)
        {
            return DiscoverProfileNamesCore();
        }
    }

    public DimmingProfile GetActive()
    {
        lock (_sync)
        {
            return _activeProfile;
        }
    }

    public string GetProfileDirectory(string profileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        return Path.Combine(_configStore.RootDirectory, profileName.Trim());
    }

    public string GetProfileConfigPath(string profileName) =>
        Path.Combine(GetProfileDirectory(profileName), ProfileJsonFileName);

    public string GetBakedOverlayPath(string profileName) =>
        Path.Combine(GetProfileDirectory(profileName), BakedOverlayFileName);

    public string GetMasksDirectory(string profileName) =>
        Path.Combine(GetProfileDirectory(profileName), MasksFolderName);

    public bool TryValidateProfileName(
        string? proposedName,
        out string sanitizedName,
        out string? errorMessage,
        string? ignoreCurrentName = null)
    {
        sanitizedName = (proposedName ?? string.Empty).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(sanitizedName))
        {
            errorMessage = "Please enter a profile name.";
            return false;
        }

        if (sanitizedName.Length > 64)
        {
            errorMessage = "Profile name must not exceed 64 characters.";
            return false;
        }

        char[] invalidChars = Path.GetInvalidFileNameChars();
        if (sanitizedName.IndexOfAny(invalidChars) >= 0 ||
            sanitizedName.Contains('/') ||
            sanitizedName.Contains('\\') ||
            sanitizedName is "." or "..")
        {
            errorMessage = "Profile name contains characters that are invalid for a folder name.";
            return false;
        }

        if (ReservedFolderNames.Contains(sanitizedName))
        {
            errorMessage = $"The name '{sanitizedName}' is reserved by the system.";
            return false;
        }

        bool isSameAsIgnored = !string.IsNullOrWhiteSpace(ignoreCurrentName) &&
            string.Equals(sanitizedName, ignoreCurrentName.Trim(), StringComparison.OrdinalIgnoreCase);

        if (!isSameAsIgnored)
        {
            string targetDir = GetProfileDirectory(sanitizedName);
            if (Directory.Exists(targetDir))
            {
                errorMessage = $"Profile '{sanitizedName}' already exists.";
                return false;
            }
        }

        errorMessage = null;
        return true;
    }

    public string ImportMaskIntoProfile(string profileName, string sourceFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);

        string resolvedSource = ResolveLayerMaskPath(profileName, sourceFilePath);
        if (!File.Exists(resolvedSource))
        {
            return sourceFilePath;
        }

        string masksDir = GetMasksDirectory(profileName);
        Directory.CreateDirectory(masksDir);

        string fullMasksDirWithSep = EnsureTrailingSeparator(Path.GetFullPath(masksDir));
        string fullSource = Path.GetFullPath(resolvedSource);

        // Already inside this profile's Masks\ directory -> store relative path Masks\{fileName}
        if (fullSource.StartsWith(fullMasksDirWithSep, StringComparison.OrdinalIgnoreCase))
        {
            string relInsideMasks = Path.GetFileName(fullSource);
            return Path.Combine(MasksFolderName, relInsideMasks);
        }

        string baseName = Path.GetFileNameWithoutExtension(fullSource);
        string ext = Path.GetExtension(fullSource);
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = ".png";
        }

        string candidateFileName = $"{baseName}{ext}";
        string destPath = Path.Combine(masksDir, candidateFileName);

        int suffix = 2;
        while (File.Exists(destPath) && !AreFilesIdenticalSizeAndTime(fullSource, destPath))
        {
            candidateFileName = $"{baseName}_{suffix}{ext}";
            destPath = Path.Combine(masksDir, candidateFileName);
            suffix++;
        }

        if (!File.Exists(destPath))
        {
            File.Copy(fullSource, destPath, overwrite: true);
        }

        return Path.Combine(MasksFolderName, candidateFileName);
    }

    public string ResolveLayerMaskPath(string profileName, string storedPath)
    {
        if (string.IsNullOrWhiteSpace(storedPath))
        {
            return string.Empty;
        }

        if (Path.IsPathRooted(storedPath))
        {
            return Path.GetFullPath(storedPath);
        }

        string profileDir = GetProfileDirectory(profileName);
        return Path.GetFullPath(Path.Combine(profileDir, storedPath));
    }

    public string? ImportPreviewBackgroundIntoProfile(string profileName, string? sourceFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        string profileDir = GetProfileDirectory(profileName);
        Directory.CreateDirectory(profileDir);

        if (string.IsNullOrWhiteSpace(sourceFilePath))
        {
            DeleteExistingPreviewBackgroundFiles(profileDir, keepFilePath: null);
            return null;
        }

        string resolvedSource = ResolveLayerMaskPath(profileName, sourceFilePath);
        if (!File.Exists(resolvedSource))
        {
            return null;
        }

        string ext = Path.GetExtension(resolvedSource);
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = ".png";
        }

        string fileName = $"{PreviewBackgroundBaseName}{ext.ToLowerInvariant()}";
        string destPath = Path.GetFullPath(Path.Combine(profileDir, fileName));

        if (!string.Equals(Path.GetFullPath(resolvedSource), destPath, StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(resolvedSource, destPath, overwrite: true);
        }

        DeleteExistingPreviewBackgroundFiles(profileDir, keepFilePath: destPath);
        return fileName;
    }

    private static void DeleteExistingPreviewBackgroundFiles(string profileDir, string? keepFilePath)
    {
        if (!Directory.Exists(profileDir)) return;
        foreach (string existing in Directory.GetFiles(profileDir, $"{PreviewBackgroundBaseName}.*"))
        {
            if (keepFilePath is not null &&
                string.Equals(Path.GetFullPath(existing), keepFilePath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            try { File.Delete(existing); } catch { /* Best effort */ }
        }
    }

    public DimmingProfile CreateProfile(string profileName, bool copyFromActive = false)
    {
        if (!TryValidateProfileName(profileName, out string cleanName, out string? error))
        {
            throw new InvalidOperationException(error ?? "Invalid profile name.");
        }

        DimmingProfile created;
        lock (_sync)
        {
            string targetDir = GetProfileDirectory(cleanName);
            string targetMasksDir = GetMasksDirectory(cleanName);
            Directory.CreateDirectory(targetDir);
            Directory.CreateDirectory(targetMasksDir);

            if (copyFromActive)
            {
                DimmingProfile source = _activeProfile;
                created = source.Clone();
                created.Name = cleanName;

                // Copy all masks from active profile's Masks\ folder and import any external layer paths
                string srcMasksDir = GetMasksDirectory(source.Name);
                if (Directory.Exists(srcMasksDir))
                {
                    foreach (string maskFile in Directory.GetFiles(srcMasksDir))
                    {
                        string destMask = Path.Combine(targetMasksDir, Path.GetFileName(maskFile));
                        File.Copy(maskFile, destMask, overwrite: true);
                    }
                }

                foreach (MaskRegionLayer layer in created.Layers)
                {
                    if (!string.IsNullOrWhiteSpace(layer.PngFilePath))
                    {
                        string resolvedFromSource = ResolveLayerMaskPath(source.Name, layer.PngFilePath);
                        if (File.Exists(resolvedFromSource))
                        {
                            layer.PngFilePath = ImportMaskIntoProfile(cleanName, resolvedFromSource);
                        }
                    }
                }

                // Copy baked_overlay.png if present so switching to the duplicated profile is instantaneous
                string srcBaked = GetBakedOverlayPath(source.Name);
                string dstBaked = GetBakedOverlayPath(cleanName);
                if (File.Exists(srcBaked))
                {
                    File.Copy(srcBaked, dstBaked, overwrite: true);
                }
                else
                {
                    created.BakedWidth = 0;
                    created.BakedHeight = 0;
                }

                // Copy profile-specific preview background image if present
                if (!string.IsNullOrWhiteSpace(source.PreviewBackgroundImagePath))
                {
                    string resolvedBg = ResolveLayerMaskPath(source.Name, source.PreviewBackgroundImagePath);
                    created.PreviewBackgroundImagePath = File.Exists(resolvedBg)
                        ? ImportPreviewBackgroundIntoProfile(cleanName, resolvedBg)
                        : null;
                }
            }
            else
            {
                created = new DimmingProfile
                {
                    Name = cleanName
                };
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

    public DimmingProfile RenameProfile(string currentName, string newName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentName);
        if (!TryValidateProfileName(newName, out string cleanNewName, out string? error, ignoreCurrentName: currentName))
        {
            throw new InvalidOperationException(error ?? "Invalid profile name.");
        }

        DimmingProfile updated;
        bool wasActive;
        lock (_sync)
        {
            string oldDir = GetProfileDirectory(currentName);
            if (!Directory.Exists(oldDir))
            {
                throw new DirectoryNotFoundException($"Profile directory not found: '{oldDir}'.");
            }

            string newDir = GetProfileDirectory(cleanNewName);
            wasActive = string.Equals(_activeProfile.Name, currentName, StringComparison.OrdinalIgnoreCase);

            if (!string.Equals(oldDir, newDir, StringComparison.Ordinal))
            {
                if (string.Equals(oldDir, newDir, StringComparison.OrdinalIgnoreCase))
                {
                    // Case-only rename on Windows NTFS requires an intermediate folder hop
                    string tempHopDir = Path.Combine(_configStore.RootDirectory, $".rename_{Guid.NewGuid():N}");
                    Directory.Move(oldDir, tempHopDir);
                    Directory.Move(tempHopDir, newDir);
                }
                else
                {
                    Directory.Move(oldDir, newDir);
                }
            }

            updated = LoadProfileFromDiskOrCreate(cleanNewName);
            updated.Name = cleanNewName;
            SaveProfileCore(updated);

            if (wasActive)
            {
                _activeProfile = updated;
                _config.ActiveProfileName = cleanNewName;
                _configStore.Save(_config);
            }

            RebuildAppBindingRulesCore();
        }

        ProfilesChanged?.Invoke(this, EventArgs.Empty);
        if (wasActive)
        {
            ActiveProfileChanged?.Invoke(this, updated);
        }
        return updated;
    }

    public bool DeleteProfile(string profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName))
        {
            return false;
        }

        DimmingProfile? switchedActive = null;
        lock (_sync)
        {
            List<string> allNames = DiscoverProfileNamesCore();
            if (allNames.Count <= 1)
            {
                return false;
            }

            string? exactMatch = allNames.FirstOrDefault(n =>
                string.Equals(n, profileName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (exactMatch is null)
            {
                return false;
            }

            string dirToDelete = GetProfileDirectory(exactMatch);
            bool deletingActive = string.Equals(_activeProfile.Name, exactMatch, StringComparison.OrdinalIgnoreCase);

            if (Directory.Exists(dirToDelete))
            {
                Directory.Delete(dirToDelete, recursive: true);
            }

            if (deletingActive)
            {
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
        if (switchedActive is not null)
        {
            ActiveProfileChanged?.Invoke(this, switchedActive);
        }
        return true;
    }

    public bool SetActiveProfile(string profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName))
        {
            return false;
        }

        DimmingProfile activated;
        lock (_sync)
        {
            List<string> allNames = DiscoverProfileNamesCore();
            string? exactMatch = allNames.FirstOrDefault(n =>
                string.Equals(n, profileName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (exactMatch is null)
            {
                return false;
            }

            if (string.Equals(_activeProfile.Name, exactMatch, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_config.ActiveProfileName, exactMatch, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            activated = LoadProfileFromDiskOrCreate(exactMatch);
            _activeProfile = activated;

            // Update ONLY ActiveProfileName in Application Settings — never monitor, hotkey, or tray settings!
            _config.ActiveProfileName = activated.Name;
            _configStore.Save(_config);
        }

        ActiveProfileChanged?.Invoke(this, activated);
        return true;
    }

    public void SaveProfile(DimmingProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        lock (_sync)
        {
            SaveProfileCore(profile);
            if (string.Equals(_activeProfile.Name, profile.Name, StringComparison.OrdinalIgnoreCase))
            {
                _activeProfile = profile;
            }
            RebuildAppBindingRulesCore();
        }
    }

    public void SaveAppConfig()
    {
        lock (_sync)
        {
            _config.SchemaVersion = 4;
            _config.Profiles = null;
            _config.ActiveProfileId = null;
            _config.PreviewBackgroundImagePath = null;
            _configStore.Save(_config);
        }
    }

    public string? ResolveProfileForForegroundApp(string processName, string windowTitle)
    {
        AppProfileBindingRule[] rules = _appBindingRules;
        if (rules.Length == 0)
        {
            return null;
        }

        for (int i = 0; i < rules.Length; i++)
        {
            ref readonly AppProfileBindingRule rule = ref rules[i];
            bool procMatched = true;
            if (!string.IsNullOrEmpty(rule.BoundProcessName))
            {
                if (string.IsNullOrEmpty(processName))
                {
                    continue;
                }

                ReadOnlySpan<char> expectedProc = rule.BoundProcessName.AsSpan();
                if (expectedProc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    expectedProc = expectedProc[..^4];
                }

                procMatched = expectedProc.Equals(processName.AsSpan(), StringComparison.OrdinalIgnoreCase);
            }

            if (!procMatched)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(rule.BoundWindowTitlePattern))
            {
                if (string.IsNullOrEmpty(windowTitle) ||
                    !windowTitle.Contains(rule.BoundWindowTitlePattern, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            return rule.ProfileName;
        }

        return null;
    }

    private void MigrateLegacyConfigIfNeeded()
    {
        if (_config.Profiles is not { Count: > 0 } legacyProfiles)
        {
            if (_config.SchemaVersion < 4)
            {
                _config.SchemaVersion = 4;
                _config.Profiles = null;
                _config.ActiveProfileId = null;
                _config.PreviewBackgroundImagePath = null;
                _configStore.Save(_config);
            }
            return;
        }

        DimmingProfile? legacyActive = legacyProfiles.FirstOrDefault(p => p.Id == _config.ActiveProfileId)
            ?? legacyProfiles[0];

        // Migrate TargetMonitorDeviceName to Application Settings if not yet set
        if (string.IsNullOrWhiteSpace(_config.TargetMonitorDeviceName) &&
            !string.IsNullOrWhiteSpace(legacyActive.TargetMonitorDeviceName))
        {
            _config.TargetMonitorDeviceName = legacyActive.TargetMonitorDeviceName;
        }

        string migratedActiveName = DefaultProfileName;
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (DimmingProfile legacy in legacyProfiles)
        {
            bool isLegacyActive = ReferenceEquals(legacy, legacyActive);
            string rawName = string.IsNullOrWhiteSpace(legacy.Name) ||
                             string.Equals(legacy.Name.Trim(), "Default Profile", StringComparison.OrdinalIgnoreCase)
                ? DefaultProfileName
                : SanitizeFolderNameFallback(legacy.Name);

            string uniqueName = rawName;
            int suffix = 2;
            while (!usedNames.Add(uniqueName))
            {
                uniqueName = $"{rawName}_{suffix++}";
            }

            legacy.Name = uniqueName;
            if (isLegacyActive && string.IsNullOrWhiteSpace(legacy.PreviewBackgroundImagePath) &&
                !string.IsNullOrWhiteSpace(_config.PreviewBackgroundImagePath))
            {
                legacy.PreviewBackgroundImagePath = _config.PreviewBackgroundImagePath;
            }

            legacy.SanitizeForProfileSave();
            Directory.CreateDirectory(GetProfileDirectory(uniqueName));
            Directory.CreateDirectory(GetMasksDirectory(uniqueName));

            foreach (MaskRegionLayer layer in legacy.Layers)
            {
                if (!string.IsNullOrWhiteSpace(layer.PngFilePath) && File.Exists(layer.PngFilePath))
                {
                    layer.PngFilePath = ImportMaskIntoProfile(uniqueName, layer.PngFilePath);
                }
            }

            SaveProfileCore(legacy);
            if (isLegacyActive)
            {
                migratedActiveName = uniqueName;
            }
        }

        _config.ActiveProfileName = migratedActiveName;
        _config.SchemaVersion = 4;
        _config.Profiles = null;
        _config.ActiveProfileId = null;
        _config.PreviewBackgroundImagePath = null;
        _configStore.Save(_config);
    }

    private DimmingProfile EnsureActiveProfileLoaded()
    {
        List<string> names = DiscoverProfileNamesCore();
        if (names.Count == 0)
        {
            string initialName = TryValidateProfileName(_config.ActiveProfileName, out string validCfgName, out _)
                ? validCfgName
                : DefaultProfileName;

            var initial = new DimmingProfile { Name = initialName };
            SaveProfileCore(initial);
            _config.ActiveProfileName = initialName;
            _config.SchemaVersion = 4;
            _configStore.Save(_config);
            return initial;
        }

        string? match = names.FirstOrDefault(n =>
            string.Equals(n, _config.ActiveProfileName, StringComparison.OrdinalIgnoreCase))
            ?? names[0];

        DimmingProfile loaded = LoadProfileFromDiskOrCreate(match);
        if (!string.Equals(_config.ActiveProfileName, loaded.Name, StringComparison.Ordinal))
        {
            _config.ActiveProfileName = loaded.Name;
            _configStore.Save(_config);
        }

        return loaded;
    }

    private List<string> DiscoverProfileNamesCore()
    {
        if (!Directory.Exists(_configStore.RootDirectory))
        {
            return [];
        }

        var names = new List<string>();
        foreach (string subDir in Directory.GetDirectories(_configStore.RootDirectory))
        {
            string folderName = Path.GetFileName(subDir);
            if (string.IsNullOrWhiteSpace(folderName) ||
                folderName.StartsWith('.') ||
                ReservedFolderNames.Contains(folderName))
            {
                continue;
            }

            string profileJsonPath = Path.Combine(subDir, ProfileJsonFileName);
            if (File.Exists(profileJsonPath))
            {
                names.Add(folderName);
            }
        }

        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    private DimmingProfile LoadProfileFromDiskOrCreate(string profileName)
    {
        string profileDir = GetProfileDirectory(profileName);
        string masksDir = GetMasksDirectory(profileName);
        string jsonPath = GetProfileConfigPath(profileName);

        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(masksDir);

        if (!File.Exists(jsonPath))
        {
            var created = new DimmingProfile { Name = profileName };
            SaveProfileCore(created);
            return created;
        }

        try
        {
            string json = File.ReadAllText(jsonPath);
            DimmingProfile profile = JsonSerializer.Deserialize(json, OledShieldJsonContext.Default.DimmingProfile)
                ?? new DimmingProfile { Name = profileName };

            profile.Name = profileName;
            profile.SanitizeForProfileSave();
            return profile;
        }
        catch
        {
            string backupPath = $"{jsonPath}.corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}.bak";
            try { File.Copy(jsonPath, backupPath, overwrite: true); } catch { /* Best effort */ }

            var fallback = new DimmingProfile { Name = profileName };
            SaveProfileCore(fallback);
            return fallback;
        }
    }

    private void SaveProfileCore(DimmingProfile profile)
    {
        string cleanName = string.IsNullOrWhiteSpace(profile.Name) ? DefaultProfileName : profile.Name.Trim();
        profile.Name = cleanName;
        profile.SanitizeForProfileSave();

        string profileDir = GetProfileDirectory(cleanName);
        string masksDir = GetMasksDirectory(cleanName);
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(masksDir);

        foreach (MaskRegionLayer layer in profile.Layers)
        {
            if (!string.IsNullOrWhiteSpace(layer.PngFilePath))
            {
                string resolved = ResolveLayerMaskPath(cleanName, layer.PngFilePath);
                if (File.Exists(resolved))
                {
                    layer.PngFilePath = ImportMaskIntoProfile(cleanName, resolved);
                }
            }
        }

        string jsonPath = GetProfileConfigPath(cleanName);
        string tempPath = $"{jsonPath}.tmp";
        string json = JsonSerializer.Serialize(profile, OledShieldJsonContext.Default.DimmingProfile);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, jsonPath, overwrite: true);
    }

    private void RebuildAppBindingRulesCore()
    {
        List<string> names = DiscoverProfileNamesCore();
        List<AppProfileBindingRule>? rules = null;

        for (int i = 0; i < names.Count; i++)
        {
            string name = names[i];
            if (string.Equals(_activeProfile?.Name, name, StringComparison.OrdinalIgnoreCase) && _activeProfile is not null)
            {
                string? proc = _activeProfile.BoundProcessName?.Trim();
                string? title = _activeProfile.BoundWindowTitlePattern?.Trim();
                if (!string.IsNullOrEmpty(proc) || !string.IsNullOrEmpty(title))
                {
                    rules ??= [];
                    rules.Add(new AppProfileBindingRule(_activeProfile.Name, proc, title));
                }
                continue;
            }

            string jsonPath = GetProfileConfigPath(name);
            if (!File.Exists(jsonPath))
            {
                continue;
            }

            try
            {
                string raw = File.ReadAllText(jsonPath);
                // Fast substring guard avoids deserializing profiles that have no per-app binding fields.
                if (!raw.Contains("bound", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                DimmingProfile? parsed = JsonSerializer.Deserialize(raw, OledShieldJsonContext.Default.DimmingProfile);
                if (parsed is null)
                {
                    continue;
                }

                string? proc = parsed.BoundProcessName?.Trim();
                string? title = parsed.BoundWindowTitlePattern?.Trim();
                if (!string.IsNullOrEmpty(proc) || !string.IsNullOrEmpty(title))
                {
                    rules ??= [];
                    rules.Add(new AppProfileBindingRule(name, proc, title));
                }
            }
            catch
            {
                // Ignore malformed non-active profile during rule scan
            }
        }

        _appBindingRules = rules is { Count: > 0 } ? rules.ToArray() : [];
    }

    private static string SanitizeFolderNameFallback(string raw)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string cleaned = new string(raw.Trim().Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(cleaned) || ReservedFolderNames.Contains(cleaned))
        {
            return "Profile";
        }
        return cleaned.Length > 64 ? cleaned[..64].Trim() : cleaned;
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static bool AreFilesIdenticalSizeAndTime(string pathA, string pathB)
    {
        try
        {
            var infoA = new FileInfo(pathA);
            var infoB = new FileInfo(pathB);
            return infoA.Length == infoB.Length && infoA.LastWriteTimeUtc == infoB.LastWriteTimeUtc;
        }
        catch
        {
            return false;
        }
    }
}
