using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OledHelper.Infrastructure;

/// <summary>
/// Generates sample standalone PNG mask layer files using hardware-backed vector geometry
/// (<see cref="DrawingVisual"/> + <see cref="PngBitmapEncoder"/>) with zero CPU pixel iteration.
/// </summary>
public static class SampleMaskGenerator
{
    public static void GenerateSolidBarMaskPng(string outputPath, int width, int height, double alpha = 1.0)
    {
        RenderGeometryToPng(outputPath, width, height, dc =>
        {
            byte a = (byte)Math.Clamp((int)Math.Round(alpha * 255.0), 1, 255);
            var brush = new SolidColorBrush(Color.FromArgb(a, 0, 0, 0));
            brush.Freeze();
            dc.DrawRectangle(brush, null, new Rect(0, 0, width, height));
        });
    }

    public static void GenerateRoundedHudMaskPng(string outputPath, int width, int height, double cornerRadius = 24.0)
    {
        RenderGeometryToPng(outputPath, width, height, dc =>
        {
            var brush = new SolidColorBrush(Color.FromArgb(255, 0, 0, 0));
            brush.Freeze();
            dc.DrawRoundedRectangle(brush, null, new Rect(0, 0, width, height), cornerRadius, cornerRadius);
        });
    }

    public static void GenerateGrayscaleLuminanceSamplePng(string outputPath, int width, int height)
    {
        RenderGeometryToPng(outputPath, width, height, dc =>
        {
            var blackBg = new SolidColorBrush(Color.FromArgb(255, 0, 0, 0));
            var whiteMask = new SolidColorBrush(Color.FromArgb(255, 220, 220, 220));
            blackBg.Freeze();
            whiteMask.Freeze();

            dc.DrawRectangle(blackBg, null, new Rect(0, 0, width, height));
            dc.DrawRectangle(whiteMask, null, new Rect(0, 0, width, height * 0.35));
        }, PixelFormats.Bgr24);
    }

    private static void RenderGeometryToPng(
        string outputPath,
        int width,
        int height,
        Action<DrawingContext> drawAction,
        PixelFormat? pixelFormat = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        width = Math.Clamp(width, 16, 8192);
        height = Math.Clamp(height, 16, 8192);

        string fullPath = Path.GetFullPath(outputPath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            drawAction(dc);
        }

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();

        BitmapSource sourceToEncode = rtb;
        if (pixelFormat is { } targetFmt && targetFmt != PixelFormats.Pbgra32)
        {
            var converted = new FormatConvertedBitmap(rtb, targetFmt, null, 0);
            converted.Freeze();
            sourceToEncode = converted;
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(sourceToEncode));

        using var fileStream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        encoder.Save(fileStream);
    }
}
