using System.Runtime.CompilerServices;

namespace OledShield.Models;

/// <summary>
/// Zero-allocation value-type rectangle in physical pixel coordinates (exclusive Right/Bottom).
/// Used for union bake cropping, monitor topology comparisons, and cursor hit-test bounding boxes.
/// </summary>
public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public static PixelRect Empty => default;

    public int Width
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Right - Left;
    }

    public int Height
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Bottom - Top;
    }

    public bool IsEmpty
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Right <= Left || Bottom <= Top;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(int x, int y) =>
        x >= Left && x < Right && y >= Top && y < Bottom;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public PixelRect Inflate(int padX, int padY) =>
        new(Left - padX, Top - padY, Right + padX, Bottom + padY);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public PixelRect Clamp(int maxWidth, int maxHeight) =>
        new(
            Math.Clamp(Left, 0, maxWidth),
            Math.Clamp(Top, 0, maxHeight),
            Math.Clamp(Right, 0, maxWidth),
            Math.Clamp(Bottom, 0, maxHeight));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public PixelRect Union(PixelRect other)
    {
        if (IsEmpty) return other;
        if (other.IsEmpty) return this;
        return new PixelRect(
            Math.Min(Left, other.Left),
            Math.Min(Top, other.Top),
            Math.Max(Right, other.Right),
            Math.Max(Bottom, other.Bottom));
    }

    /// <summary>
    /// Packs virtual-desktop coordinates in [-32768..32767] into a single 64-bit integer
    /// for lock-free atomic reads/writes across threads via <see cref="System.Threading.Volatile"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long PackToInt64Clamped()
    {
        short l = (short)Math.Clamp(Left, short.MinValue, short.MaxValue);
        short t = (short)Math.Clamp(Top, short.MinValue, short.MaxValue);
        short r = (short)Math.Clamp(Right, short.MinValue, short.MaxValue);
        short b = (short)Math.Clamp(Bottom, short.MinValue, short.MaxValue);
        return ((long)(ushort)l) |
               ((long)(ushort)t << 16) |
               ((long)(ushort)r << 32) |
               ((long)(ushort)b << 48);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static PixelRect UnpackFromInt64(long packed)
    {
        int l = (short)(ushort)(packed & 0xFFFF);
        int t = (short)(ushort)((packed >> 16) & 0xFFFF);
        int r = (short)(ushort)((packed >> 32) & 0xFFFF);
        int b = (short)(ushort)((packed >> 48) & 0xFFFF);
        return new PixelRect(l, t, r, b);
    }
}
