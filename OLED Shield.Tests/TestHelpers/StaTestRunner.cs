using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace OledShield.Tests.TestHelpers;

internal static class StaTestRunner {
  private static readonly object AppInitLock = new();

  public static void Run(Action testAction, bool initializeWpfApplication = true) {
    Exception? captured = null;
    var thread = new Thread(() => {
      try {
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        if (initializeWpfApplication) {
          EnsureApplicationResources();
        }
        testAction();
      } catch (Exception ex) {
        captured = ex;
      } finally {
        Dispatcher.CurrentDispatcher.InvokeShutdown();
      }
    });

    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();

    if (captured is not null) {
      ExceptionDispatchInfo.Capture(captured).Throw();
    }
  }

  private static void EnsureApplicationResources() {
    lock (AppInitLock) {
      if (Application.Current is not null) {
        return;
      }

      var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
      string[] dictionaries = [
        "pack://application:,,,/OLED Shield;component/UI/Styles/Theme.xaml",
        "pack://application:,,,/OLED Shield;component/UI/Styles/SharedControls.xaml",
        "pack://application:,,,/OLED Shield;component/UI/Styles/PreviewControls.xaml",
        "pack://application:,,,/OLED Shield;component/UI/Styles/TrayMenu.xaml"
      ];

      foreach (string uri in dictionaries) {
        app.Resources.MergedDictionaries.Add(new ResourceDictionary {
          Source = new Uri(uri, UriKind.Absolute)
        });
      }
    }
  }
}
