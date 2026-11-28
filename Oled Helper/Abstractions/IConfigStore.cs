using OledHelper.Models;

namespace OledHelper.Abstractions;

/// <summary>
/// Persists global Application Settings to %LocalAppData%\OledHelper\config.json.
/// </summary>
public interface IConfigStore
{
    string RootDirectory { get; }
    string ConfigFilePath { get; }

    AppConfig Load();
    void Save(AppConfig config);
}
