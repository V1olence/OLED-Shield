using OledHelper.Models;

namespace OledHelper.Abstractions;

/// <summary>
/// Provides decoded pure-black alpha masks from external files (Phase 1) or live editor surfaces (Phase 3).
/// </summary>
public interface IMaskSource : IDisposable
{
    /// <summary>
    /// Raised when the watched external mask file is modified on disk.
    /// </summary>
    event EventHandler<string>? MaskFileChanged;

    /// <summary>
    /// Decodes an image file (PNG with alpha or grayscale luminance map) into a normalized pure-black premultiplied BGRA8 buffer.
    /// </summary>
    MaskBuffer LoadFromFile(string filePath, MaskChannelMode channelMode);

    /// <summary>
    /// Enables or disables automatic filesystem change notifications for the active mask file.
    /// </summary>
    void WatchFile(string? filePath, bool enable);
}
