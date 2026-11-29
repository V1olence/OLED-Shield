using System.Diagnostics;
using System.IO;
using SharpGen.Runtime.Win32;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.WIC;
using AlphaMode = Vortice.DCommon.AlphaMode;
using PixelFormat = Vortice.DCommon.PixelFormat;

namespace OledShield.Rendering;

/// <summary>
/// Exports a Direct2D GPU bitmap atomically to a PNG file via WIC (<see cref="IWICImageEncoder"/>),
/// plus shared best-effort file deletion for stale baked overlays.
/// </summary>
internal static class D2DPngExporter {
  public static void SaveBitmapToPng(
      ID2D1Device? d2dDevice,
      ID2D1Bitmap1 bitmap,
      int pixelWidth,
      int pixelHeight,
      string outputPngPath,
      List<string> warnings) {
    if (d2dDevice is null || pixelWidth <= 0 || pixelHeight <= 0) {
      return;
    }

    string tempPath = string.Empty;
    try {
      string fullPath = Path.GetFullPath(outputPngPath);
      string? dir = Path.GetDirectoryName(fullPath);
      if (!string.IsNullOrEmpty(dir)) {
        Directory.CreateDirectory(dir);
      }

      tempPath = $"{fullPath}.tmp";
      using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
      using (var wicFactory = new IWICImagingFactory())
      using (IWICImagingFactory2 wicFactory2 = wicFactory.QueryInterface<IWICImagingFactory2>())
      using (IWICImageEncoder imageEncoder = wicFactory2.CreateImageEncoder(d2dDevice))
      using (IWICBitmapEncoder pngEncoder = wicFactory.CreateEncoder(ContainerFormatGuids.Png)) {
        pngEncoder.Initialize(fs, BitmapEncoderCacheOption.NoCache);
        using IWICBitmapFrameEncode frame = pngEncoder.CreateNewFrame(out IPropertyBag2? props);
        using (props) {
          frame.Initialize(props);
        }

        var imageParams = new WICImageParameters {
          PixelFormat = new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
          DpiX = 96f,
          DpiY = 96f,
          Top = 0f,
          Left = 0f,
          PixelWidth = (uint)pixelWidth,
          PixelHeight = (uint)pixelHeight
        };

        imageEncoder.WriteFrame(bitmap, frame, ref imageParams);
        frame.Commit();
        pngEncoder.Commit();
      }

      File.Move(tempPath, fullPath, overwrite: true);
    } catch (Exception ex) {
      DeleteFileBestEffort(tempPath);
      warnings.Add($"Failed to save baked_overlay.png: {ex.Message}");
    }
  }

  public static void DeleteFileBestEffort(string? filePath) {
    if (string.IsNullOrWhiteSpace(filePath)) {
      return;
    }

    try {
      if (File.Exists(filePath)) {
        File.Delete(filePath);
      }
    } catch (Exception ex) {
      Debug.WriteLine($"[D2DPngExporter] Best-effort delete skipped for '{filePath}': {ex.Message}");
    }
  }
}
