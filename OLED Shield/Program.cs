using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.UI.HiDpi;

[assembly: SupportedOSPlatform("windows10.0.17763.0")]

namespace OledShield;

public static class Program {
  [STAThread]
  public static int Main(string[] args) {
    if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063)) {
      PInvoke.SetProcessDpiAwarenessContext(
          DPI_AWARENESS_CONTEXT.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }

    using var singleInstanceMutex = new Mutex(
        initiallyOwned: true,
        name: @"Local\OledShield_DynamicDimmingOverlay_SingleInstance",
        out bool createdNew);

    if (!createdNew && args.Contains("--restart", StringComparer.OrdinalIgnoreCase)) {
      try {
        createdNew = singleInstanceMutex.WaitOne(TimeSpan.FromSeconds(3));
      } catch (AbandonedMutexException) {
        createdNew = true;
      }
    }

    if (!createdNew) {
      System.Windows.MessageBox.Show(
          "OLED Dynamic Screen Dimming Helper is already running in the system tray.",
          "OLED Helper",
          System.Windows.MessageBoxButton.OK,
          System.Windows.MessageBoxImage.Information);
      return 0;
    }

    var app = new App();
    app.InitializeComponent();
    return app.Run();
  }
}
