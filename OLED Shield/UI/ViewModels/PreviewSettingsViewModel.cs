using System.Runtime.CompilerServices;
using OledShield.Rendering;

namespace OledShield.UI.ViewModels;

/// <summary>
/// ViewModel for the contextual Preview Settings modal in <see cref="LivePreviewWindow"/>.
/// </summary>
public sealed class PreviewSettingsViewModel : ObservableObject {
  private readonly OverlayEngine _engine;
  private bool _isPreviewSettingsPopupOpen;

  public PreviewSettingsViewModel(OverlayEngine engine) {
    _engine = engine ?? throw new ArgumentNullException(nameof(engine));

    OpenPreviewSettingsPopupCommand = new RelayCommand(() => IsPreviewSettingsPopupOpen = true);
    ClosePreviewSettingsPopupCommand = new RelayCommand(() => IsPreviewSettingsPopupOpen = false);
  }

  public RelayCommand OpenPreviewSettingsPopupCommand { get; }
  public RelayCommand ClosePreviewSettingsPopupCommand { get; }

  public bool IsPreviewSettingsPopupOpen {
    get => _isPreviewSettingsPopupOpen;
    set => SetField(ref _isPreviewSettingsPopupOpen, value);
  }

  public bool ExpandLayerCardsOnPreviewOpen {
    get => _engine.Config.ExpandLayerCardsOnPreviewOpen;
    set => SetConfigBool(
        _engine.Config.ExpandLayerCardsOnPreviewOpen,
        value,
        v => _engine.Config.ExpandLayerCardsOnPreviewOpen = v);
  }

  public bool DeleteUnusedMaskFilesOnLayerRemove {
    get => _engine.Config.DeleteUnusedMaskFilesOnLayerRemove;
    set => SetConfigBool(
        _engine.Config.DeleteUnusedMaskFilesOnLayerRemove,
        value,
        v => _engine.Config.DeleteUnusedMaskFilesOnLayerRemove = v);
  }

  public bool ConstrainMasksToPreviewBounds {
    get => _engine.Config.ConstrainMasksToPreviewBounds;
    set => SetConfigBool(
        _engine.Config.ConstrainMasksToPreviewBounds,
        value,
        v => _engine.Config.ConstrainMasksToPreviewBounds = v);
  }

  public void RefreshAll() {
    OnPropertyChanged(nameof(ExpandLayerCardsOnPreviewOpen));
    OnPropertyChanged(nameof(DeleteUnusedMaskFilesOnLayerRemove));
    OnPropertyChanged(nameof(ConstrainMasksToPreviewBounds));
  }

  private void SetConfigBool(
      bool currentValue,
      bool newValue,
      Action<bool> apply,
      [CallerMemberName] string? propertyName = null) {
    if (currentValue == newValue) {
      return;
    }

    apply(newValue);
    _engine.SaveConfigState();
    OnPropertyChanged(propertyName);
  }
}
