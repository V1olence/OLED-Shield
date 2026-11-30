using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using OledShield.Infrastructure;

namespace OledShield.UI.ViewModels;

/// <summary>
/// Default WPF/Windows implementation of <see cref="IUiPlatformService"/>.
/// </summary>
internal sealed class WpfUiPlatformService : IUiPlatformService {
  public string[]? PickMaskPngFiles(string profileName, string initialDirectory) {
    Directory.CreateDirectory(initialDirectory);

    var dialog = new OpenFileDialog {
      Title = $"Select PNG Mask for Profile '{profileName}'",
      Filter = "PNG Mask Images (*.png)|*.png",
      Multiselect = true,
      CheckFileExists = true,
      InitialDirectory = initialDirectory
    };

    return dialog.ShowDialog() == true ? dialog.FileNames : null;
  }

  public string? PickPreviewBackgroundImage(string? initialDirectory) {
    var dialog = new OpenFileDialog {
      Title = "Select Custom Preview Background Image (e.g., In-Game HUD Screenshot)",
      Filter = "Image Files (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp|All Files (*.*)|*.*",
      CheckFileExists = true
    };

    if (!string.IsNullOrEmpty(initialDirectory) && Directory.Exists(initialDirectory)) {
      dialog.InitialDirectory = initialDirectory;
    }

    return dialog.ShowDialog() == true ? dialog.FileName : null;
  }

  public string? ShowStorageLocationDialog(StorageLocationResolver resolver) {
    var setupWindow = new StorageLocationWindow(resolver) {
      Owner = Application.Current?.Windows.OfType<SettingsWindow>().FirstOrDefault()
    };

    if (setupWindow.ShowDialog() != true || string.IsNullOrWhiteSpace(setupWindow.SelectedDataDirectory)) {
      return null;
    }

    return setupWindow.SelectedDataDirectory;
  }

  public void OpenFolderInExplorer(string directoryPath) {
    Directory.CreateDirectory(directoryPath);
    Process.Start(new ProcessStartInfo {
      FileName = directoryPath,
      UseShellExecute = true
    });
  }

  public void RestartApplication() {
    string? exePath = Environment.ProcessPath;
    if (!string.IsNullOrWhiteSpace(exePath)) {
      Process.Start(new ProcessStartInfo {
        FileName = exePath,
        Arguments = "--settings --restart",
        UseShellExecute = true
      });
    }

    Application.Current?.Shutdown(0);
  }
}
