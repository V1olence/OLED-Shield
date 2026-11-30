using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using OledShield.Infrastructure;

namespace OledShield.UI;

/// <summary>
/// First-run setup dialog allowing the user to pick where OLED Shield stores config.json, profiles, and masks.
/// </summary>
public partial class StorageLocationWindow : Window {
  private static readonly Brush s_cardBackground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#13171E"));
  private static readonly Brush s_cardSelectedBackground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#122136"));
  private static readonly Brush s_borderSubtle = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#232B38"));
  private static readonly Brush s_borderSelected = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#38BDF8"));

  private readonly StorageLocationResolver _resolver;
  private readonly bool _isPortableWritable;
  private bool _isInitializing = true;

  public StorageLocationWindow(StorageLocationResolver resolver) {
    _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    InitializeComponent();

    AppDataPathText.Text = _resolver.AppDataLocalPath;
    PortablePathText.Text = _resolver.PortablePath;
    DocumentsPathText.Text = _resolver.DocumentsPath;

    if (StorageLocationResolver.HasExistingConfig(_resolver.AppDataLocalPath)) {
      ExistingAppDataBanner.Visibility = Visibility.Visible;
      ExistingDataBadge.Visibility = Visibility.Visible;
    }

    _isPortableWritable = StorageLocationResolver.IsDirectoryWritable(_resolver.PortablePath);
    if (!_isPortableWritable) {
      PortableReadOnlyBadge.Visibility = Visibility.Visible;
      PortableCard.IsEnabled = false;
      PortableCard.Opacity = 0.55;
      PortableCard.Cursor = Cursors.Arrow;
      PortableRadio.IsEnabled = false;
    }

    _isInitializing = false;
    UpdateVisualState();
  }

  public string? SelectedDataDirectory { get; private set; }

  protected override void OnSourceInitialized(EventArgs e) {
    base.OnSourceInitialized(e);
    DarkWindowChrome.Apply(this);
  }

  private StorageLocationKind GetSelectedKind() {
    if (PortableRadio.IsChecked == true) {
      return StorageLocationKind.Portable;
    }
    if (DocumentsRadio.IsChecked == true) {
      return StorageLocationKind.Documents;
    }
    if (CustomRadio.IsChecked == true) {
      return StorageLocationKind.Custom;
    }
    return StorageLocationKind.AppDataLocal;
  }

  private void UpdateVisualState() {
    if (_isInitializing) {
      return;
    }

    StorageLocationKind kind = GetSelectedKind();
    SetCardSelected(AppDataCard, kind == StorageLocationKind.AppDataLocal);
    SetCardSelected(PortableCard, kind == StorageLocationKind.Portable);
    SetCardSelected(DocumentsCard, kind == StorageLocationKind.Documents);
    SetCardSelected(CustomCard, kind == StorageLocationKind.Custom);

    ResolvedPathPreviewText.Text = kind switch {
      StorageLocationKind.AppDataLocal => _resolver.AppDataLocalPath,
      StorageLocationKind.Portable => _resolver.PortablePath,
      StorageLocationKind.Documents => _resolver.DocumentsPath,
      StorageLocationKind.Custom => string.IsNullOrWhiteSpace(CustomPathTextBox.Text)
          ? "(choose a folder)"
          : CustomPathTextBox.Text.Trim(),
      _ => _resolver.AppDataLocalPath
    };

    ErrorBanner.Visibility = Visibility.Collapsed;
  }

  private static void SetCardSelected(Border card, bool selected) {
    card.Background = selected ? s_cardSelectedBackground : s_cardBackground;
    card.BorderBrush = selected ? s_borderSelected : s_borderSubtle;
  }

  private void OptionRadio_Checked(object sender, RoutedEventArgs e) => UpdateVisualState();

  private void AppDataCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
    AppDataRadio.IsChecked = true;
  }

  private void PortableCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
    if (_isPortableWritable) {
      PortableRadio.IsChecked = true;
    }
  }

  private void DocumentsCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
    DocumentsRadio.IsChecked = true;
  }

  private void CustomCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
    CustomRadio.IsChecked = true;
  }

  private void CustomPathTextBox_GotFocus(object sender, RoutedEventArgs e) {
    CustomRadio.IsChecked = true;
  }

  private void CustomPathTextBox_TextChanged(object sender, TextChangedEventArgs e) {
    if (!_isInitializing && CustomRadio.IsChecked != true) {
      CustomRadio.IsChecked = true;
    } else {
      UpdateVisualState();
    }
  }

  private void BrowseButton_Click(object sender, RoutedEventArgs e) {
    CustomRadio.IsChecked = true;

    var dialog = new OpenFolderDialog {
      Title = "Select OLED Shield Data Folder",
      Multiselect = false
    };

    if (!string.IsNullOrWhiteSpace(CustomPathTextBox.Text)) {
      dialog.InitialDirectory = CustomPathTextBox.Text.Trim();
    }

    if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName)) {
      CustomPathTextBox.Text = dialog.FolderName;
    }
  }

  private void ContinueButton_Click(object sender, RoutedEventArgs e) {
    StorageLocationKind kind = GetSelectedKind();
    string? customPath = kind == StorageLocationKind.Custom ? CustomPathTextBox.Text : null;

    string candidatePath = kind switch {
      StorageLocationKind.AppDataLocal => _resolver.AppDataLocalPath,
      StorageLocationKind.Portable => _resolver.PortablePath,
      StorageLocationKind.Documents => _resolver.DocumentsPath,
      StorageLocationKind.Custom => customPath?.Trim() ?? string.Empty,
      _ => _resolver.AppDataLocalPath
    };

    if (string.IsNullOrWhiteSpace(candidatePath)) {
      ShowError("Please select or enter a valid folder path.");
      return;
    }

    if (!StorageLocationResolver.IsDirectoryWritable(candidatePath)) {
      ShowError("The selected folder is not writable or cannot be accessed. Please choose another location.");
      return;
    }

    try {
      SelectedDataDirectory = _resolver.CommitSelection(kind, customPath);
      DialogResult = true;
      Close();
    } catch (Exception ex) {
      ShowError($"Failed to initialize storage folder: {ex.Message}");
    }
  }

  private void ExitButton_Click(object sender, RoutedEventArgs e) {
    DialogResult = false;
    Close();
  }

  private void ShowError(string message) {
    ErrorText.Text = message;
    ErrorBanner.Visibility = Visibility.Visible;
  }
}
