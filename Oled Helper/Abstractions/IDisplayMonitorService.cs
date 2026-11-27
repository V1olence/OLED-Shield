using OledHelper.Models;

namespace OledHelper.Abstractions;

/// <summary>
/// Enumerates physical display monitors with Per-Monitor V2 DPI awareness.
/// </summary>
public interface IDisplayMonitorService
{
    IReadOnlyList<MonitorDescriptor> GetMonitors();

    /// <summary>
    /// Resolves the monitor matching <paramref name="preferredDeviceName"/>, falling back to the primary display.
    /// </summary>
    MonitorDescriptor ResolveTargetMonitor(string? preferredDeviceName);
}
