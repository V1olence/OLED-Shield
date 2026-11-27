namespace OledHelper.Models;

/// <summary>
/// Represents a physical display monitor in Per-Monitor DPI V2 virtual desktop pixel coordinates.
/// </summary>
public sealed record MonitorDescriptor(
    string DeviceName,
    string FriendlyName,
    int Left,
    int Top,
    int Width,
    int Height,
    bool IsPrimary,
    uint DpiX,
    uint DpiY)
{
    public int Right => Left + Width;
    public int Bottom => Top + Height;
    public int ScalePercent => (int)Math.Round(DpiX * 100.0 / 96.0);

    public string DisplayLabel =>
        $"{FriendlyName} ({Width}×{Height} @ {ScalePercent}%){(IsPrimary ? " [Primary]" : string.Empty)} — {DeviceName}";
}
