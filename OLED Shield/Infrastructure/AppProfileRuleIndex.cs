using System.Diagnostics;
using System.IO;
using System.Text.Json;
using OledShield.Models;

namespace OledShield.Infrastructure;

/// <summary>
/// Lock-free, zero-allocation lookup index mapping foreground process names and window titles
/// to bound dimming profiles.
/// </summary>
internal sealed class AppProfileRuleIndex {
  private readonly record struct AppProfileBindingRule(
      string ProfileName,
      string? BoundProcessName,
      string? BoundWindowTitlePattern);

  private volatile AppProfileBindingRule[] _rules = [];

  public bool HasAnyBindings => _rules.Length > 0;

  public void Rebuild(
      IReadOnlyList<string> profileNames,
      DimmingProfile? activeProfile,
      Func<string, string> getProfileConfigPath) {
    List<AppProfileBindingRule>? rules = null;

    for (int i = 0; i < profileNames.Count; i++) {
      string name = profileNames[i];
      if (activeProfile is not null &&
          string.Equals(activeProfile.Name, name, StringComparison.OrdinalIgnoreCase)) {
        AddRuleIfPresent(ref rules, activeProfile.Name, activeProfile.BoundProcessName, activeProfile.BoundWindowTitlePattern);
        continue;
      }

      string jsonPath = getProfileConfigPath(name);
      if (!File.Exists(jsonPath)) {
        continue;
      }

      try {
        string raw = File.ReadAllText(jsonPath);
        if (!raw.Contains("bound", StringComparison.OrdinalIgnoreCase)) {
          continue;
        }

        DimmingProfile? parsed = JsonSerializer.Deserialize(raw, OledShieldJsonContext.Default.DimmingProfile);
        if (parsed is not null) {
          AddRuleIfPresent(ref rules, name, parsed.BoundProcessName, parsed.BoundWindowTitlePattern);
        }
      } catch (Exception ex) {
        Debug.WriteLine($"[AppProfileRuleIndex] Skipped malformed profile '{name}': {ex.Message}");
      }
    }

    _rules = rules is { Count: > 0 } ? rules.ToArray() : [];
  }

  public string? ResolveProfile(string processName, string windowTitle) {
    AppProfileBindingRule[] rules = _rules;
    if (rules.Length == 0) {
      return null;
    }

    for (int i = 0; i < rules.Length; i++) {
      ref readonly AppProfileBindingRule rule = ref rules[i];
      if (!IsProcessMatch(rule.BoundProcessName, processName)) {
        continue;
      }

      if (!string.IsNullOrEmpty(rule.BoundWindowTitlePattern) &&
          (string.IsNullOrEmpty(windowTitle) ||
           !windowTitle.Contains(rule.BoundWindowTitlePattern, StringComparison.OrdinalIgnoreCase))) {
        continue;
      }

      return rule.ProfileName;
    }

    return null;
  }

  private static bool IsProcessMatch(string? boundProcessName, string processName) {
    if (string.IsNullOrEmpty(boundProcessName)) {
      return true;
    }

    if (string.IsNullOrEmpty(processName)) {
      return false;
    }

    ReadOnlySpan<char> expected = boundProcessName.AsSpan();
    if (expected.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) {
      expected = expected[..^4];
    }

    return expected.Equals(processName.AsSpan(), StringComparison.OrdinalIgnoreCase);
  }

  private static void AddRuleIfPresent(
      ref List<AppProfileBindingRule>? rules,
      string profileName,
      string? rawProcessName,
      string? rawTitlePattern) {
    string? proc = rawProcessName?.Trim();
    string? title = rawTitlePattern?.Trim();
    if (!string.IsNullOrEmpty(proc) || !string.IsNullOrEmpty(title)) {
      rules ??= [];
      rules.Add(new AppProfileBindingRule(profileName, proc, title));
    }
  }
}
