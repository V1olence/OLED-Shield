using OledShield.Abstractions;

namespace OledShield.Rendering;

/// <summary>
/// Automatically switches the active dimming profile when a bound foreground application gains focus,
/// and restores the user's previous fallback profile when focus moves away.
/// </summary>
internal sealed class ForegroundProfileAutoSwitcher {
  private readonly IProfileRepository _profileRepository;
  private string? _fallbackProfileName;
  private bool _isApplyingAutoSwitch;

  public ForegroundProfileAutoSwitcher(IProfileRepository profileRepository) {
    _profileRepository = profileRepository ?? throw new ArgumentNullException(nameof(profileRepository));
  }

  public void NotifyProfileChangedExternally() {
    if (!_isApplyingAutoSwitch) {
      _fallbackProfileName = null;
    }
  }

  public void OnForegroundWindowChanged(ForegroundWindowInfo info) {
    string currentName = _profileRepository.GetActive().Name;
    string? matchedProfile = _profileRepository.ResolveProfileForForegroundApp(info.ProcessName, info.WindowTitle);

    if (matchedProfile is not null) {
      if (!string.Equals(currentName, matchedProfile, StringComparison.OrdinalIgnoreCase)) {
        _fallbackProfileName ??= currentName;
        ApplyAutoSwitch(matchedProfile);
      }
      return;
    }

    if (_fallbackProfileName is not null) {
      string fallback = _fallbackProfileName;
      _fallbackProfileName = null;
      if (!string.Equals(currentName, fallback, StringComparison.OrdinalIgnoreCase)) {
        ApplyAutoSwitch(fallback);
      }
    }
  }

  private void ApplyAutoSwitch(string targetProfileName) {
    _isApplyingAutoSwitch = true;
    try {
      _profileRepository.SetActiveProfile(targetProfileName);
    } finally {
      _isApplyingAutoSwitch = false;
    }
  }
}
