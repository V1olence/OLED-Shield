using System.Runtime.CompilerServices;

namespace OledHelper.Models;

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
}
