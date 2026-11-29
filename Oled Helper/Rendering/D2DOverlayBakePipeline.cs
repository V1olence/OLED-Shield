using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using OledShield.Abstractions;
using OledShield.Models;
using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using BorderMode = Vortice.Direct2D1.BorderMode;
using CompositeMode = Vortice.Direct2D1.CompositeMode;
using InterpolationMode = Vortice.Direct2D1.InterpolationMode;

namespace OledShield.Rendering;

/// <summary>
/// Dedicated offscreen GPU composition and outward edge-feathering bake pipeline.
/// - Reuses per-layer <see cref="ID2D1Bitmap1"/> and <see cref="ID2D1Effect"/> graphs across live Edit Mode frames
///   with zero per-frame disk I/O syscalls or COM allocations.
/// - Deterministically disposes 100% of intermediate bitmaps, effects, and encoders upon <see cref="ReleaseIntermediateResources"/>.
/// </summary>
public sealed class D2DOverlayBakePipeline : IOverlayBakePipeline
{
    private sealed class LayerEffectChain : IDisposable
    {
        private readonly ID2D1DeviceContext _context;

        public ID2D1Effect? Normalize;
        public ID2D1Effect? Translate;
        public ID2D1Effect? CoreStencil;
        public ID2D1Effect? Dilate;
        public ID2D1Effect? Blur;
        public ID2D1Effect? Curve;
        public ID2D1Effect? ValueComposite;
        public ID2D1Effect? EraseComposite;
        public ID2D1Effect? DimScale;

        public LayerEffectChain(ID2D1DeviceContext context)
        {
            _context = context;
        }

        public ID2D1Effect Ensure(ref ID2D1Effect? slot, Guid effectGuid) =>
            slot ??= new ID2D1Effect(_context.CreateEffect(effectGuid));

        public void ClearBitmapBinding()
        {
            Normalize?.SetInput(0, null, true);
        }

        public void Dispose()
        {
            ClearSingleInput(ref DimScale);
            ClearDualInput(ref EraseComposite);
            ClearDualInput(ref ValueComposite);
            ClearSingleInput(ref Curve);
            ClearSingleInput(ref Blur);
            ClearSingleInput(ref Dilate);
            ClearSingleInput(ref CoreStencil);
            ClearSingleInput(ref Translate);
            ClearSingleInput(ref Normalize);
        }

        private static void ClearSingleInput(ref ID2D1Effect? effect)
        {
            if (effect is null) return;
            try { effect.SetInput(0, null, true); } catch { /* Best effort */ }
            effect.Dispose();
            effect = null;
        }

        private static void ClearDualInput(ref ID2D1Effect? effect)
        {
            if (effect is null) return;
            try
            {
                effect.SetInput(0, null, true);
                effect.SetInput(1, null, true);
            }
            catch
            {
                // Best effort
            }
            effect.Dispose();
            effect = null;
        }
    }

    private sealed class CachedGpuLayerEntry : IDisposable
    {
        public required string StoredPathKey { get; init; }
        public required string FullPath { get; init; }
        public required DateTime LastWriteUtc { get; init; }
        public required MaskImageInfo ImageInfo { get; init; }
        public required MaskChannelMode AutoResolvedChannelMode { get; init; }
        public required ID2D1Bitmap1 Bitmap { get; init; }
        public required LayerEffectChain Effects { get; init; }

        public void Dispose()
        {
            Effects.Dispose();
            Bitmap.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2DMatrix5x4
    {
        public float M11, M12, M13, M14;
        public float M21, M22, M23, M24;
        public float M31, M32, M33, M34;
        public float M41, M42, M43, M44;
        public float M51, M52, M53, M54;
    }

    private readonly Dictionary<Guid, CachedGpuLayerEntry> _editLayerCache = [];
    private LayerEffectChain? _singleLayerScratchChain;

    private ID3D11Device? _d3dDevice;
    private ID2D1Device? _d2dDevice;
    private ID2D1DeviceContext? _d2dContext;
    private bool _disposed;

    public int LoadedEditLayerBitmapCount => _editLayerCache.Count;

    public void AttachDevices(ID3D11Device d3dDevice, ID2D1Device d2dDevice, ID2D1DeviceContext d2dContext)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ReleaseIntermediateResources();
        _d3dDevice = d3dDevice ?? throw new ArgumentNullException(nameof(d3dDevice));
        _d2dDevice = d2dDevice ?? throw new ArgumentNullException(nameof(d2dDevice));
        _d2dContext = d2dContext ?? throw new ArgumentNullException(nameof(d2dContext));
    }

    public void DetachDevices()
    {
        ReleaseIntermediateResources();
        _d2dContext = null;
        _d2dDevice = null;
        _d3dDevice = null;
    }

    public void InvalidateLayerBitmap(Guid layerId)
    {
        if (_editLayerCache.Remove(layerId, out CachedGpuLayerEntry? removed))
        {
            removed.Dispose();
        }
    }

    public void ReleaseIntermediateResources()
    {
        if (_d2dContext is not null)
        {
            _d2dContext.Target = null;
        }

        _singleLayerScratchChain?.Dispose();
        _singleLayerScratchChain = null;

        foreach (CachedGpuLayerEntry entry in _editLayerCache.Values)
        {
            entry.Dispose();
        }
        _editLayerCache.Clear();
    }

    public OffscreenBakeResult BakeToOffscreenTexture(
        DimmingProfile profile,
        int monitorWidth,
        int monitorHeight,
        IMaskSource maskSource,
        Func<string, string>? resolveMaskPath,
        string? outputBakedPngPath,
        List<string> warnings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(maskSource);

        if (_d3dDevice is null || _d2dDevice is null || _d2dContext is null)
        {
            return new OffscreenBakeResult(null, PixelRect.Empty, Result.Ok, HasContent: false);
        }

        if (!HasAnyEnabledLayer(profile.Layers))
        {
            ReleaseIntermediateResources();
            maskSource.TrimCache();
            return new OffscreenBakeResult(null, PixelRect.Empty, Result.Ok, HasContent: false);
        }

        ID3D11Texture2D? bakedTex = null;
        try
        {
            PreloadLayerBitmaps(profile.Layers, maskSource, resolveMaskPath, warnings, verifyDiskTimestamp: true);

            if (!TryComputeUnionBounds(profile, monitorWidth, monitorHeight, out PixelRect unionBounds))
            {
                return new OffscreenBakeResult(null, PixelRect.Empty, Result.Ok, HasContent: false);
            }

            var texDesc = new Texture2DDescription
            {
                Width = (uint)unionBounds.Width,
                Height = (uint)unionBounds.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None
            };

            bakedTex = _d3dDevice.CreateTexture2D(texDesc);
            using IDXGISurface tempDxgi = bakedTex.QueryInterface<IDXGISurface>();
            var targetProps = new BitmapProperties1(
                new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                96f,
                96f,
                BitmapOptions.Target);

            using ID2D1Bitmap1 tempTargetBmp = _d2dContext.CreateBitmapFromDxgiSurface(tempDxgi, targetProps);
            _d2dContext.Target = tempTargetBmp;
            _d2dContext.BeginDraw();
            _d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));

            ComposeLayersCore(
                profile,
                monitorWidth,
                monitorHeight,
                maskSource,
                resolveMaskPath,
                warnings,
                masterMultiplier: 1f,
                originOffsetX: -unionBounds.Left,
                originOffsetY: -unionBounds.Top);

            Result hr = _d2dContext.EndDraw();
            _d2dContext.Target = null;
            if (hr.Failure)
            {
                bakedTex.Dispose();
                bakedTex = null;
                return new OffscreenBakeResult(null, PixelRect.Empty, hr, HasContent: false);
            }

            if (!string.IsNullOrWhiteSpace(outputBakedPngPath))
            {
                SaveBitmapToPng(tempTargetBmp, unionBounds.Width, unionBounds.Height, outputBakedPngPath, warnings);
            }

            ID3D11Texture2D resultTex = bakedTex;
            bakedTex = null;
            return new OffscreenBakeResult(resultTex, unionBounds, Result.Ok, HasContent: true);
        }
        finally
        {
            if (_d2dContext is not null)
            {
                _d2dContext.Target = null;
            }
            bakedTex?.Dispose();
            ReleaseIntermediateResources();
            maskSource.TrimCache();
        }
    }

    public Result ComposeEditPreviewOntoTarget(
        ID2D1Bitmap1 targetBitmap,
        DimmingProfile workingProfile,
        int monitorWidth,
        int monitorHeight,
        IMaskSource maskSource,
        Func<string, string>? resolveMaskPath,
        float masterOpacityMultiplier,
        List<string> warnings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_d2dContext is null)
        {
            return Result.Ok;
        }

        PruneStaleEditCacheEntries(workingProfile.Layers);

        bool hasEnabled = masterOpacityMultiplier > 0.0001f && HasAnyEnabledLayer(workingProfile.Layers);
        if (hasEnabled)
        {
            PreloadLayerBitmaps(workingProfile.Layers, maskSource, resolveMaskPath, warnings, verifyDiskTimestamp: false);
        }

        _d2dContext.Target = targetBitmap;
        _d2dContext.BeginDraw();
        _d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));

        if (hasEnabled)
        {
            ComposeLayersCore(
                workingProfile,
                monitorWidth,
                monitorHeight,
                maskSource,
                resolveMaskPath,
                warnings,
                masterOpacityMultiplier,
                originOffsetX: 0,
                originOffsetY: 0);
        }

        Result endHr = _d2dContext.EndDraw();
        _d2dContext.Target = null;
        return endHr;
    }

    public Result RenderSingleLayerOntoTarget(
        ID2D1Bitmap1 targetBitmap,
        ID2D1Bitmap1 sourceBitmap,
        float scaleX,
        float scaleY,
        float drawOffsetX,
        float drawOffsetY,
        MaskChannelMode channelMode,
        float effectiveDimming,
        int scaledFeatherSizePx,
        float featherStrength)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_d2dContext is null)
        {
            return Result.Ok;
        }

        _singleLayerScratchChain ??= new LayerEffectChain(_d2dContext);

        _d2dContext.Target = targetBitmap;
        _d2dContext.BeginDraw();
        _d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));

        DrawSingleLayerEffectGraph(
            _singleLayerScratchChain,
            sourceBitmap,
            scaleX,
            scaleY,
            drawOffsetX,
            drawOffsetY,
            channelMode,
            effectiveDimming,
            scaledFeatherSizePx,
            featherStrength,
            overwriteLowerLayers: false);

        Result drawHr = _d2dContext.EndDraw();
        _d2dContext.Target = null;
        _singleLayerScratchChain.ClearBitmapBinding();
        return drawHr;
    }

    private static bool HasAnyEnabledLayer(List<MaskRegionLayer> layers)
    {
        for (int i = 0; i < layers.Count; i++)
        {
            MaskRegionLayer l = layers[i];
            if (l.IsEnabled && !string.IsNullOrWhiteSpace(l.PngFilePath))
            {
                return true;
            }
        }
        return false;
    }

    private void PreloadLayerBitmaps(
        List<MaskRegionLayer> layers,
        IMaskSource maskSource,
        Func<string, string>? resolveMaskPath,
        List<string> warnings,
        bool verifyDiskTimestamp)
    {
        for (int i = 0; i < layers.Count; i++)
        {
            MaskRegionLayer layer = layers[i];
            if (!layer.IsEnabled || string.IsNullOrWhiteSpace(layer.PngFilePath))
            {
                continue;
            }

            _ = GetOrLoadLayerBitmap(
                layer,
                maskSource,
                resolveMaskPath,
                warnings,
                allowGpuHistogram: true,
                verifyDiskTimestamp: verifyDiskTimestamp);
        }
    }

    private bool TryComputeUnionBounds(
        DimmingProfile profile,
        int monitorWidth,
        int monitorHeight,
        out PixelRect unionBounds)
    {
        PixelRect acc = PixelRect.Empty;
        List<MaskRegionLayer> layers = profile.Layers;

        for (int i = 0; i < layers.Count; i++)
        {
            MaskRegionLayer layer = layers[i];
            if (!layer.IsEnabled || string.IsNullOrWhiteSpace(layer.PngFilePath))
            {
                continue;
            }

            float effDim = (float)layer.ResolveEffectiveDimming(profile.GlobalDimmingStrength);
            if (effDim <= 0.0005f || !_editLayerCache.TryGetValue(layer.Id, out CachedGpuLayerEntry? gpuLayer))
            {
                continue;
            }

            (float scaleX, float scaleY, float uniformScale) = layer.ComputeScaleForMonitor(monitorWidth, monitorHeight);
            float scaledOffsetX = layer.OffsetX * scaleX;
            float scaledOffsetY = layer.OffsetY * scaleY;
            float scaledW = gpuLayer.ImageInfo.Width * scaleX;
            float scaledH = gpuLayer.ImageInfo.Height * scaleY;

            int baseFeatherSize = layer.ResolveEffectiveFeatherSize(profile.GlobalFeatherSizePx);
            int scaledFeatherSize = (int)MathF.Round(baseFeatherSize * uniformScale);
            float featherStrength = (float)layer.ResolveEffectiveFeatherStrength(profile.GlobalFeatherStrength);
            int pad = (scaledFeatherSize > 0 && featherStrength > 0.005f)
                ? (int)MathF.Ceiling(scaledFeatherSize * 2.5f) + 4
                : 0;

            var layerRect = new PixelRect(
                (int)MathF.Floor(scaledOffsetX) - pad,
                (int)MathF.Floor(scaledOffsetY) - pad,
                (int)MathF.Ceiling(scaledOffsetX + scaledW) + pad,
                (int)MathF.Ceiling(scaledOffsetY + scaledH) + pad).Clamp(monitorWidth, monitorHeight);

            if (!layerRect.IsEmpty)
            {
                acc = acc.Union(layerRect);
            }
        }

        unionBounds = acc;
        return !acc.IsEmpty;
    }

    private void ComposeLayersCore(
        DimmingProfile profile,
        int monitorWidth,
        int monitorHeight,
        IMaskSource maskSource,
        Func<string, string>? resolveMaskPath,
        List<string> warnings,
        float masterMultiplier,
        int originOffsetX,
        int originOffsetY)
    {
        if (_d2dContext is null)
        {
            return;
        }

        List<MaskRegionLayer> layers = profile.Layers;
        bool hasAnyLayerBelow = false;

        // Iterate bottom-to-top so index 0 (top of the UI layer list) is drawn last and strictly wins on top.
        for (int i = layers.Count - 1; i >= 0; i--)
        {
            MaskRegionLayer layer = layers[i];
            if (!layer.IsEnabled || string.IsNullOrWhiteSpace(layer.PngFilePath))
            {
                continue;
            }

            float effectiveDimming = (float)layer.ResolveEffectiveDimming(profile.GlobalDimmingStrength) * masterMultiplier;
            if (!hasAnyLayerBelow && effectiveDimming <= 0.0005f)
            {
                continue;
            }

            if (!_editLayerCache.TryGetValue(layer.Id, out CachedGpuLayerEntry? gpuLayer))
            {
                continue;
            }

            layer.CachedImageWidth = gpuLayer.ImageInfo.Width;
            layer.CachedImageHeight = gpuLayer.ImageInfo.Height;

            MaskChannelMode resolvedChannelMode = layer.ChannelMode == MaskChannelMode.Auto
                ? gpuLayer.AutoResolvedChannelMode
                : layer.ChannelMode;

            (float scaleX, float scaleY, float uniformScale) = layer.ComputeScaleForMonitor(monitorWidth, monitorHeight);
            float scaledOffsetX = (layer.OffsetX * scaleX) + originOffsetX;
            float scaledOffsetY = (layer.OffsetY * scaleY) + originOffsetY;

            int baseFeatherSizePx = layer.ResolveEffectiveFeatherSize(profile.GlobalFeatherSizePx);
            int scaledFeatherSizePx = (int)MathF.Round(baseFeatherSizePx * uniformScale);
            float featherStrength = (float)layer.ResolveEffectiveFeatherStrength(profile.GlobalFeatherStrength);

            DrawSingleLayerEffectGraph(
                gpuLayer.Effects,
                gpuLayer.Bitmap,
                scaleX,
                scaleY,
                scaledOffsetX,
                scaledOffsetY,
                resolvedChannelMode,
                effectiveDimming,
                scaledFeatherSizePx,
                featherStrength,
                overwriteLowerLayers: hasAnyLayerBelow);

            if (effectiveDimming > 0.0005f)
            {
                hasAnyLayerBelow = true;
            }
        }
    }

    private void DrawSingleLayerEffectGraph(
        LayerEffectChain chain,
        ID2D1Bitmap1 sourceBitmap,
        float scaleX,
        float scaleY,
        float scaledOffsetX,
        float scaledOffsetY,
        MaskChannelMode channelMode,
        float effectiveDimming,
        int featherSizePx,
        float featherStrength,
        bool overwriteLowerLayers)
    {
        if (_d2dContext is null)
        {
            return;
        }

        bool useFeather = featherSizePx > 0 && featherStrength > 0.005f;
        bool isScaled = MathF.Abs(scaleX - 1f) > 0.001f || MathF.Abs(scaleY - 1f) > 0.001f;
        float clampedDimming = Math.Clamp(effectiveDimming, 0f, 1f);

        D2DMatrix5x4 normMatrix = BuildPureBlackAlphaMatrix(channelMode, gain: 1f);

        ID2D1Effect normalizeEffect = chain.Ensure(ref chain.Normalize, EffectGuids.ColorMatrix);
        normalizeEffect.SetInput(0, sourceBitmap, true);
        SetEffectProp(normalizeEffect, (uint)ColorMatrixProperties.ColorMatrix, normMatrix);
        SetEffectProp(normalizeEffect, (uint)ColorMatrixProperties.AlphaMode, (uint)ColorMatrixAlphaMode.Premultiplied);
        SetEffectProp(normalizeEffect, (uint)ColorMatrixProperties.ClampOutput, 1);

        Matrix3x2 layerTransform = Matrix3x2.CreateScale(scaleX, scaleY) * Matrix3x2.CreateTranslation(scaledOffsetX, scaledOffsetY);
        AffineTransform2DInterpolationMode transformInterp = isScaled
            ? AffineTransform2DInterpolationMode.HighQualityCubic
            : AffineTransform2DInterpolationMode.Linear;

        ID2D1Effect translateEffect = chain.Ensure(ref chain.Translate, EffectGuids.AffineTransform2D);
        translateEffect.SetInputEffect(0, normalizeEffect);
        SetEffectProp(translateEffect, (uint)AffineTransform2DProperties.TransformMatrix, layerTransform);
        SetEffectProp(translateEffect, (uint)AffineTransform2DProperties.BorderMode, (uint)BorderMode.Soft);
        SetEffectProp(translateEffect, (uint)AffineTransform2DProperties.InterpolationMode, (uint)transformInterp);

        ID2D1Effect? coreStencilEffect = null;
        if (overwriteLowerLayers)
        {
            coreStencilEffect = chain.Ensure(ref chain.CoreStencil, EffectGuids.LinearTransfer);
            coreStencilEffect.SetInputEffect(0, translateEffect);
            SetEffectProp(coreStencilEffect, (uint)LinearTransferProperties.RedDisable, 1);
            SetEffectProp(coreStencilEffect, (uint)LinearTransferProperties.GreenDisable, 1);
            SetEffectProp(coreStencilEffect, (uint)LinearTransferProperties.BlueDisable, 1);
            SetEffectProp(coreStencilEffect, (uint)LinearTransferProperties.AlphaYIntercept, 0f);
            SetEffectProp(coreStencilEffect, (uint)LinearTransferProperties.AlphaSlope, 20f);
            SetEffectProp(coreStencilEffect, (uint)LinearTransferProperties.ClampOutput, 1);
        }

        ID2D1Effect unscaledLayerValueNode = translateEffect;
        ID2D1Effect? eraseMaskNode = coreStencilEffect;

        if (useFeather)
        {
            int dilateRadius = Math.Clamp((int)MathF.Round(featherSizePx * (0.12f + 0.30f * featherStrength)), 1, 48);
            uint kernelDim = (uint)((dilateRadius * 2) + 1);

            ID2D1Effect dilateEffect = chain.Ensure(ref chain.Dilate, EffectGuids.Morphology);
            dilateEffect.SetInputEffect(0, translateEffect);
            SetEffectProp(dilateEffect, (uint)MorphologyProperties.Mode, (uint)MorphologyMode.Dilate);
            SetEffectProp(dilateEffect, (uint)MorphologyProperties.Width, kernelDim);
            SetEffectProp(dilateEffect, (uint)MorphologyProperties.Height, kernelDim);

            float sigma = MathF.Max(0.6f, featherSizePx / 2.5f);
            ID2D1Effect blurEffect = chain.Ensure(ref chain.Blur, EffectGuids.GaussianBlur);
            blurEffect.SetInputEffect(0, dilateEffect);
            SetEffectProp(blurEffect, (uint)GaussianBlurProperties.StandardDeviation, sigma);
            SetEffectProp(blurEffect, (uint)GaussianBlurProperties.BorderMode, (uint)BorderMode.Soft);
            SetEffectProp(blurEffect, (uint)GaussianBlurProperties.Optimization, (uint)GaussianBlurOptimization.Balanced);

            float alphaAmplitude = 0.20f + (1.40f * featherStrength);
            float alphaExponent = Math.Clamp(1.85f - (1.30f * featherStrength), 0.35f, 2.20f);

            ID2D1Effect curveEffect = chain.Ensure(ref chain.Curve, EffectGuids.GammaTransfer);
            curveEffect.SetInputEffect(0, blurEffect);
            SetEffectProp(curveEffect, (uint)GammaTransferProperties.RedDisable, 1);
            SetEffectProp(curveEffect, (uint)GammaTransferProperties.GreenDisable, 1);
            SetEffectProp(curveEffect, (uint)GammaTransferProperties.BlueDisable, 1);
            SetEffectProp(curveEffect, (uint)GammaTransferProperties.AlphaAmplitude, alphaAmplitude);
            SetEffectProp(curveEffect, (uint)GammaTransferProperties.AlphaExponent, alphaExponent);
            SetEffectProp(curveEffect, (uint)GammaTransferProperties.AlphaOffset, 0f);
            SetEffectProp(curveEffect, (uint)GammaTransferProperties.ClampOutput, 1);

            ID2D1Effect valueCompositeEffect = chain.Ensure(ref chain.ValueComposite, EffectGuids.Composite);
            valueCompositeEffect.SetInputEffect(0, curveEffect);
            valueCompositeEffect.SetInputEffect(1, translateEffect);
            SetEffectProp(valueCompositeEffect, (uint)CompositeProperties.Mode, (uint)CompositeMode.SourceOver);
            unscaledLayerValueNode = valueCompositeEffect;

            if (overwriteLowerLayers && coreStencilEffect is not null)
            {
                ID2D1Effect eraseCompositeEffect = chain.Ensure(ref chain.EraseComposite, EffectGuids.Composite);
                eraseCompositeEffect.SetInputEffect(0, curveEffect);
                eraseCompositeEffect.SetInputEffect(1, coreStencilEffect);
                SetEffectProp(eraseCompositeEffect, (uint)CompositeProperties.Mode, (uint)CompositeMode.SourceOver);
                eraseMaskNode = eraseCompositeEffect;
            }
        }

        if (overwriteLowerLayers && eraseMaskNode is not null)
        {
            using ID2D1Image eraseImage = eraseMaskNode.Output;
            _d2dContext.DrawImage(eraseImage, null, null, InterpolationMode.Linear, CompositeMode.DestinationOut);
        }

        if (clampedDimming > 0.0001f)
        {
            D2DMatrix5x4 dimMatrix = default;
            dimMatrix.M44 = clampedDimming;

            ID2D1Effect dimScaleEffect = chain.Ensure(ref chain.DimScale, EffectGuids.ColorMatrix);
            dimScaleEffect.SetInputEffect(0, unscaledLayerValueNode);
            SetEffectProp(dimScaleEffect, (uint)ColorMatrixProperties.ColorMatrix, dimMatrix);
            SetEffectProp(dimScaleEffect, (uint)ColorMatrixProperties.AlphaMode, (uint)ColorMatrixAlphaMode.Premultiplied);
            SetEffectProp(dimScaleEffect, (uint)ColorMatrixProperties.ClampOutput, 1);

            using ID2D1Image dimmedImage = dimScaleEffect.Output;
            CompositeMode writeMode = overwriteLowerLayers ? CompositeMode.Plus : CompositeMode.SourceOver;
            _d2dContext.DrawImage(dimmedImage, null, null, InterpolationMode.Linear, writeMode);
        }
    }

    private CachedGpuLayerEntry? GetOrLoadLayerBitmap(
        MaskRegionLayer layer,
        IMaskSource maskSource,
        Func<string, string>? resolveMaskPath,
        List<string> warnings,
        bool allowGpuHistogram,
        bool verifyDiskTimestamp)
    {
        if (_d2dContext is null)
        {
            return null;
        }

        // Fast hot-path for interactive Edit Mode dragging: zero disk/path syscalls when key matches!
        if (!verifyDiskTimestamp &&
            _editLayerCache.TryGetValue(layer.Id, out CachedGpuLayerEntry? hotEntry) &&
            string.Equals(hotEntry.StoredPathKey, layer.PngFilePath, StringComparison.Ordinal))
        {
            return hotEntry;
        }

        string resolvedPath = resolveMaskPath is not null
            ? resolveMaskPath(layer.PngFilePath)
            : layer.PngFilePath;

        try
        {
            string fullPath = Path.GetFullPath(resolvedPath);
            if (!File.Exists(fullPath))
            {
                warnings.Add($"Mask file not found: '{fullPath}'.");
                return null;
            }

            DateTime lastWrite = File.GetLastWriteTimeUtc(fullPath);
            if (_editLayerCache.TryGetValue(layer.Id, out CachedGpuLayerEntry? existing))
            {
                if (string.Equals(existing.FullPath, fullPath, StringComparison.OrdinalIgnoreCase) &&
                    existing.LastWriteUtc == lastWrite)
                {
                    return existing;
                }

                existing.Dispose();
                _editLayerCache.Remove(layer.Id);
            }

            // Note: DetectAutoChannelModeOnGpu temporarily switches _d2dContext.Target, so it must only run outside active BeginDraw!
            ID2D1Bitmap1 bitmap = maskSource.LoadGpuBitmap(_d2dContext, fullPath, out MaskImageInfo info);
            MaskChannelMode autoMode = (allowGpuHistogram && layer.ChannelMode == MaskChannelMode.Auto)
                ? DetectAutoChannelModeOnGpu(bitmap, info.HasAlphaChannel)
                : (info.HasAlphaChannel ? MaskChannelMode.AlphaChannel : MaskChannelMode.LuminanceWhiteDims);

            var created = new CachedGpuLayerEntry
            {
                StoredPathKey = layer.PngFilePath,
                FullPath = fullPath,
                LastWriteUtc = lastWrite,
                ImageInfo = info,
                AutoResolvedChannelMode = autoMode,
                Bitmap = bitmap,
                Effects = new LayerEffectChain(_d2dContext)
            };
            _editLayerCache[layer.Id] = created;
            return created;
        }
        catch (Exception ex)
        {
            warnings.Add($"Failed to load mask '{layer.Name}': {ex.Message}");
            return null;
        }
    }

    private void PruneStaleEditCacheEntries(List<MaskRegionLayer> activeLayers)
    {
        if (_editLayerCache.Count == 0)
        {
            return;
        }

        Span<Guid> staleIds = _editLayerCache.Count <= 64
            ? stackalloc Guid[_editLayerCache.Count]
            : new Guid[_editLayerCache.Count];
        int staleCount = 0;

        foreach (Guid cachedId in _editLayerCache.Keys)
        {
            bool found = false;
            for (int i = 0; i < activeLayers.Count; i++)
            {
                if (activeLayers[i].Id == cachedId)
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                staleIds[staleCount++] = cachedId;
            }
        }

        for (int i = 0; i < staleCount; i++)
        {
            Guid id = staleIds[i];
            if (_editLayerCache.Remove(id, out CachedGpuLayerEntry? removed))
            {
                removed.Dispose();
            }
        }
    }

    private unsafe MaskChannelMode DetectAutoChannelModeOnGpu(ID2D1Bitmap1 gpuBitmap, bool headerSupportsAlpha)
    {
        if (_d2dContext is null)
        {
            return headerSupportsAlpha ? MaskChannelMode.AlphaChannel : MaskChannelMode.LuminanceWhiteDims;
        }

        const int bins = 16;
        ID2D1Image? prevTarget = _d2dContext.Target;
        try
        {
            using ID2D1Bitmap1 scratch1x1 = _d2dContext.CreateBitmap(
                new SizeI(1, 1),
                nint.Zero,
                0,
                new BitmapProperties1(
                    new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                    96f,
                    96f,
                    BitmapOptions.Target));

            float* alphaHist = stackalloc float[bins];
            using (ID2D1Effect histAlpha = new(_d2dContext.CreateEffect(EffectGuids.Histogram)))
            {
                histAlpha.SetInput(0, gpuBitmap, true);
                SetEffectProp(histAlpha, (uint)HistogramProperties.NumBins, (uint)bins);
                SetEffectProp(histAlpha, (uint)HistogramProperties.ChannelSelect, (uint)ChannelSelector.A);

                _d2dContext.Target = scratch1x1;
                _d2dContext.BeginDraw();
                using (ID2D1Image histOut = histAlpha.Output)
                {
                    _d2dContext.DrawImage(histOut);
                }
                _d2dContext.EndDraw().CheckError();

                histAlpha.GetValue((uint)HistogramProperties.HistogramOutput, PropertyType.Blob, alphaHist, (uint)(bins * sizeof(float)));
            }

            float opaqueFraction = alphaHist[bins - 1];
            float totalWeight = 0f;
            for (int i = 0; i < bins; i++)
            {
                totalWeight += alphaHist[i];
            }

            if (totalWeight > 0.001f && (opaqueFraction / totalWeight) < 0.999f)
            {
                return MaskChannelMode.AlphaChannel;
            }

            float* lumHist = stackalloc float[bins];
            using (ID2D1Effect lumEffect = new(_d2dContext.CreateEffect(EffectGuids.LuminanceToAlpha)))
            using (ID2D1Effect histLum = new(_d2dContext.CreateEffect(EffectGuids.Histogram)))
            {
                lumEffect.SetInput(0, gpuBitmap, true);
                histLum.SetInputEffect(0, lumEffect);
                SetEffectProp(histLum, (uint)HistogramProperties.NumBins, (uint)bins);
                SetEffectProp(histLum, (uint)HistogramProperties.ChannelSelect, (uint)ChannelSelector.A);

                _d2dContext.Target = scratch1x1;
                _d2dContext.BeginDraw();
                using (ID2D1Image histOut = histLum.Output)
                {
                    _d2dContext.DrawImage(histOut);
                }
                _d2dContext.EndDraw().CheckError();

                histLum.GetValue((uint)HistogramProperties.HistogramOutput, PropertyType.Blob, lumHist, (uint)(bins * sizeof(float)));
            }

            int minNonEmptyBin = -1;
            int maxNonEmptyBin = -1;
            float weightedSum = 0f;
            float lumTotal = 0f;
            for (int i = 0; i < bins; i++)
            {
                float binVal = lumHist[i];
                if (binVal > 0.002f)
                {
                    if (minNonEmptyBin < 0) minNonEmptyBin = i;
                    maxNonEmptyBin = i;
                }
                float binCenter = (i + 0.5f) / bins;
                weightedSum += binVal * binCenter;
                lumTotal += binVal;
            }

            bool hasLuminanceContrast = minNonEmptyBin >= 0 && (maxNonEmptyBin - minNonEmptyBin) >= 2;
            if (!hasLuminanceContrast)
            {
                return MaskChannelMode.AlphaChannel;
            }

            if (lumTotal > 0.001f)
            {
                float meanLuminance = weightedSum / lumTotal;
                return meanLuminance > 0.5f
                    ? MaskChannelMode.LuminanceBlackDims
                    : MaskChannelMode.LuminanceWhiteDims;
            }

            return headerSupportsAlpha ? MaskChannelMode.AlphaChannel : MaskChannelMode.LuminanceWhiteDims;
        }
        catch
        {
            return headerSupportsAlpha ? MaskChannelMode.AlphaChannel : MaskChannelMode.LuminanceWhiteDims;
        }
        finally
        {
            _d2dContext.Target = prevTarget;
            prevTarget?.Dispose();
        }
    }

    private void SaveBitmapToPng(ID2D1Bitmap1 bitmap, int pixelWidth, int pixelHeight, string outputPngPath, List<string> warnings)
    {
        if (_d2dDevice is null || pixelWidth <= 0 || pixelHeight <= 0)
        {
            return;
        }

        string tempPath = string.Empty;
        try
        {
            string fullPath = Path.GetFullPath(outputPngPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            tempPath = $"{fullPath}.tmp";
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var wicFactory = new Vortice.WIC.IWICImagingFactory())
            using (Vortice.WIC.IWICImagingFactory2 wicFactory2 = wicFactory.QueryInterface<Vortice.WIC.IWICImagingFactory2>())
            using (Vortice.WIC.IWICImageEncoder imageEncoder = wicFactory2.CreateImageEncoder(_d2dDevice))
            using (Vortice.WIC.IWICBitmapEncoder pngEncoder = wicFactory.CreateEncoder(Vortice.WIC.ContainerFormatGuids.Png))
            {
                pngEncoder.Initialize(fs, Vortice.WIC.BitmapEncoderCacheOption.NoCache);
                using Vortice.WIC.IWICBitmapFrameEncode frame = pngEncoder.CreateNewFrame(out SharpGen.Runtime.Win32.IPropertyBag2? props);
                using (props)
                {
                    frame.Initialize(props);
                }

                var imageParams = new Vortice.WIC.WICImageParameters
                {
                    PixelFormat = new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                    DpiX = 96f,
                    DpiY = 96f,
                    Top = 0f,
                    Left = 0f,
                    PixelWidth = (uint)pixelWidth,
                    PixelHeight = (uint)pixelHeight
                };

                imageEncoder.WriteFrame(bitmap, frame, ref imageParams);
                frame.Commit();
                pngEncoder.Commit();
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrEmpty(tempPath))
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* Best effort */ }
            }
            warnings.Add($"Failed to save baked_overlay.png: {ex.Message}");
        }
    }

    private static D2DMatrix5x4 BuildPureBlackAlphaMatrix(MaskChannelMode mode, float gain)
    {
        float g = Math.Clamp(gain, 0f, 1f);
        D2DMatrix5x4 m = default;

        switch (mode)
        {
            case MaskChannelMode.LuminanceWhiteDims:
                m.M14 = 0.2126f * g;
                m.M24 = 0.7152f * g;
                m.M34 = 0.0722f * g;
                break;

            case MaskChannelMode.LuminanceBlackDims:
                m.M14 = -0.2126f * g;
                m.M24 = -0.7152f * g;
                m.M34 = -0.0722f * g;
                m.M44 = 1.0f * g;
                break;

            default:
                m.M44 = g;
                break;
        }

        return m;
    }

    private static unsafe void SetEffectProp<T>(ID2D1Effect effect, uint propIndex, T value) where T : unmanaged
    {
        effect.SetValue(propIndex, PropertyType.Unknown, &value, (uint)sizeof(T));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DetachDevices();
    }
}
