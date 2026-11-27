using System.Runtime.InteropServices;
using OledHelper.Abstractions;
using OledHelper.Models;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.HiDpi;

namespace OledHelper.Infrastructure;

/// <summary>
/// Enumerates physical display monitors and their exact virtual-desktop pixel coordinates
/// under Per-Monitor V2 DPI awareness using CsWin32 bindings.
/// </summary>
public sealed unsafe class DisplayMonitorService : IDisplayMonitorService
{
    public IReadOnlyList<MonitorDescriptor> GetMonitors()
    {
        var results = new List<MonitorDescriptor>();
        GCHandle listHandle = GCHandle.Alloc(results);

        try
        {
            LPARAM lParam = new((nint)GCHandle.ToIntPtr(listHandle));
            PInvoke.EnumDisplayMonitors(HDC.Null, (RECT*)null, EnumMonitorsCallback, lParam);
        }
        finally
        {
            if (listHandle.IsAllocated)
            {
                listHandle.Free();
            }
        }

        if (results.Count == 0)
        {
            results.Add(new MonitorDescriptor(
                DeviceName: @"\\.\DISPLAY1",
                FriendlyName: "Primary Display",
                Left: 0,
                Top: 0,
                Width: 1920,
                Height: 1080,
                IsPrimary: true,
                DpiX: 96,
                DpiY: 96));
        }

        return results
            .OrderByDescending(m => m.IsPrimary)
            .ThenBy(m => m.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public MonitorDescriptor ResolveTargetMonitor(string? preferredDeviceName)
    {
        IReadOnlyList<MonitorDescriptor> monitors = GetMonitors();

        if (!string.IsNullOrWhiteSpace(preferredDeviceName))
        {
            MonitorDescriptor? match = monitors.FirstOrDefault(m =>
                string.Equals(m.DeviceName, preferredDeviceName, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
    }

    private static BOOL EnumMonitorsCallback(HMONITOR hMonitor, HDC hdcMonitor, RECT* lprcMonitor, LPARAM dwData)
    {
        GCHandle handle = GCHandle.FromIntPtr(dwData.Value);
        if (handle.Target is not List<MonitorDescriptor> list)
        {
            return true;
        }

        MONITORINFOEXW monitorInfo = default;
        monitorInfo.monitorInfo.cbSize = (uint)sizeof(MONITORINFOEXW);

        if (!PInvoke.GetMonitorInfo(hMonitor, (MONITORINFO*)&monitorInfo))
        {
            return true;
        }

        RECT rc = monitorInfo.monitorInfo.rcMonitor;
        int width = Math.Max(1, rc.right - rc.left);
        int height = Math.Max(1, rc.bottom - rc.top);
        bool isPrimary = (monitorInfo.monitorInfo.dwFlags & 1u) != 0; // MONITORINFOF_PRIMARY
        string deviceName = monitorInfo.szDevice.ToString();

        uint dpiX = 96;
        uint dpiY = 96;
        if (OperatingSystem.IsWindowsVersionAtLeast(8, 1) &&
            PInvoke.GetDpiForMonitor(hMonitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out uint fetchedDpiX, out uint fetchedDpiY).Succeeded)
        {
            dpiX = fetchedDpiX > 0 ? fetchedDpiX : 96;
            dpiY = fetchedDpiY > 0 ? fetchedDpiY : 96;
        }

        string friendlyName = QueryMonitorFriendlyName(deviceName);

        list.Add(new MonitorDescriptor(
            DeviceName: deviceName,
            FriendlyName: friendlyName,
            Left: rc.left,
            Top: rc.top,
            Width: width,
            Height: height,
            IsPrimary: isPrimary,
            DpiX: dpiX,
            DpiY: dpiY));

        return true;
    }

    private static string QueryMonitorFriendlyName(string adapterDeviceName)
    {
        DISPLAY_DEVICEW monitorDevice = default;
        monitorDevice.cb = (uint)sizeof(DISPLAY_DEVICEW);

        if (PInvoke.EnumDisplayDevices(adapterDeviceName, 0, ref monitorDevice, 0))
        {
            string monitorString = monitorDevice.DeviceString.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(monitorString))
            {
                return monitorString;
            }
        }

        return adapterDeviceName.Replace(@"\\.\", string.Empty, StringComparison.Ordinal);
    }
}
