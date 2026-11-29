using System.Buffers;
using System.IO;
using OledHelper.Abstractions;
using OledHelper.Models;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.WIC;
using PixelFormat = Vortice.WIC.PixelFormat;

namespace OledHelper.Infrastructure;

/// <summary>
/// Decodes PNG/image files via WIC directly from non-locking <see cref="FileStream"/>s into GPU
/// <see cref="ID2D1Bitmap1"/> textures with zero Large Object Heap (LOH) allocations and zero file locking.
/// </summary>
public sealed class WicMaskSource : IMaskSource
{
    private bool _disposed;

    public MaskImageInfo InspectImage(string filePath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Mask image file was not found: '{fullPath}'.", fullPath);
        }

        // CacheOnDemand reads only the PNG header metadata without loading image bytes into RAM.
        using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096);
        using var wicFactory = new IWICImagingFactory();
        using IWICBitmapDecoder decoder = wicFactory.CreateDecoderFromStream(stream, DecodeOptions.CacheOnDemand);
        using IWICBitmapFrameDecode frame = decoder.GetFrame(0);

        int width = (int)frame.Size.Width;
        int height = (int)frame.Size.Height;
        if (width <= 0 || height <= 0)
        {
            throw new InvalidDataException($"Mask image '{fullPath}' has invalid dimensions ({width}x{height}).");
        }

        bool hasAlpha = SupportsAlphaChannel(wicFactory, frame);
        return new MaskImageInfo(fullPath, width, height, hasAlpha);
    }

    public ID2D1Bitmap1 LoadGpuBitmap(
        ID2D1DeviceContext d2dContext,
        string filePath,
        out MaskImageInfo imageInfo)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(d2dContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Mask image file was not found: '{fullPath}'.", fullPath);
        }

        using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 16384);
        using var wicFactory = new IWICImagingFactory();
        using IWICBitmapDecoder decoder = wicFactory.CreateDecoderFromStream(stream, DecodeOptions.CacheOnDemand);
        using IWICBitmapFrameDecode frame = decoder.GetFrame(0);

        int width = (int)frame.Size.Width;
        int height = (int)frame.Size.Height;
        if (width <= 0 || height <= 0)
        {
            throw new InvalidDataException($"Mask image '{fullPath}' has invalid dimensions ({width}x{height}).");
        }

        bool hasAlpha = SupportsAlphaChannel(wicFactory, frame);
        imageInfo = new MaskImageInfo(fullPath, width, height, hasAlpha);

        using IWICFormatConverter converter = wicFactory.CreateFormatConverter();
        converter.Initialize(
            frame,
            PixelFormat.Format32bppPBGRA,
            BitmapDitherType.None,
            null,
            0.0,
            BitmapPaletteType.Custom);

        var bitmapProps = new BitmapProperties1(
            new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            96f,
            96f,
            BitmapOptions.None);

        // Streams straight from FileStream -> WIC -> GPU texture; FileStream closes immediately upon return.
        return d2dContext.CreateBitmapFromWicBitmap(converter, bitmapProps);
    }

    public LayerAlphaHitMap BuildAlphaHitMap(
        string filePath,
        int monitorOffsetX,
        int monitorOffsetY,
        int scaledWidthPx,
        int scaledHeightPx,
        int maxGridDimension = 256)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Mask image file was not found: '{fullPath}'.", fullPath);
        }

        using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 8192);
        using var wicFactory = new IWICImagingFactory();
        using IWICBitmapDecoder decoder = wicFactory.CreateDecoderFromStream(stream, DecodeOptions.CacheOnDemand);
        using IWICBitmapFrameDecode frame = decoder.GetFrame(0);

        int srcW = Math.Max(1, (int)frame.Size.Width);
        int srcH = Math.Max(1, (int)frame.Size.Height);
        int maxDim = Math.Max(16, maxGridDimension);

        double scale = Math.Min(1.0, maxDim / (double)Math.Max(srcW, srcH));
        int gridW = Math.Max(1, (int)Math.Round(srcW * scale));
        int gridH = Math.Max(1, (int)Math.Round(srcH * scale));

        using IWICBitmapScaler scaler = wicFactory.CreateBitmapScaler();
        scaler.Initialize(frame, (uint)gridW, (uint)gridH, Vortice.WIC.BitmapInterpolationMode.Linear);

        using IWICFormatConverter converter = wicFactory.CreateFormatConverter();
        converter.Initialize(
            scaler,
            PixelFormat.Format32bppBGRA,
            BitmapDitherType.None,
            null,
            0.0,
            BitmapPaletteType.Custom);

        int stride = gridW * 4;
        int byteLen = stride * gridH;
        byte[] rentedBgra = ArrayPool<byte>.Shared.Rent(byteLen);
        try
        {
            converter.CopyPixels((uint)stride, rentedBgra.AsSpan(0, byteLen));

            byte[] alphaGrid = new byte[gridW * gridH];
            for (int i = 0; i < alphaGrid.Length; i++)
            {
                alphaGrid[i] = rentedBgra[(i * 4) + 3];
            }

            return new LayerAlphaHitMap(
                monitorOffsetX,
                monitorOffsetY,
                Math.Max(1, scaledWidthPx),
                Math.Max(1, scaledHeightPx),
                gridW,
                gridH,
                alphaGrid);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedBgra);
        }
    }

    private static bool SupportsAlphaChannel(IWICImagingFactory wicFactory, IWICBitmapFrameDecode frame)
    {
        Guid formatGuid = frame.PixelFormat;

        if (formatGuid == PixelFormat.Format32bppBGRA ||
            formatGuid == PixelFormat.Format32bppPBGRA ||
            formatGuid == PixelFormat.Format32bppRGBA ||
            formatGuid == PixelFormat.Format32bppPRGBA ||
            formatGuid == PixelFormat.Format64bppRGBA ||
            formatGuid == PixelFormat.Format64bppPRGBA ||
            formatGuid == PixelFormat.Format64bppBGRA ||
            formatGuid == PixelFormat.Format64bppPBGRA ||
            formatGuid == PixelFormat.Format16bppBGRA5551)
        {
            return true;
        }

        if (formatGuid == PixelFormat.Format1bppIndexed ||
            formatGuid == PixelFormat.Format2bppIndexed ||
            formatGuid == PixelFormat.Format4bppIndexed ||
            formatGuid == PixelFormat.Format8bppIndexed)
        {
            try
            {
                using IWICPalette palette = wicFactory.CreatePalette();
                frame.CopyPalette(palette);
                if (palette.HasAlpha())
                {
                    return true;
                }
            }
            catch
            {
                // Ignore if frame has no palette.
            }
        }

        try
        {
            using IWICComponentInfo info = wicFactory.CreateComponentInfo(formatGuid);
            using IWICPixelFormatInfo2? pixelInfo2 = info.QueryInterfaceOrNull<IWICPixelFormatInfo2>();
            if (pixelInfo2 is not null)
            {
                return pixelInfo2.SupportsTransparency();
            }
        }
        catch
        {
            // Fallback conservatively to false (luminance mode) if format metadata is unavailable.
        }

        return false;
    }

    public void Dispose()
    {
        _disposed = true;
    }
}
