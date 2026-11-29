using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using OledShield.Abstractions;
using OledShield.Models;

namespace OledShield.Infrastructure;

/// <summary>
/// Atomic JSON configuration store backed by %LocalAppData%\OLED Shield\config.json.
/// Stores strictly global Application Settings; per-profile configs live in {RootDirectory}\{ProfileName}\profile.json.
/// </summary>
public sealed class JsonConfigStore : IConfigStore
{
    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _sync = new();

    public JsonConfigStore(string? baseDirectory = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(baseDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OLED Shield")
            : Path.GetFullPath(baseDirectory);

        Directory.CreateDirectory(RootDirectory);
        ConfigFilePath = Path.Combine(RootDirectory, "config.json");
    }
    public string RootDirectory { get; }
    public string ConfigFilePath { get; }

    public AppConfig Load()
    {
        lock (_sync)
        {
            if (!File.Exists(ConfigFilePath))
            {
                var initial = new AppConfig();
                SaveCore(initial);
                return initial;
            }

            try
            {
                string json = File.ReadAllText(ConfigFilePath);
                AppConfig config = JsonSerializer.Deserialize(json, OledShieldJsonContext.Default.AppConfig) ?? new AppConfig();
                if (string.IsNullOrWhiteSpace(config.ActiveProfileName))
                {
                    config.ActiveProfileName = "Default";
                }
                return config;
            }
            catch
            {
                // Preserve corrupted file for diagnostics and recover cleanly with defaults.
                string backupPath = $"{ConfigFilePath}.corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}.bak";
                try { File.Copy(ConfigFilePath, backupPath, overwrite: true); } catch { /* Best effort */ }

                var fallback = new AppConfig();
                SaveCore(fallback);
                return fallback;
            }
        }
    }

    public void Save(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_sync)
        {
            SaveCore(config);
        }
    }

    private void SaveCore(AppConfig config)
    {
        Directory.CreateDirectory(RootDirectory);

        string tempPath = $"{ConfigFilePath}.tmp";
        string json = JsonSerializer.Serialize(config, OledShieldJsonContext.Default.AppConfig);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, ConfigFilePath, overwrite: true);
    }
}
