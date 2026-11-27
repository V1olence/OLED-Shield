using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using OledHelper.Abstractions;
using OledHelper.Models;

namespace OledHelper.Infrastructure;

/// <summary>
/// Atomic JSON configuration store backed by %LocalAppData%\OledHelper\config.json.
/// </summary>
public sealed class JsonConfigStore : IConfigStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _sync = new();

    public JsonConfigStore(string? baseDirectory = null)
    {
        string root = string.IsNullOrWhiteSpace(baseDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OledHelper")
            : baseDirectory;

        Directory.CreateDirectory(root);
        DefaultMasksDirectory = Path.Combine(root, "Masks");
        Directory.CreateDirectory(DefaultMasksDirectory);
        ConfigFilePath = Path.Combine(root, "config.json");
    }

    public string ConfigFilePath { get; }
    public string DefaultMasksDirectory { get; }

    public AppConfig Load()
    {
        lock (_sync)
        {
            if (!File.Exists(ConfigFilePath))
            {
                var initial = new AppConfig();
                initial.GetOrCreateActiveProfile();
                SaveCore(initial);
                return initial;
            }

            try
            {
                string json = File.ReadAllText(ConfigFilePath);
                AppConfig config = JsonSerializer.Deserialize<AppConfig>(json, SerializerOptions) ?? new AppConfig();
                config.GetOrCreateActiveProfile();
                return config;
            }
            catch
            {
                // Preserve corrupted file for diagnostics and recover cleanly with defaults.
                string backupPath = $"{ConfigFilePath}.corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}.bak";
                try { File.Copy(ConfigFilePath, backupPath, overwrite: true); } catch { /* Best effort */ }

                var fallback = new AppConfig();
                fallback.GetOrCreateActiveProfile();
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
        string? directory = Path.GetDirectoryName(ConfigFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{ConfigFilePath}.tmp";
        string json = JsonSerializer.Serialize(config, SerializerOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, ConfigFilePath, overwrite: true);
    }
}
