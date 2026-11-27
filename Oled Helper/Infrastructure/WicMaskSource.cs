using System.IO;
using OledHelper.Abstractions;
using OledHelper.Models;
using Vortice.WIC;

namespace OledHelper.Infrastructure;

/// <summary>
/// Loads external PNG/image masks via Windows Imaging Component (WIC) and normalizes them into
/// pure-black (#000000) premultiplied BGRA8 alpha buffers for SDR/HDR-safe OLED dimming.
/// </summary>
public sealed class WicMaskSource : IMaskSource
{
    private readonly object _watchLock = new();
    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private string? _watchedFullPath;
    private bool _disposed;

    public event EventHandler<string>? MaskFileChanged;

    public MaskBuffer LoadFromFile(string filePath, MaskChannelMode channelMode)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Mask image file was not found: '{fullPath}'.", fullPath);
        }

        // Read into memory with FileShare.ReadWrite so external image editors never hit file locks.
        byte[] encodedBytes = File.ReadAllBytes(fullPath);
        using var memoryStream = new MemoryStream(encodedBytes, writable: false);

        using var wicFactory = new IWICImagingFactory();
        using IWICBitmapDecoder decoder = wicFactory.CreateDecoderFromStream(memoryStream, DecodeOptions.CacheOnLoad);
        using IWICBitmapFrameDecode frame = decoder.GetFrame(0);

        int width = (int)frame.Size.Width;
        int height = (int)frame.Size.Height;
        if (width <= 0 || height <= 0)
        {
            throw new InvalidDataException($"Mask image '{fullPath}' has invalid dimensions ({width}x{height}).");
        }

        using IWICFormatConverter converter = wicFactory.CreateFormatConverter();
        converter.Initialize(
            frame,
            PixelFormat.Format32bppBGRA,
            BitmapDitherType.None,
            null,
            0.0,
            BitmapPaletteType.Custom);

        int stride = checked(width * 4);
        byte[] pixelBuffer = new byte[checked(stride * height)];
        converter.CopyPixels((uint)stride, pixelBuffer);

        MaskChannelMode resolvedMode = ResolveChannelMode(pixelBuffer, channelMode);
        NormalizeToPureBlackPremultipliedAlpha(pixelBuffer, resolvedMode);

        return new MaskBuffer(width, height, pixelBuffer, fullPath, resolvedMode);
    }

    public void WatchFile(string? filePath, bool enable)
    {
        lock (_watchLock)
        {
            TearDownWatcherUnsafe();

            if (_disposed || !enable || string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(filePath);
            }
            catch
            {
                return;
            }

            string? directory = Path.GetDirectoryName(fullPath);
            string fileName = Path.GetFileName(fullPath);
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(fileName) || !Directory.Exists(directory))
            {
                return;
            }

            _watchedFullPath = fullPath;
            _debounceTimer = new Timer(OnDebouncedFileChange, fullPath, Timeout.Infinite, Timeout.Infinite);

            _watcher = new FileSystemWatcher(directory, fileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                EnableRaisingEvents = true
            };

            _watcher.Changed += OnWatcherEvent;
            _watcher.Created += OnWatcherEvent;
            _watcher.Renamed += OnWatcherRenamed;
        }
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e)
    {
        lock (_watchLock)
        {
            _debounceTimer?.Change(180, Timeout.Infinite);
        }
    }

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        lock (_watchLock)
        {
            if (_watchedFullPath is not null &&
                string.Equals(e.FullPath, _watchedFullPath, StringComparison.OrdinalIgnoreCase))
            {
                _debounceTimer?.Change(180, Timeout.Infinite);
            }
        }
    }

    private void OnDebouncedFileChange(object? state)
    {
        if (state is string path && File.Exists(path))
        {
            MaskFileChanged?.Invoke(this, path);
        }
    }

    private static MaskChannelMode ResolveChannelMode(ReadOnlySpan<byte> bgraPixels, MaskChannelMode requested)
    {
        if (requested != MaskChannelMode.Auto)
        {
            return requested;
        }

        // If any pixel has alpha < 255, treat as an explicit alpha-channel mask;
        // otherwise treat opaque RGB/grayscale images as a luminance matte (white = dim, black = untouched).
        for (int i = 3; i < bgraPixels.Length; i += 4)
        {
            if (bgraPixels[i] < 255)
            {
                return MaskChannelMode.AlphaChannel;
            }
        }

        return MaskChannelMode.LuminanceWhiteDims;
    }

    private static void NormalizeToPureBlackPremultipliedAlpha(Span<byte> bgraPixels, MaskChannelMode mode)
    {
        for (int i = 0; i < bgraPixels.Length; i += 4)
        {
            byte b = bgraPixels[i];
            byte g = bgraPixels[i + 1];
            byte r = bgraPixels[i + 2];
            byte a = bgraPixels[i + 3];

            byte maskAlpha = mode switch
            {
                MaskChannelMode.AlphaChannel => a,
                MaskChannelMode.LuminanceWhiteDims => ComputeModulatedLuminance(r, g, b, a, invert: false),
                MaskChannelMode.LuminanceBlackDims => ComputeModulatedLuminance(r, g, b, a, invert: true),
                _ => a
            };

            // Pure black (#000000) premultiplied RGB: (0 * alpha = 0).
            bgraPixels[i] = 0;
            bgraPixels[i + 1] = 0;
            bgraPixels[i + 2] = 0;
            bgraPixels[i + 3] = maskAlpha;
        }
    }

    private static byte ComputeModulatedLuminance(byte r, byte g, byte b, byte a, bool invert)
    {
        // Rec.709 luminance coefficients in fixed-point [0..256]: 0.2126*R + 0.7152*G + 0.0722*B
        int lum = (r * 54 + g * 183 + b * 19 + 128) >> 8;
        if (invert)
        {
            lum = 255 - lum;
        }

        return (byte)((lum * a + 127) / 255);
    }

    private void TearDownWatcherUnsafe()
    {
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnWatcherEvent;
            _watcher.Created -= OnWatcherEvent;
            _watcher.Renamed -= OnWatcherRenamed;
            _watcher.Dispose();
            _watcher = null;
        }

        _debounceTimer?.Dispose();
        _debounceTimer = null;
        _watchedFullPath = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        lock (_watchLock)
        {
            _disposed = true;
            TearDownWatcherUnsafe();
        }
    }
}
