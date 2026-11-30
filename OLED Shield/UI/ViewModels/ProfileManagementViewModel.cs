using System.Collections.ObjectModel;
using OledShield.Abstractions;
using OledShield.Infrastructure;
using OledShield.Models;

namespace OledShield.UI.ViewModels;

public enum ProfilePopupMode {
  Create,
  Rename,
  Delete
}

/// <summary>
/// ViewModel managing profile selection, active profile metadata, folder opening, and Create/Rename/Delete modal state.
/// </summary>
public sealed class ProfileManagementViewModel : ObservableObject {
  private readonly IProfileRepository _repository;
  private readonly IUiPlatformService _platform;
  private readonly Func<bool> _isEditMode;
  private readonly Action<string?> _reportFeedback;

  private string _selectedProfileName = FolderProfileRepository.DefaultProfileName;
  private bool _isProfilePopupOpen;
  private ProfilePopupMode _profilePopupMode;
  private string _proposedProfileName = string.Empty;
  private bool _copyLayersFromCurrentProfile;
  private string? _profilePopupError;
  private bool _suppressCallback;

  public ProfileManagementViewModel(
      IProfileRepository repository,
      IUiPlatformService platform,
      Func<bool> isEditMode,
      Action<string?> reportFeedback) {
    _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    _platform = platform ?? throw new ArgumentNullException(nameof(platform));
    _isEditMode = isEditMode ?? throw new ArgumentNullException(nameof(isEditMode));
    _reportFeedback = reportFeedback ?? throw new ArgumentNullException(nameof(reportFeedback));

    OpenCreateProfilePopupCommand = new RelayCommand(OpenCreateProfilePopup, () => CanSwitchOrManageProfiles);
    OpenRenameProfilePopupCommand = new RelayCommand(OpenRenameProfilePopup, () => CanSwitchOrManageProfiles);
    OpenDeleteProfilePopupCommand = new RelayCommand(OpenDeleteProfilePopup, () => CanDeleteActiveProfile);
    ConfirmProfilePopupCommand = new RelayCommand(ConfirmProfilePopup);
    CloseProfilePopupCommand = new RelayCommand(() => IsProfilePopupOpen = false);
    OpenProfileFolderCommand = new RelayCommand(OpenActiveProfileFolder);
  }

  public ObservableCollection<string> AvailableProfiles { get; } = [];

  public RelayCommand OpenCreateProfilePopupCommand { get; }
  public RelayCommand OpenRenameProfilePopupCommand { get; }
  public RelayCommand OpenDeleteProfilePopupCommand { get; }
  public RelayCommand ConfirmProfilePopupCommand { get; }
  public RelayCommand CloseProfilePopupCommand { get; }
  public RelayCommand OpenProfileFolderCommand { get; }

  public string ActiveProfileName => _repository.GetActive().Name;

  public string SelectedProfileName {
    get => _selectedProfileName;
    set {
      if (string.IsNullOrWhiteSpace(value)) {
        return;
      }

      if (!SetField(ref _selectedProfileName, value) || _suppressCallback) {
        return;
      }

      if (_isEditMode() || !_repository.SetActiveProfile(value)) {
        _selectedProfileName = ActiveProfileName;
        OnPropertyChanged();
        return;
      }

      _reportFeedback($"Switched to profile '{_repository.GetActive().Name}'.");
    }
  }

  public bool CanSwitchOrManageProfiles => !_isEditMode();
  public bool CanDeleteActiveProfile => !_isEditMode() && AvailableProfiles.Count > 1;

  public string ActiveProfileFullDirectory => _repository.GetProfileDirectory(ActiveProfileName);

  public bool IsActiveProfileHoverModeEnabled => _repository.GetActive().UseIndependentLayers;

  public string ActiveProfileHoverModeTooltip {
    get {
      DimmingProfile p = _repository.GetActive();
      int outMs = p.HoverFadeOutDelayMs;
      int inMs = p.LinkHoverDelays ? outMs : p.HoverFadeInDelayMs;
      return $"Independent Layers — Hover Reveal Active\nOut Delay: {outMs} ms • In Delay: {inMs} ms • Fade: {p.HoverFadeDurationMs} ms";
    }
  }

  public bool IsProfilePopupOpen {
    get => _isProfilePopupOpen;
    set {
      if (SetField(ref _isProfilePopupOpen, value) && !value) {
        ProfilePopupError = null;
      }
    }
  }

  public ProfilePopupMode ProfilePopupMode {
    get => _profilePopupMode;
    private set {
      if (SetField(ref _profilePopupMode, value)) {
        OnPropertyChanged(nameof(IsProfilePopupInputVisible));
        OnPropertyChanged(nameof(IsProfilePopupCreateMode));
        OnPropertyChanged(nameof(IsProfilePopupDeleteMode));
        OnPropertyChanged(nameof(ProfilePopupTitle));
        OnPropertyChanged(nameof(ProfilePopupConfirmLabel));
        OnPropertyChanged(nameof(ProfilePopupDeleteWarningText));
      }
    }
  }

  public bool IsProfilePopupInputVisible => ProfilePopupMode is ProfilePopupMode.Create or ProfilePopupMode.Rename;
  public bool IsProfilePopupCreateMode => ProfilePopupMode == ProfilePopupMode.Create;
  public bool IsProfilePopupDeleteMode => ProfilePopupMode == ProfilePopupMode.Delete;

  public string ProfilePopupTitle => ProfilePopupMode switch {
    ProfilePopupMode.Create => "Create New Profile",
    ProfilePopupMode.Rename => $"Rename Profile '{ActiveProfileName}'",
    ProfilePopupMode.Delete => $"Delete Profile '{ActiveProfileName}'?",
    _ => "Profile"
  };

  public string ProfilePopupConfirmLabel => ProfilePopupMode switch {
    ProfilePopupMode.Create => "Create Profile",
    ProfilePopupMode.Rename => "Save Name",
    ProfilePopupMode.Delete => "Delete Permanently",
    _ => "Confirm"
  };

  public string ProfilePopupDeleteWarningText =>
      $"This will permanently delete '{ActiveProfileFullDirectory}' including profile.json, baked_overlay.png, and all PNG files inside Masks\\.";

  public string ProposedProfileName {
    get => _proposedProfileName;
    set {
      if (SetField(ref _proposedProfileName, value)) {
        ProfilePopupError = null;
      }
    }
  }

  public bool CopyLayersFromCurrentProfile {
    get => _copyLayersFromCurrentProfile;
    set => SetField(ref _copyLayersFromCurrentProfile, value);
  }

  public string? ProfilePopupError {
    get => _profilePopupError;
    private set {
      if (SetField(ref _profilePopupError, value)) {
        OnPropertyChanged(nameof(HasProfilePopupError));
      }
    }
  }

  public bool HasProfilePopupError => !string.IsNullOrWhiteSpace(_profilePopupError);

  public void ConfirmProfilePopup() {
    if (!IsProfilePopupOpen) {
      return;
    }

    try {
      switch (ProfilePopupMode) {
        case ProfilePopupMode.Create: {
            if (!_repository.TryValidateProfileName(ProposedProfileName, out string cleanName, out string? err)) {
              ProfilePopupError = err;
              return;
            }

            DimmingProfile created = _repository.CreateProfile(cleanName, CopyLayersFromCurrentProfile);
            IsProfilePopupOpen = false;
            _reportFeedback(CopyLayersFromCurrentProfile
                ? $"Created profile '{created.Name}' (copied layers & Masks\\ into '{created.Name}')."
                : $"Created empty profile '{created.Name}'.");
            break;
          }

        case ProfilePopupMode.Rename: {
            string oldName = ActiveProfileName;
            if (string.Equals((ProposedProfileName ?? string.Empty).Trim(), oldName, StringComparison.Ordinal)) {
              IsProfilePopupOpen = false;
              return;
            }

            if (!_repository.TryValidateProfileName(
                    ProposedProfileName,
                    out string cleanNewName,
                    out string? err,
                    ignoreCurrentName: oldName)) {
              ProfilePopupError = err;
              return;
            }

            DimmingProfile renamed = _repository.RenameProfile(oldName, cleanNewName);
            IsProfilePopupOpen = false;
            _reportFeedback($"Renamed profile '{oldName}' → '{renamed.Name}'.");
            break;
          }

        case ProfilePopupMode.Delete: {
            string deletedName = ActiveProfileName;
            if (_repository.DeleteProfile(deletedName)) {
              IsProfilePopupOpen = false;
              _reportFeedback($"Deleted profile '{deletedName}'. Active profile: '{ActiveProfileName}'.");
            } else {
              ProfilePopupError = "Cannot delete the last remaining profile.";
            }
            break;
          }
      }
    } catch (Exception ex) {
      ProfilePopupError = ex.Message;
    }
  }

  public void RefreshFromRepository() {
    _suppressCallback = true;
    try {
      IReadOnlyList<string> names = _repository.GetProfileNames();
      AvailableProfiles.Clear();
      foreach (string name in names) {
        AvailableProfiles.Add(name);
      }

      string active = _repository.GetActive().Name;
      _selectedProfileName = AvailableProfiles.FirstOrDefault(p =>
          string.Equals(p, active, StringComparison.OrdinalIgnoreCase))
          ?? active;

      OnPropertyChanged(nameof(SelectedProfileName));
      OnPropertyChanged(nameof(ActiveProfileName));
      OnPropertyChanged(nameof(ActiveProfileFullDirectory));
      OnPropertyChanged(nameof(IsActiveProfileHoverModeEnabled));
      OnPropertyChanged(nameof(ActiveProfileHoverModeTooltip));
      RefreshEditModeState();
    } finally {
      _suppressCallback = false;
    }
  }

  public void RefreshEditModeState() {
    OnPropertyChanged(nameof(CanSwitchOrManageProfiles));
    OnPropertyChanged(nameof(CanDeleteActiveProfile));
    OpenCreateProfilePopupCommand.RaiseCanExecuteChanged();
    OpenRenameProfilePopupCommand.RaiseCanExecuteChanged();
    OpenDeleteProfilePopupCommand.RaiseCanExecuteChanged();
  }

  private void OpenCreateProfilePopup() {
    if (!CanSwitchOrManageProfiles) {
      return;
    }

    ProfilePopupMode = ProfilePopupMode.Create;
    ProposedProfileName = SuggestNextProfileName();
    CopyLayersFromCurrentProfile = false;
    ProfilePopupError = null;
    IsProfilePopupOpen = true;
  }

  private void OpenRenameProfilePopup() {
    if (!CanSwitchOrManageProfiles) {
      return;
    }

    ProfilePopupMode = ProfilePopupMode.Rename;
    ProposedProfileName = ActiveProfileName;
    ProfilePopupError = null;
    IsProfilePopupOpen = true;
  }

  private void OpenDeleteProfilePopup() {
    if (!CanDeleteActiveProfile) {
      return;
    }

    ProfilePopupMode = ProfilePopupMode.Delete;
    ProfilePopupError = null;
    IsProfilePopupOpen = true;
  }

  private void OpenActiveProfileFolder() {
    try {
      _platform.OpenFolderInExplorer(ActiveProfileFullDirectory);
    } catch (Exception ex) {
      _reportFeedback($"Could not open profile folder: {ex.Message}");
    }
  }

  private string SuggestNextProfileName() {
    IReadOnlyList<string> existing = _repository.GetProfileNames();
    int idx = existing.Count + 1;
    while (existing.Any(n => string.Equals(n, $"Profile {idx}", StringComparison.OrdinalIgnoreCase))) {
      idx++;
    }

    return $"Profile {idx}";
  }
}
