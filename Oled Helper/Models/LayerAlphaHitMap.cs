using System.Runtime.CompilerServices;

namespace OledShield.Models;

/// <summary>
/// Compact downscaled alpha hit-map for a single mask layer enabling O(1) cursor hit-testing
/// strictly against the layer's actual PNG alpha silhouette (not its transparent bounding box).
/// </summary>
public sealed class LayerAlphaHitMap
{
    private readonly byte[] _alphaGrid;

    public LayerAlphaHitMap(
        int monitorOffsetX,
        int monitorOffsetY,
        int scaledWidthPx,
        int scaledHeightPx,
        int gridWidth,
        int gridHeight,
        byte[] alphaGrid)
    {
        MonitorOffsetX = monitorOffsetX;
        MonitorOffsetY = monitorOffsetY;
        ScaledWidthPx = Math.Max(1, scaledWidthPx);
        ScaledHeightPx = Math.Max(1, scaledHeightPx);
        GridWidth = Math.Max(1, gridWidth);
        GridHeight = Math.Max(1, gridHeight);
        _alphaGrid = alphaGrid ?? throw new ArgumentNullException(nameof(alphaGrid));
    }

    public int MonitorOffsetX { get; }
    public int MonitorOffsetY { get; }
    public int ScaledWidthPx { get; }
    public int ScaledHeightPx { get; }
    public int GridWidth { get; }
    public int GridHeight { get; }

    public PixelRect MonitorBounds
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(MonitorOffsetX, MonitorOffsetY, MonitorOffsetX + ScaledWidthPx, MonitorOffsetY + ScaledHeightPx);
    }

    /// <summary>
    /// Returns true if the monitor-local physical pixel coordinate falls on an opaque/semi-opaque mask pixel.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContainsMonitorPoint(int monitorLocalX, int monitorLocalY, byte alphaThreshold = 12)
    {
        int relX = monitorLocalX - MonitorOffsetX;
        int relY = monitorLocalY - MonitorOffsetY;
        if ((uint)relX >= (uint)ScaledWidthPx || (uint)relY >= (uint)ScaledHeightPx)
        {
            return false;
        }

        int gx = (int)((long)relX * GridWidth / ScaledWidthPx);
        int gy = (int)((long)relY * GridHeight / ScaledHeightPx);
        if ((uint)gx >= (uint)GridWidth || (uint)gy >= (uint)GridHeight)
        {
            return false;
        }

        return _alphaGrid[(gy * GridWidth) + gx] >= alphaThreshold;
    }
}
