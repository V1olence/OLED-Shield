using OledHelper.Models;

namespace OledHelper.Abstractions;

/// <summary>
/// Persists application configuration to local JSON storage.
/// </summary>
public interface IConfigStore
{
    string ConfigFilePath { get; }
    string DefaultMasksDirectory { get; }

    AppConfig Load();
    void Save(AppConfig config);
}
