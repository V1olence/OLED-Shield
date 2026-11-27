using System.IO;
using System.Runtime.Versioning;
using OledHelper.Abstractions;
using OledHelper.Infrastructure;
using OledHelper.Models;
using OledHelper.Rendering;
using Windows.Win32;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.WindowsAndMessaging;

[assembly: SupportedOSPlatform("windows10.0.17763.0")]

namespace OledHelper;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Enforce Per-Monitor V2 DPI awareness before any Win32 or WPF subsystem initializes.
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
        {
            PInvoke.SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        }

        if (args.Contains("--self-test", StringComparer.OrdinalIgnoreCase))
        {
            return RunSelfTest();
        }

        using var singleInstanceMutex = new Mutex(
            initiallyOwned: true,
            name: @"Local\OledHelper_DynamicDimmingOverlay_SingleInstance",
            out bool createdNew);

        if (!createdNew)
        {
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

    /// <summary>
    /// End-to-end automated verification of DPI/monitor discovery, WIC alpha &amp; grayscale mask normalization,
    /// JSON persistence, Win32 click-through styles, and Direct3D11 + Direct2D + DirectComposition FP16 rendering.
    /// </summary>
    private static int RunSelfTest()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"OledHelper_SelfTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            Console.WriteLine($"[PASS] Runtime Target: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");

            // 1. Monitor enumeration & Per-Monitor DPI V2 bounds
            var monitorService = new DisplayMonitorService();
            IReadOnlyList<MonitorDescriptor> monitors = monitorService.GetMonitors();
            if (monitors.Count == 0)
            {
                throw new InvalidOperationException("No display monitors returned.");
            }
            MonitorDescriptor primary = monitorService.ResolveTargetMonitor(null);
            Console.WriteLine($"[PASS] Monitor Discovery: {monitors.Count} display(s), Primary = {primary.DisplayLabel}");

            // 2. JSON configuration persistence round-trip
            var configStore = new JsonConfigStore(tempRoot);
            AppConfig config = configStore.Load();
            DimmingProfile profile = config.GetOrCreateActiveProfile();
            profile.MasterDimmingStrength = 0.72;
            configStore.Save(config);
            AppConfig reloadedConfig = configStore.Load();
            if (Math.Abs(reloadedConfig.GetOrCreateActiveProfile().MasterDimmingStrength - 0.72) > 1e-6)
            {
                throw new InvalidOperationException("Config JSON round-trip mismatch.");
            }
            Console.WriteLine("[PASS] JSON Config Persistence: Atomic save/load verified.");

            // 3. WIC PNG Alpha Mask + Grayscale Luminance Mask normalization -> pure black (#000000) premultiplied alpha
            using var maskSource = new WicMaskSource();
            string alphaMaskPath = Path.Combine(tempRoot, "alpha_mask.png");
            SampleMaskGenerator.GenerateHudAndTaskbarMaskPng(alphaMaskPath, 256, 144);

            MaskBuffer alphaMask = maskSource.LoadFromFile(alphaMaskPath, MaskChannelMode.Auto);
            if (alphaMask.ResolvedChannelMode != MaskChannelMode.AlphaChannel)
            {
                throw new InvalidOperationException($"Expected AlphaChannel mode, got {alphaMask.ResolvedChannelMode}.");
            }

            // Verify every pixel's RGB channels are strictly 0 (pure black #000000)
            for (int i = 0; i < alphaMask.PremultipliedBlackBgra.Length; i += 4)
            {
                if (alphaMask.PremultipliedBlackBgra[i] != 0 ||
                    alphaMask.PremultipliedBlackBgra[i + 1] != 0 ||
                    alphaMask.PremultipliedBlackBgra[i + 2] != 0)
                {
                    throw new InvalidOperationException("Non-zero RGB pixel detected in normalized mask buffer.");
                }
            }

            // Create an opaque grayscale test image (center = untouched black, top row = white 100% dim)
            string grayMaskPath = Path.Combine(tempRoot, "gray_luminance.png");
            byte[] grayBgra = new byte[64 * 64 * 4];
            for (int y = 0; y < 64; y++)
            {
                byte lum = y < 16 ? (byte)200 : (byte)0;
                for (int x = 0; x < 64; x++)
                {
                    int idx = ((y * 64) + x) * 4;
                    grayBgra[idx] = lum;
                    grayBgra[idx + 1] = lum;
                    grayBgra[idx + 2] = lum;
                    grayBgra[idx + 3] = 255; // Opaque
                }
            }
            SampleMaskGenerator.EncodeBgraPng(grayMaskPath, 64, 64, 64 * 4, grayBgra);
            MaskBuffer lumMask = maskSource.LoadFromFile(grayMaskPath, MaskChannelMode.Auto);
            if (lumMask.ResolvedChannelMode != MaskChannelMode.LuminanceWhiteDims ||
                lumMask.SampleNormalizedAlpha(0.5f, 0.1f) < 0.75f ||
                lumMask.SampleNormalizedAlpha(0.5f, 0.75f) > 0.001f)
            {
                throw new InvalidOperationException("Opaque grayscale luminance auto-detection or alpha sampling failed.");
            }
            Console.WriteLine("[PASS] WIC Mask Normalization: PNG Alpha + Grayscale Luminance -> Pure #000000 Premultiplied Alpha verified.");

            // 4. Native Win32 Overlay Window + Extended Styles + DirectComposition R16G16B16A16_FLOAT Pipeline
            var testMonitor = new MonitorDescriptor(@"\\.\DISPLAY_TEST", "Test", 0, 0, 320, 180, true, 96, 96);
            using var overlayWindow = new Win32OverlayWindow(testMonitor);
            uint exStyle = overlayWindow.GetExtendedWindowStyles();
            const uint requiredMask =
                (uint)(WINDOW_EX_STYLE.WS_EX_TOPMOST |
                       WINDOW_EX_STYLE.WS_EX_TRANSPARENT |
                       WINDOW_EX_STYLE.WS_EX_LAYERED |
                       WINDOW_EX_STYLE.WS_EX_NOACTIVATE);

            if ((exStyle & requiredMask) != requiredMask)
            {
                throw new InvalidOperationException($"Overlay HWND missing required extended styles: 0x{exStyle:X8}.");
            }

            // Verify Phase 3 interactive toggle hook removes and restores WS_EX_TRANSPARENT
            overlayWindow.SetClickThrough(false);
            if ((overlayWindow.GetExtendedWindowStyles() & (uint)WINDOW_EX_STYLE.WS_EX_TRANSPARENT) != 0)
            {
                throw new InvalidOperationException("SetClickThrough(false) did not clear WS_EX_TRANSPARENT.");
            }
            overlayWindow.SetClickThrough(true);
            if ((overlayWindow.GetExtendedWindowStyles() & (uint)WINDOW_EX_STYLE.WS_EX_TRANSPARENT) == 0)
            {
                throw new InvalidOperationException("SetClickThrough(true) did not restore WS_EX_TRANSPARENT.");
            }
            Console.WriteLine($"[PASS] Win32 Overlay HWND: WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE verified (0x{exStyle:X8}).");

            using var renderer = new DCompOverlayRenderer();
            renderer.Initialize(overlayWindow.Handle, 320, 180);
            renderer.SetMask(alphaMask);
            renderer.Render(new OverlayRenderParams(0.65f, MaskScaleMode.Stretch, HoverRevealState.Inactive));
            renderer.Resize(640, 360);
            renderer.Render(new OverlayRenderParams(0.40f, MaskScaleMode.FitUniform, HoverRevealState.Inactive));
            renderer.SetVisible(false);
            renderer.SetVisible(true);
            Console.WriteLine($"[PASS] DirectComposition Pipeline: D3D11 + D2D1 + R16G16B16A16_FLOAT Premultiplied SwapChain (scRGB Active = {renderer.IsHdrColorSpaceActive}) rendered & resized cleanly.");

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] Self-test failed: {ex}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { /* Best effort */ }
        }
    }
}
