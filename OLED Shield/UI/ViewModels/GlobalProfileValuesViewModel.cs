using System.Runtime.CompilerServices;
using OledShield.Models;

namespace OledShield.UI.ViewModels;

/// <summary>
/// ViewModel for the Global Values panel in <see cref="LivePreviewWindow"/>,
/// managing global dimming, edge softness/falloff, and Independent Layers hover reveal timings.
/// </summary>
public sealed class GlobalProfileValuesViewModel : ObservableObject {
  private readonly Func<DimmingProfile> _getCurrentProfile;
  private readonly Func<DimmingProfile?> _getWorkingEditProfile;
  private readonly Action _onInheritedValuesChanged;
  private readonly Action _onWorkspaceModified;

  public GlobalProfileValuesViewModel(
      Func<DimmingProfile> getCurrentProfile,
      Func<DimmingProfile?> getWorkingEditProfile,
      Action onInheritedValuesChanged,
      Action onWorkspaceModified) {
    _getCurrentProfile = getCurrentProfile ?? throw new ArgumentNullException(nameof(getCurrentProfile));
    _getWorkingEditProfile = getWorkingEditProfile ?? throw new ArgumentNullException(nameof(getWorkingEditProfile));
    _onInheritedValuesChanged = onInheritedValuesChanged ?? throw new ArgumentNullException(nameof(onInheritedValuesChanged));
    _onWorkspaceModified = onWorkspaceModified ?? throw new ArgumentNullException(nameof(onWorkspaceModified));

    StepGlobalDimmingUpCommand = new RelayCommand(() => EditGlobalDimmingPercent += 1);
    StepGlobalDimmingDownCommand = new RelayCommand(() => EditGlobalDimmingPercent -= 1);
    StepGlobalFeatherSizeUpCommand = new RelayCommand(() => EditGlobalFeatherSizePx += 1);
    StepGlobalFeatherSizeDownCommand = new RelayCommand(() => EditGlobalFeatherSizePx -= 1);
    StepGlobalFeatherStrengthUpCommand = new RelayCommand(() => EditGlobalFeatherStrengthPercent += 1);
    StepGlobalFeatherStrengthDownCommand = new RelayCommand(() => EditGlobalFeatherStrengthPercent -= 1);
    StepHoverFadeOutDelayUpCommand = new RelayCommand(() => EditHoverFadeOutDelayMs += 25);
    StepHoverFadeOutDelayDownCommand = new RelayCommand(() => EditHoverFadeOutDelayMs -= 25);
    StepHoverFadeInDelayUpCommand = new RelayCommand(() => EditHoverFadeInDelayMs += 25);
    StepHoverFadeInDelayDownCommand = new RelayCommand(() => EditHoverFadeInDelayMs -= 25);
    StepHoverFadeDurationUpCommand = new RelayCommand(() => EditHoverFadeDurationMs += 25);
    StepHoverFadeDurationDownCommand = new RelayCommand(() => EditHoverFadeDurationMs -= 25);
  }

  public RelayCommand StepGlobalDimmingUpCommand { get; }
  public RelayCommand StepGlobalDimmingDownCommand { get; }
  public RelayCommand StepGlobalFeatherSizeUpCommand { get; }
  public RelayCommand StepGlobalFeatherSizeDownCommand { get; }
  public RelayCommand StepGlobalFeatherStrengthUpCommand { get; }
  public RelayCommand StepGlobalFeatherStrengthDownCommand { get; }
  public RelayCommand StepHoverFadeOutDelayUpCommand { get; }
  public RelayCommand StepHoverFadeOutDelayDownCommand { get; }
  public RelayCommand StepHoverFadeInDelayUpCommand { get; }
  public RelayCommand StepHoverFadeInDelayDownCommand { get; }
  public RelayCommand StepHoverFadeDurationUpCommand { get; }
  public RelayCommand StepHoverFadeDurationDownCommand { get; }

  public int EditGlobalDimmingPercent {
    get => (int)Math.Round(_getCurrentProfile().GlobalDimmingStrength * 100.0);
    set => SetClampedInt(
        value,
        0,
        100,
        EditGlobalDimmingPercent,
        (profile, clamped) => profile.GlobalDimmingStrength = clamped / 100.0,
        refreshInherited: true);
  }

  public int EditGlobalFeatherSizePx {
    get => _getCurrentProfile().GlobalFeatherSizePx;
    set => SetClampedInt(
        value,
        0,
        200,
        EditGlobalFeatherSizePx,
        (profile, clamped) => profile.GlobalFeatherSizePx = clamped,
        refreshInherited: true);
  }

  public int EditGlobalFeatherStrengthPercent {
    get => (int)Math.Round(_getCurrentProfile().GlobalFeatherStrength * 100.0);
    set => SetClampedInt(
        value,
        0,
        100,
        EditGlobalFeatherStrengthPercent,
        (profile, clamped) => profile.GlobalFeatherStrength = clamped / 100.0,
        refreshInherited: true);
  }

  public bool EditUseIndependentLayers {
    get => _getCurrentProfile().UseIndependentLayers;
    set {
      DimmingProfile? profile = _getWorkingEditProfile();
      if (profile is null || profile.UseIndependentLayers == value) {
        return;
      }

      profile.UseIndependentLayers = value;
      OnPropertyChanged();
      _onWorkspaceModified();
    }
  }

  public bool EditLinkHoverDelays {
    get => _getCurrentProfile().LinkHoverDelays;
    set {
      DimmingProfile? profile = _getWorkingEditProfile();
      if (profile is null || profile.LinkHoverDelays == value) {
        return;
      }

      profile.LinkHoverDelays = value;
      if (value) {
        profile.HoverFadeInDelayMs = profile.HoverFadeOutDelayMs;
        OnPropertyChanged(nameof(EditHoverFadeInDelayMs));
      }

      OnPropertyChanged();
      _onWorkspaceModified();
    }
  }

  public int EditHoverFadeOutDelayMs {
    get => _getCurrentProfile().HoverFadeOutDelayMs;
    set => SetLinkedHoverDelay(isFadeOut: true, value);
  }

  public int EditHoverFadeInDelayMs {
    get => _getCurrentProfile().HoverFadeInDelayMs;
    set => SetLinkedHoverDelay(isFadeOut: false, value);
  }

  public int EditHoverFadeDurationMs {
    get => _getCurrentProfile().HoverFadeDurationMs;
    set => SetClampedInt(
        value,
        50,
        3000,
        _getCurrentProfile().HoverFadeDurationMs,
        (profile, clamped) => profile.HoverFadeDurationMs = clamped,
        refreshInherited: false);
  }

  public void RefreshAll() {
    OnPropertyChanged(nameof(EditGlobalDimmingPercent));
    OnPropertyChanged(nameof(EditGlobalFeatherSizePx));
    OnPropertyChanged(nameof(EditGlobalFeatherStrengthPercent));
    OnPropertyChanged(nameof(EditUseIndependentLayers));
    OnPropertyChanged(nameof(EditLinkHoverDelays));
    OnPropertyChanged(nameof(EditHoverFadeOutDelayMs));
    OnPropertyChanged(nameof(EditHoverFadeInDelayMs));
    OnPropertyChanged(nameof(EditHoverFadeDurationMs));
  }

  private void SetClampedInt(
      int rawValue,
      int min,
      int max,
      int currentValue,
      Action<DimmingProfile, int> apply,
      bool refreshInherited,
      [CallerMemberName] string? propertyName = null) {
    DimmingProfile? profile = _getWorkingEditProfile();
    if (profile is null) {
      return;
    }

    int clamped = Math.Clamp(rawValue, min, max);
    if (clamped == currentValue) {
      if (rawValue != clamped) {
        OnPropertyChanged(propertyName);
      }

      return;
    }

    apply(profile, clamped);
    OnPropertyChanged(propertyName);
    if (refreshInherited) {
      _onInheritedValuesChanged();
    }

    _onWorkspaceModified();
  }

  private void SetLinkedHoverDelay(
      bool isFadeOut,
      int rawValue,
      [CallerMemberName] string? propertyName = null) {
    DimmingProfile? profile = _getWorkingEditProfile();
    if (profile is null) {
      return;
    }

    int clamped = Math.Clamp(rawValue, 0, 5000);
    int primaryValue = isFadeOut ? profile.HoverFadeOutDelayMs : profile.HoverFadeInDelayMs;
    int secondaryValue = isFadeOut ? profile.HoverFadeInDelayMs : profile.HoverFadeOutDelayMs;

    if (clamped == primaryValue && (!profile.LinkHoverDelays || clamped == secondaryValue)) {
      if (rawValue != clamped) {
        OnPropertyChanged(propertyName);
      }

      return;
    }

    if (isFadeOut) {
      profile.HoverFadeOutDelayMs = clamped;
    } else {
      profile.HoverFadeInDelayMs = clamped;
    }

    OnPropertyChanged(propertyName);
    if (profile.LinkHoverDelays) {
      if (isFadeOut) {
        profile.HoverFadeInDelayMs = clamped;
        OnPropertyChanged(nameof(EditHoverFadeInDelayMs));
      } else {
        profile.HoverFadeOutDelayMs = clamped;
        OnPropertyChanged(nameof(EditHoverFadeOutDelayMs));
      }
    }

    _onWorkspaceModified();
  }
}
