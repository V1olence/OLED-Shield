namespace OledHelper.Models;

/// <summary>
/// Holds a CPU-normalized mask buffer in premultiplied pure-black BGRA8 format (B=0, G=0, R=0, A=maskAlpha).
/// Because RGB channels are strictly zero, compositing onto an scRGB FP16 target modulates pixel brightness
/// purely via (1.0 - alpha * masterOpacity) without lifting OLED black levels or clipping HDR highlights.
/// </summary>
public sealed class MaskBuffer
{
    public MaskBuffer(
        int width,
        int height,
        byte[] premultipliedBlackBgra,
        string sourcePath,
        MaskChannelMode resolvedChannelMode)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(premultipliedBlackBgra);

        int expectedLength = checked(width * height * 4);
        if (premultipliedBlackBgra.Length != expectedLength)
        {
            throw new ArgumentException(
                $"Expected {expectedLength} bytes for {width}x{height} BGRA8 mask, got {premultipliedBlackBgra.Length}.",
                nameof(premultipliedBlackBgra));
        }

        Width = width;
        Height = height;
        PremultipliedBlackBgra = premultipliedBlackBgra;
        SourcePath = sourcePath;
        ResolvedChannelMode = resolvedChannelMode;
        LoadedAtUtc = DateTimeOffset.UtcNow;
    }

    public int Width { get; }
    public int Height { get; }
    public int Stride => Width * 4;
    public byte[] PremultipliedBlackBgra { get; }
    public string SourcePath { get; }
    public MaskChannelMode ResolvedChannelMode { get; }
    public DateTimeOffset LoadedAtUtc { get; }

    /// <summary>
    /// Samples the normalized [0.0..1.0] mask alpha at normalized [0.0..1.0] UV coordinates.
    /// Prepared for Phase 5 cursor hover hit-testing with O(1) CPU lookup and zero GPU readback.
    /// </summary>
    public float SampleNormalizedAlpha(float u, float v)
    {
        if (u is < 0f or > 1f || v is < 0f or > 1f)
        {
            return 0f;
        }

        int x = Math.Clamp((int)(u * Width), 0, Width - 1);
        int y = Math.Clamp((int)(v * Height), 0, Height - 1);
        int alphaIndex = ((y * Width) + x) * 4 + 3;
        return PremultipliedBlackBgra[alphaIndex] / 255f;
    }
}
