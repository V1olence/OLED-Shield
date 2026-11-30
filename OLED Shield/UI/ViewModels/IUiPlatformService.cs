using OledShield.Infrastructure;

namespace OledShield.UI.ViewModels;

/// <summary>
/// Abstracts WPF modal dialogs, file pickers, shell folder launches, and application restart
/// so ViewModels remain decoupled from UI framework windows and OS process APIs.
/// </summary>
public interface IUiPlatformService {
  string[]? PickMaskPngFiles(string profileName, string initialDirectory);
  string? PickPreviewBackgroundImage(string? initialDirectory);
  string? ShowStorageLocationDialog(StorageLocationResolver resolver);
  void OpenFolderInExplorer(string directoryPath);
  void RestartApplication();
}
