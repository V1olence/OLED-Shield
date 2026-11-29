using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace OledShield.Rendering;

/// <summary>
/// Queries the DXGI output intersecting the overlay window to determine whether Windows HDR/scRGB is active.
/// </summary>
internal static class DCompHdrDetector {
  public static bool IsOutputHdrActive(ID3D11Device? d3dDevice, nint hwnd) {
    if (d3dDevice is null) {
      return false;
    }

    try {
      RECT winRect = default;
      bool hasWinRect = hwnd != 0 && PInvoke.GetWindowRect(new HWND(hwnd), out winRect);
      int centerX = hasWinRect ? (winRect.left + winRect.right) / 2 : 0;
      int centerY = hasWinRect ? (winRect.top + winRect.bottom) / 2 : 0;

      using IDXGIDevice dxgiDevice = d3dDevice.QueryInterface<IDXGIDevice>();
      using IDXGIAdapter adapter = dxgiDevice.GetAdapter();

      IDXGIOutput? matchedOutput = null;
      IDXGIOutput? fallbackOutput = null;

      try {
        for (uint idx = 0; adapter.EnumOutputs(idx, out IDXGIOutput? candidate).Success && candidate is not null; idx++) {
          if (idx == 0) {
            fallbackOutput = candidate;
          }

          if (hasWinRect) {
            var bounds = candidate.Description.DesktopCoordinates;
            if (centerX >= bounds.Left && centerX < bounds.Right &&
                centerY >= bounds.Top && centerY < bounds.Bottom) {
              matchedOutput = candidate;
              if (!ReferenceEquals(candidate, fallbackOutput)) {
                fallbackOutput?.Dispose();
                fallbackOutput = null;
              }
              break;
            }
          }

          if (!ReferenceEquals(candidate, fallbackOutput)) {
            candidate.Dispose();
          }
        }

        IDXGIOutput? targetOutput = matchedOutput ?? fallbackOutput;
        if (targetOutput is not null) {
          using IDXGIOutput6? output6 = targetOutput.QueryInterfaceOrNull<IDXGIOutput6>();
          if (output6 is not null) {
            ColorSpaceType cs = output6.Description1.ColorSpace;
            return cs is ColorSpaceType.RgbFullG2084NoneP2020 or ColorSpaceType.RgbFullG10NoneP709;
          }
        }
      } finally {
        if (!ReferenceEquals(matchedOutput, fallbackOutput)) {
          matchedOutput?.Dispose();
        }
        fallbackOutput?.Dispose();
      }
    } catch {
      // Ignore output enumeration errors on headless/virtual displays.
    }

    return false;
  }
}
