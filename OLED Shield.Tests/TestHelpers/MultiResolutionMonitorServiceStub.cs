using OledShield.Abstractions;
using OledShield.Models;

namespace OledShield.Tests.TestHelpers;

internal sealed class MultiResolutionMonitorServiceStub : IDisplayMonitorService {
  private readonly List<MonitorDescriptor> _monitors = [
    new(@"\\.\DISPLAY_4K", "Primary 4K OLED", 0, 0, 3840, 2160, IsPrimary: true, 144, 144),
    new(@"\\.\DISPLAY_QHD", "Secondary QHD OLED", 3840, 0, 2560, 1440, IsPrimary: false, 96, 96),
    new(@"\\.\DISPLAY_FHD", "Tertiary FHD", 6400, 0, 1920, 1080, IsPrimary: false, 96, 96)
  ];

  public IReadOnlyList<MonitorDescriptor> GetMonitors() => _monitors;

  public MonitorDescriptor ResolveTargetMonitor(string? preferredDeviceName) {
    if (!string.IsNullOrWhiteSpace(preferredDeviceName)) {
      MonitorDescriptor? match = _monitors.FirstOrDefault(m =>
          string.Equals(m.DeviceName, preferredDeviceName, StringComparison.OrdinalIgnoreCase));
      if (match is not null) {
        return match;
      }
    }
    return _monitors[0];
  }
}
