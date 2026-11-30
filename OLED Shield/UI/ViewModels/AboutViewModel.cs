using System.IO;
using System.Reflection;

namespace OledShield.UI.ViewModels;

/// <summary>
/// ViewModel for the About and Third-Party Licenses modals, with lazy loading of embedded notice text.
/// </summary>
public sealed class AboutViewModel : ObservableObject {
  private static readonly Lazy<string> LazyLicensesText = new(LoadThirdPartyLicensesText);

  /// <summary>Single source of truth for the copyright holder shown in the UI.</summary>
  private const string CopyrightHolder = "V1olence (https://github.com/V1olence)";

  private static readonly Lazy<string> LazyGplText = new(LoadGplLicenseText);

  private bool _isAboutPopupOpen;
  private bool _isThirdPartyLicensesPopupOpen;
  private bool _isGplLicensePopupOpen;

  public AboutViewModel() {
    OpenAboutPopupCommand = new RelayCommand(() => IsAboutPopupOpen = true);
    CloseAboutPopupCommand = new RelayCommand(() => IsAboutPopupOpen = false);
    OpenGplLicensePopupCommand = new RelayCommand(() => IsGplLicensePopupOpen = true);
    CloseGplLicensePopupCommand = new RelayCommand(() => IsGplLicensePopupOpen = false);
    OpenThirdPartyLicensesPopupCommand = new RelayCommand(() => IsThirdPartyLicensesPopupOpen = true);
    CloseThirdPartyLicensesPopupCommand = new RelayCommand(() => IsThirdPartyLicensesPopupOpen = false);
  }

  public RelayCommand OpenAboutPopupCommand { get; }
  public RelayCommand CloseAboutPopupCommand { get; }
  public RelayCommand OpenThirdPartyLicensesPopupCommand { get; }
  public RelayCommand CloseThirdPartyLicensesPopupCommand { get; }

  public RelayCommand OpenGplLicensePopupCommand { get; }
  public RelayCommand CloseGplLicensePopupCommand { get; }

  public bool IsGplLicensePopupOpen {
    get => _isGplLicensePopupOpen;
    set => SetField(ref _isGplLicensePopupOpen, value);
  }

  public string CopyrightText { get; } = $"Copyright (C) {DateTime.Now.Year.ToString(System.Globalization.CultureInfo.InvariantCulture)} {CopyrightHolder}";

  public string LicenseNoticeText { get; } =
      "Licensed under the GNU General Public License v3.0 or later (GPL-3.0-or-later). "
      + "This program comes with ABSOLUTELY NO WARRANTY. It is free software, and you may "
      + "redistribute it under the terms of the GPL.";

  public string GplLicenseText => LazyGplText.Value;

  public bool IsAboutPopupOpen {
    get => _isAboutPopupOpen;
    set => SetField(ref _isAboutPopupOpen, value);
  }

  public bool IsThirdPartyLicensesPopupOpen {
    get => _isThirdPartyLicensesPopupOpen;
    set => SetField(ref _isThirdPartyLicensesPopupOpen, value);
  }

  public string AppVersionText { get; } = ResolveAppVersionText();

  public string ThirdPartyLicensesText => LazyLicensesText.Value;

  private static string LoadGplLicenseText() {
    const string resourceName = "OledShield.LICENSE";
    using Stream? stream = typeof(AboutViewModel).Assembly.GetManifestResourceStream(resourceName);
    if (stream is not null) {
      using var reader = new StreamReader(stream);
      return reader.ReadToEnd();
    }

    string fallbackPath = Path.Combine(AppContext.BaseDirectory, "LICENSE");
    if (File.Exists(fallbackPath)) {
      return File.ReadAllText(fallbackPath);
    }

    return "The license text is unavailable. See https://www.gnu.org/licenses/gpl-3.0.txt";
  }

  private static string LoadThirdPartyLicensesText() {
    const string resourceName = "OledShield.THIRD-PARTY-NOTICES.txt";
    using Stream? stream = typeof(AboutViewModel).Assembly.GetManifestResourceStream(resourceName);
    if (stream is not null) {
      using var reader = new StreamReader(stream);
      return reader.ReadToEnd();
    }

    string fallbackPath = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt");
    if (File.Exists(fallbackPath)) {
      return File.ReadAllText(fallbackPath);
    }

    return "Third-party license notices are unavailable.";
  }

  private static string ResolveAppVersionText() {
    Assembly assembly = typeof(AboutViewModel).Assembly;
    string? infoVersion = assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
        .InformationalVersion;

    if (!string.IsNullOrWhiteSpace(infoVersion)) {
      int plusIndex = infoVersion.IndexOf('+');
      string clean = plusIndex >= 0 ? infoVersion[..plusIndex] : infoVersion;
      return $"Version {clean}";
    }

    Version? version = assembly.GetName().Version;
    return version is not null
        ? $"Version {version.Major}.{version.Minor}.{version.Build}"
        : "Version 1.0.0";
  }
}
