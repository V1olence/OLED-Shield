using OledShield.Models;

namespace OledShield.Abstractions;

/// <summary>
/// Persists global Application Settings to %LocalAppData%\OLED Shield\config.json.
/// </summary>
public interface IConfigStore
{
    string RootDirectory { get; }
    string ConfigFilePath { get; }

    AppConfig Load();
    void Save(AppConfig config);
}
