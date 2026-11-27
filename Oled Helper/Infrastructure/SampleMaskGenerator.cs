using System.IO;
using Vortice.WIC;

namespace OledHelper.Infrastructure;

/// <summary>
/// Generates a sample PNG alpha mask tailored to a monitor's physical pixel dimensions
/// (feathered taskbar strip, top browser/title bar strip, and corner HUD vignette zones).
/// </summary>
public static class SampleMaskGenerator
{
    public static void GenerateHudAndTaskbarMaskPng(string outputPath, int width, int height)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        width = Math.Clamp(width, 64, 16384);
        height = Math.Clamp(height, 64, 16384);

        string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        int stride = width * 4;
        byte[] bgra = new byte[stride * height];

        float topBarHeight = MathF.Max(48f, height * 0.055f);
        float topFeather = MathF.Max(24f, height * 0.025f);

        float taskbarHeight = MathF.Max(56f, height * 0.055f);
        float taskbarFeather = MathF.Max(24f, height * 0.025f);

        // Minimap / corner static HUD sample zone (bottom-right)
        float hudCenterX = width * 0.89f;
        float hudCenterY = height * 0.82f;
        float hudRadius = MathF.Min(width, height) * 0.11f;

        for (int y = 0; y < height; y++)
        {
            float topAlpha = 0f;
            if (y < topBarHeight)
            {
                topAlpha = 0.85f;
            }
            else if (y < topBarHeight + topFeather)
            {
                float t = (y - topBarHeight) / topFeather;
                topAlpha = 0.85f * SmoothStep(1f - t);
            }

            float bottomDist = (height - 1) - y;
            float bottomAlpha = 0f;
            if (bottomDist < taskbarHeight)
            {
                bottomAlpha = 0.92f;
            }
            else if (bottomDist < taskbarHeight + taskbarFeather)
            {
                float t = (bottomDist - taskbarHeight) / taskbarFeather;
                bottomAlpha = 0.92f * SmoothStep(1f - t);
            }

            float barAlpha = MathF.Max(topAlpha, bottomAlpha);
            int rowOffset = y * stride;

            for (int x = 0; x < width; x++)
            {
                float alpha = barAlpha;

                float dx = x - hudCenterX;
                float dy = y - hudCenterY;
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                if (dist < hudRadius)
                {
                    float radial = 1f - (dist / hudRadius);
                    alpha = MathF.Max(alpha, 0.75f * SmoothStep(radial));
                }

                byte aByte = (byte)Math.Clamp((int)MathF.Round(alpha * 255f), 0, 255);
                int idx = rowOffset + (x * 4);
                bgra[idx] = 0;     // B
                bgra[idx + 1] = 0; // G
                bgra[idx + 2] = 0; // R
                bgra[idx + 3] = aByte;
            }
        }

        EncodeBgraPng(outputPath, width, height, stride, bgra);
    }

    public static void EncodeBgraPng(string outputPath, int width, int height, int stride, byte[] bgraPixels)
    {
        using var wicFactory = new IWICImagingFactory();
        using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        using IWICBitmapEncoder encoder = wicFactory.CreateEncoder(ContainerFormat.Png, stream);
        using IWICBitmapFrameEncode frame = encoder.CreateNewFrame(out _);

        frame.Initialize();
        frame.SetSize((uint)width, (uint)height);

        Guid pixelFormat = PixelFormat.Format32bppBGRA;
        frame.SetPixelFormat(ref pixelFormat);
        frame.WritePixels((uint)height, (uint)stride, bgraPixels);
        frame.Commit();
        encoder.Commit();
    }

    private static float SmoothStep(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
