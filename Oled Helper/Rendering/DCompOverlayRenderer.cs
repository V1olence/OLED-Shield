using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using OledHelper.Abstractions;
using OledHelper.Models;
using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using AlphaMode = Vortice.DXGI.AlphaMode;
using BorderMode = Vortice.Direct2D1.BorderMode;
using CompositeMode = Vortice.Direct2D1.CompositeMode;
using FeatureLevel = Vortice.Direct3D.FeatureLevel;
using InterpolationMode = Vortice.Direct2D1.InterpolationMode;

namespace OledHelper.Rendering;

/// <summary>
/// Event-driven 100% GPU Direct3D 11 + Direct2D + DirectComposition overlay renderer.
/// - Baked Runtime State: Holds only ONE flattened <c>DXGI_FORMAT_R16G16B16A16_FLOAT</c> GPU texture
///   (zero individual layer bitmaps or Direct2D effects retained in RAM/VRAM).
/// - Edit Mode State: Caches per-layer GPU bitmaps for real-time positioning/feathering alignment,
///   then flattens and deterministically disposes all editing buffers upon Bake.
/// </summary>
public sealed class DCompOverlayRenderer : IOverlayRenderer
{
    private static readonly FeatureLevel[] SupportedFeatureLevels =
    [
        FeatureLevel.Level_11_1,
        FeatureLevel.Level_11_0
    ];

    private sealed class CachedGpuLayerBitmap : IDisposable
    {
        public required string FullPath { get; init; }
        public required DateTime LastWriteUtc { get; init; }
        public required MaskImageInfo ImageInfo { get; init; }
        public required MaskChannelMode AutoResolvedChannelMode { get; init; }
        public required ID2D1Bitmap1 Bitmap { get; init; }

        public void Dispose() => Bitmap.Dispose();
    }

    private sealed class IndependentLayerVisualNode : IDisposable
    {
        public required Guid LayerId { get; init; }
        public required IDCompositionSurface Surface { get; init; }
        public required IDCompositionVisual Visual { get; init; }
        public required IDCompositionEffectGroup EffectGroup { get; init; }

        public void Dispose()
        {
            Visual.SetEffect(null);
            Visual.SetContent(null);
            EffectGroup.Dispose();
            Visual.Dispose();
            Surface.Dispose();
        }
    }

    private readonly Dictionary<Guid, CachedGpuLayerBitmap> _editLayerCache = [];
    private readonly List<IndependentLayerVisualNode> _independentLayerNodes = [];
    private readonly Dictionary<Guid, IndependentLayerVisualNode> _independentLayerById = [];
    private bool _isShowingIndependentVisuals;

    private nint _hwnd;
    private int _width;
    private int _height;
    private bool _isRootAttached;
    private bool _disposed;

    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private ID2D1Factory1? _d2dFactory;
    private ID2D1Device? _d2dDevice;
    private ID2D1DeviceContext? _d2dContext;
    private IDXGISwapChain1? _swapChain;
    private ID2D1Bitmap1? _swapChainTargetBitmap;
    private ID3D11Texture2D? _bakedD3DTexture;
    private ID2D1Bitmap1? _bakedOverlayBitmap;
    private IDCompositionDevice? _dCompDevice;
    private IDCompositionTarget? _dCompTarget;
    private IDCompositionVisual? _rootVisual;

    public bool IsInitialized => _d3dDevice is not null && _swapChain is not null && _dCompDevice is not null;
    public bool IsHdrColorSpaceActive { get; private set; }
    public bool HasBakedTexture => _bakedOverlayBitmap is not null;
    public bool HasIndependentLayers => _independentLayerNodes.Count > 0;
    public int IndependentLayerCount => _independentLayerNodes.Count;
    public int LoadedEditLayerBitmapCount => _editLayerCache.Count;

    public event EventHandler? DeviceRecreated;

    public void Initialize(nint hwnd, int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (hwnd == 0)
        {
            throw new ArgumentException("Overlay HWND cannot be null.", nameof(hwnd));
        }

        _hwnd = hwnd;
        _width = Math.Max(1, width);
        _height = Math.Max(1, height);

        CreateDevicePipeline();
    }

    public void Resize(int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int clampedWidth = Math.Max(1, width);
        int clampedHeight = Math.Max(1, height);

        if (!IsInitialized)
        {
            return;
        }

        if (clampedWidth == _width && clampedHeight == _height)
        {
            return;
        }

        _width = clampedWidth;
        _height = clampedHeight;

        if (_d2dContext is not null)
        {
            _d2dContext.Target = null;
        }

        DisposeAndNull(ref _swapChainTargetBitmap);
        DisposeAndNull(ref _bakedOverlayBitmap);
        DisposeAndNull(ref _bakedD3DTexture);
        ClearIndependentLayers();

        Result hr = _swapChain!.ResizeBuffers(
            2,
            (uint)_width,
            (uint)_height,
            Format.R16G16B16A16_Float,
            SwapChainFlags.None);

        if (IsDeviceLost(hr))
        {
            HandleDeviceLost();
            return;
        }

        hr.CheckError();
        BindSwapChainBackBufferToD2D();
    }

    public IReadOnlyList<string> BakeProfileAndUnloadLayers(
        DimmingProfile profile,
        IMaskSource maskSource,
        Func<string, string>? resolveMaskPath = null,
        string? outputBakedPngPath = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(maskSource);

        var warnings = new List<string>();
        if (!IsInitialized || _d2dContext is null)
        {
            return warnings;
        }

        List<MaskRegionLayer> enabledLayers = profile.Layers
            .Where(l => l.IsEnabled && !string.IsNullOrWhiteSpace(l.PngFilePath))
            .ToList();

        if (enabledLayers.Count == 0)
        {
            ClearBakedOverlay();
            UnloadEditWorkspace();
            if (!string.IsNullOrWhiteSpace(outputBakedPngPath))
            {
                try
                {
                    if (File.Exists(outputBakedPngPath))
                    {
                        File.Delete(outputBakedPngPath);
                    }
                }
                catch
                {
                    // Best effort cleanup
                }
            }
            return warnings;
        }

        try
        {
            EnsureBakedTargetAllocated();
            PreloadLayerBitmapsAndAnalyze(enabledLayers, maskSource, resolveMaskPath, warnings);

            _d2dContext.Target = _bakedOverlayBitmap;
            _d2dContext.BeginDraw();
            _d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));

            ComposeLayersOntoCurrentTarget(profile, enabledLayers, maskSource, resolveMaskPath, warnings);

            Result hr = _d2dContext.EndDraw();
            _d2dContext.Target = _swapChainTargetBitmap;

            if (IsDeviceLost(hr))
            {
                HandleDeviceLost();
                return warnings;
            }
            hr.CheckError();

            if (!string.IsNullOrWhiteSpace(outputBakedPngPath) && _bakedOverlayBitmap is not null)
            {
                SaveBakedOverlayToPng(outputBakedPngPath, warnings);
            }
        }
        finally
        {
            if (_d2dContext is not null && _swapChainTargetBitmap is not null)
            {
                _d2dContext.Target = _swapChainTargetBitmap;
            }

            // Deterministic unload: dispose ALL individual layer GPU bitmaps after flattening into _bakedOverlayBitmap.
            UnloadEditWorkspace();
        }

        return warnings;
    }

    public bool TryLoadBakedOverlayFromFile(string bakedPngPath, IMaskSource maskSource)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(maskSource);

        if (!IsInitialized || _d2dContext is null || string.IsNullOrWhiteSpace(bakedPngPath))
        {
            return false;
        }

        try
        {
            string fullPath = Path.GetFullPath(bakedPngPath);
            if (!File.Exists(fullPath))
            {
                return false;
            }

            MaskImageInfo info = maskSource.InspectImage(fullPath);
            if (info.Width != _width || info.Height != _height)
            {
                return false;
            }

            EnsureBakedTargetAllocated();
            using ID2D1Bitmap1 loadedGpuBitmap = maskSource.LoadGpuBitmap(_d2dContext, fullPath, out _);

            _d2dContext.Target = _bakedOverlayBitmap;
            _d2dContext.BeginDraw();
            _d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));
            var destRect = new Rect(0f, 0f, _width, _height);
            _d2dContext.DrawBitmap(loadedGpuBitmap, destRect, 1f, InterpolationMode.NearestNeighbor, null, null);
            Result hr = _d2dContext.EndDraw();
            _d2dContext.Target = _swapChainTargetBitmap;

            if (IsDeviceLost(hr))
            {
                HandleDeviceLost();
                return false;
            }

            hr.CheckError();
            UnloadEditWorkspace();
            return true;
        }
        catch
        {
            if (_d2dContext is not null && _swapChainTargetBitmap is not null)
            {
                _d2dContext.Target = _swapChainTargetBitmap;
            }
            return false;
        }
    }

    public void ClearBakedOverlay()
    {
        DisposeAndNull(ref _bakedOverlayBitmap);
        DisposeAndNull(ref _bakedD3DTexture);
    }

    public IReadOnlyList<string> RenderUnbakedEditPreview(
        DimmingProfile workingProfile,
        IMaskSource maskSource,
        HoverRevealState hoverState,
        Func<string, string>? resolveMaskPath = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(workingProfile);
        ArgumentNullException.ThrowIfNull(maskSource);

        var warnings = new List<string>();
        if (!IsInitialized || _d2dContext is null || _swapChain is null || _swapChainTargetBitmap is null)
        {
            return warnings;
        }

        EnsureSwapChainModeAttached();

        PruneStaleEditCacheEntries(workingProfile);

        List<MaskRegionLayer> enabledLayers = workingProfile.Layers
            .Where(l => l.IsEnabled && !string.IsNullOrWhiteSpace(l.PngFilePath))
            .ToList();

        if (enabledLayers.Count > 0)
        {
            PreloadLayerBitmapsAndAnalyze(enabledLayers, maskSource, resolveMaskPath, warnings);
        }

        _d2dContext.Target = _swapChainTargetBitmap;
        _d2dContext.BeginDraw();
        _d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));

        float hoverMultiplier = hoverState.IsActive
            ? Math.Clamp(hoverState.RevealOpacityMultiplier, 0f, 1f)
            : 1f;

        if (enabledLayers.Count > 0 && hoverMultiplier > 0.0001f)
        {
            ComposeLayersOntoCurrentTarget(workingProfile, enabledLayers, maskSource, resolveMaskPath, warnings, hoverMultiplier);
        }

        Result endHr = _d2dContext.EndDraw();
        if (IsDeviceLost(endHr))
        {
            HandleDeviceLost();
            return warnings;
        }
        endHr.CheckError();

        Result presentHr = _swapChain.Present(0, PresentFlags.None);
        if (IsDeviceLost(presentHr))
        {
            HandleDeviceLost();
            return warnings;
        }
        presentHr.CheckError();

        return warnings;
    }

    public void UnloadEditWorkspace()
    {
        foreach (CachedGpuLayerBitmap entry in _editLayerCache.Values)
        {
            entry.Dispose();
        }
        _editLayerCache.Clear();
    }

    public void RenderBaked(HoverRevealState hoverState)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsInitialized || _d2dContext is null || _swapChain is null || _swapChainTargetBitmap is null)
        {
            return;
        }

        EnsureSwapChainModeAttached();

        float opacity = hoverState.IsActive
            ? Math.Clamp(hoverState.RevealOpacityMultiplier, 0f, 1f)
            : 1f;

        _d2dContext.Target = _swapChainTargetBitmap;
        _d2dContext.BeginDraw();
        _d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));

        if (_bakedOverlayBitmap is not null && opacity > 0.0001f)
        {
            var destRect = new Rect(0f, 0f, _width, _height);
            _d2dContext.DrawBitmap(
                _bakedOverlayBitmap,
                destRect,
                opacity,
                InterpolationMode.Linear,
                null,
                null);
        }

        Result endDrawHr = _d2dContext.EndDraw();
        if (IsDeviceLost(endDrawHr))
        {
            HandleDeviceLost();
            return;
        }
        endDrawHr.CheckError();

        Result presentHr = _swapChain.Present(0, PresentFlags.None);
        if (IsDeviceLost(presentHr))
        {
            HandleDeviceLost();
            return;
        }
        presentHr.CheckError();
    }

    public IReadOnlyList<string> LoadIndependentLayers(
        DimmingProfile profile,
        IMaskSource maskSource,
        Func<string, string>? resolveMaskPath = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(maskSource);

        var warnings = new List<string>();
        if (!IsInitialized || _d2dContext is null || _dCompDevice is null || _rootVisual is null)
        {
            return warnings;
        }

        ClearBakedOverlay();
        ClearIndependentLayers();
        UnloadEditWorkspace();

        List<MaskRegionLayer> enabledLayers = profile.Layers
            .Where(l => l.IsEnabled && !string.IsNullOrWhiteSpace(l.PngFilePath))
            .ToList();

        if (enabledLayers.Count == 0)
        {
            return warnings;
        }

        // Build visuals bottom-to-top so index 0 (top of UI list) renders on top in DirectComposition Z-order.
        for (int i = enabledLayers.Count - 1; i >= 0; i--)
        {
            MaskRegionLayer layer = enabledLayers[i];
            float effectiveDimming = (float)layer.ResolveEffectiveDimming(profile.GlobalDimmingStrength);
            if (effectiveDimming <= 0.0005f)
            {
                continue;
            }

            string resolvedPath = resolveMaskPath is not null ? resolveMaskPath(layer.PngFilePath) : layer.PngFilePath;
            if (!File.Exists(resolvedPath))
            {
                warnings.Add($"Layer '{layer.Name}' mask missing: {layer.PngFilePath}");
                continue;
            }

            try
            {
                using ID2D1Bitmap1 gpuBmp = maskSource.LoadGpuBitmap(_d2dContext, resolvedPath, out MaskImageInfo imageInfo);
                layer.CachedImageWidth = imageInfo.Width;
                layer.CachedImageHeight = imageInfo.Height;

                (float scaleX, float scaleY, float uniformScale) = layer.ComputeScaleForMonitor(_width, _height);
                float scaledOffsetX = layer.OffsetX * scaleX;
                float scaledOffsetY = layer.OffsetY * scaleY;
                float scaledW = imageInfo.Width * scaleX;
                float scaledH = imageInfo.Height * scaleY;

                int baseFeatherSizePx = layer.ResolveEffectiveFeatherSize(profile.GlobalFeatherSizePx);
                int scaledFeatherSizePx = (int)MathF.Round(baseFeatherSizePx * uniformScale);
                float featherStrength = (float)layer.ResolveEffectiveFeatherStrength(profile.GlobalFeatherStrength);
                bool useFeather = scaledFeatherSizePx > 0 && featherStrength > 0.005f;
                int pad = useFeather ? (int)MathF.Ceiling(scaledFeatherSizePx * 2.5f) + 4 : 0;

                int surfLeft = Math.Clamp((int)MathF.Floor(scaledOffsetX) - pad, 0, _width);
                int surfTop = Math.Clamp((int)MathF.Floor(scaledOffsetY) - pad, 0, _height);
                int surfRight = Math.Clamp((int)MathF.Ceiling(scaledOffsetX + scaledW) + pad, 0, _width);
                int surfBottom = Math.Clamp((int)MathF.Ceiling(scaledOffsetY + scaledH) + pad, 0, _height);
                int surfW = surfRight - surfLeft;
                int surfH = surfBottom - surfTop;

                if (surfW <= 0 || surfH <= 0)
                {
                    continue;
                }

                Format surfaceFormat = Format.R16G16B16A16_Float;
                Result createSurfHr = _dCompDevice.CreateSurface(
                    (uint)surfW,
                    (uint)surfH,
                    surfaceFormat,
                    AlphaMode.Premultiplied,
                    out IDCompositionSurface? surface);

                if (createSurfHr.Failure || surface is null)
                {
                    surfaceFormat = Format.B8G8R8A8_UNorm;
                    _dCompDevice.CreateSurface(
                        (uint)surfW,
                        (uint)surfH,
                        surfaceFormat,
                        AlphaMode.Premultiplied,
                        out surface).CheckError();
                }

                bool begun = false;
                try
                {
                    using IDXGISurface dxgiSurface = surface!.BeginDraw<IDXGISurface>(null, out Int2 updateOffset);
                    begun = true;

                    var targetProps = new BitmapProperties1(
                        new Vortice.DCommon.PixelFormat(surfaceFormat, Vortice.DCommon.AlphaMode.Premultiplied),
                        96f,
                        96f,
                        BitmapOptions.Target | BitmapOptions.CannotDraw);

                    using ID2D1Bitmap1 surfTargetBmp = _d2dContext.CreateBitmapFromDxgiSurface(dxgiSurface, targetProps);
                    _d2dContext.Target = surfTargetBmp;
                    _d2dContext.BeginDraw();
                    _d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));

                    DrawSingleLayerEffectGraph(
                        gpuBmp,
                        scaleX,
                        scaleY,
                        scaledOffsetX - surfLeft + updateOffset.X,
                        scaledOffsetY - surfTop + updateOffset.Y,
                        MaskChannelMode.AlphaChannel,
                        effectiveDimming,
                        scaledFeatherSizePx,
                        featherStrength,
                        overwriteLowerLayers: false);

                    Result drawHr = _d2dContext.EndDraw();
                    _d2dContext.Target = _swapChainTargetBitmap;
                    if (IsDeviceLost(drawHr))
                    {
                        surface.EndDraw();
                        begun = false;
                        surface.Dispose();
                        HandleDeviceLost();
                        return warnings;
                    }
                    drawHr.CheckError();

                    surface.EndDraw().CheckError();
                    begun = false;

                    _dCompDevice.CreateVisual(out IDCompositionVisual visual).CheckError();
                    _dCompDevice.CreateEffectGroup(out IDCompositionEffectGroup effectGroup).CheckError();

                    visual.SetOffsetX(surfLeft).CheckError();
                    visual.SetOffsetY(surfTop).CheckError();
                    visual.SetContent(surface).CheckError();
                    effectGroup.SetOpacity(1.0f).CheckError();
                    visual.SetEffect(effectGroup).CheckError();

                    var node = new IndependentLayerVisualNode
                    {
                        LayerId = layer.Id,
                        Surface = surface,
                        Visual = visual,
                        EffectGroup = effectGroup
                    };
                    _independentLayerNodes.Add(node);
                    _independentLayerById[layer.Id] = node;
                }
                catch
                {
                    _d2dContext.Target = _swapChainTargetBitmap;
                    if (begun)
                    {
                        try { surface?.EndDraw(); } catch { /* Best effort */ }
                    }
                    surface?.Dispose();
                    throw;
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"Layer '{layer.Name}' failed to load: {ex.Message}");
            }
        }

        PresentIndependentLayers();
        return warnings;
    }

    public void PresentIndependentLayers()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsInitialized || _dCompDevice is null || _rootVisual is null)
        {
            return;
        }

        if (!_isShowingIndependentVisuals)
        {
            _rootVisual.SetContent(null).CheckError();
            _rootVisual.RemoveAllVisuals().CheckError();
            foreach (IndependentLayerVisualNode node in _independentLayerNodes)
            {
                _rootVisual.AddVisual(node.Visual, false, null).CheckError();
            }
            _isShowingIndependentVisuals = true;
            _dCompDevice.Commit().CheckError();
        }
    }

    public void ClearIndependentLayers()
    {
        if (_rootVisual is not null && _isShowingIndependentVisuals)
        {
            try
            {
                _rootVisual.RemoveAllVisuals();
                if (_swapChain is not null)
                {
                    _rootVisual.SetContent(_swapChain);
                }
                _dCompDevice?.Commit();
            }
            catch
            {
                // Best effort during teardown or device lost
            }
        }

        _isShowingIndependentVisuals = false;

        foreach (IndependentLayerVisualNode node in _independentLayerNodes)
        {
            node.Dispose();
        }
        _independentLayerNodes.Clear();
        _independentLayerById.Clear();
    }

    public void SetIndependentLayerOpacity(Guid layerId, float opacity, bool commit = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsInitialized || _dCompDevice is null || !_independentLayerById.TryGetValue(layerId, out IndependentLayerVisualNode? node))
        {
            return;
        }

        node.EffectGroup.SetOpacity(Math.Clamp(opacity, 0f, 1f)).CheckError();
        if (commit)
        {
            _dCompDevice.Commit().CheckError();
        }
    }

    public void AnimateIndependentLayerOpacity(Guid layerId, float fromOpacity, float toOpacity, double durationSeconds, bool commit = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsInitialized || _dCompDevice is null || !_independentLayerById.TryGetValue(layerId, out IndependentLayerVisualNode? node))
        {
            return;
        }

        float clampedFrom = Math.Clamp(fromOpacity, 0f, 1f);
        float clampedTo = Math.Clamp(toOpacity, 0f, 1f);

        if (durationSeconds <= 0.005 || MathF.Abs(clampedTo - clampedFrom) < 0.001f)
        {
            node.EffectGroup.SetOpacity(clampedTo).CheckError();
        }
        else
        {
            // Smoothstep cubic curve f(t) = from + delta * (3*(t/d)^2 - 2*(t/d)^3) evaluated natively in DWM.
            double d = durationSeconds;
            float delta = clampedTo - clampedFrom;
            float c2 = (float)(3.0 * delta / (d * d));
            float c3 = (float)(-2.0 * delta / (d * d * d));

            _dCompDevice.CreateAnimation(out IDCompositionAnimation anim).CheckError();
            using (anim)
            {
                anim.AddCubic(0.0, clampedFrom, 0f, c2, c3).CheckError();
                anim.End(d, clampedTo).CheckError();
                node.EffectGroup.SetOpacity(anim).CheckError();
            }
        }

        if (commit)
        {
            _dCompDevice.Commit().CheckError();
        }
    }

    public void CommitComposition()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsInitialized && _dCompDevice is not null)
        {
            _dCompDevice.Commit().CheckError();
        }
    }

    private void EnsureSwapChainModeAttached()
    {
        if (!_isShowingIndependentVisuals || _rootVisual is null || _swapChain is null || _dCompDevice is null)
        {
            return;
        }

        _rootVisual.RemoveAllVisuals().CheckError();
        _rootVisual.SetContent(_swapChain).CheckError();
        _isShowingIndependentVisuals = false;
        _dCompDevice.Commit().CheckError();
    }

    public void SetVisible(bool visible)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_dCompTarget is null || _dCompDevice is null || _rootVisual is null)
        {
            return;
        }

        if (visible && !_isRootAttached)
        {
            _dCompTarget.SetRoot(_rootVisual).CheckError();
            _dCompDevice.Commit().CheckError();
            _isRootAttached = true;
        }
        else if (!visible && _isRootAttached)
        {
            _dCompTarget.SetRoot(null).CheckError();
            _dCompDevice.Commit().CheckError();
            _isRootAttached = false;
        }
    }

    private void SaveBakedOverlayToPng(string outputPngPath, List<string> warnings)
    {
        if (_d2dDevice is null || _bakedOverlayBitmap is null || _width <= 0 || _height <= 0)
        {
            return;
        }

        try
        {
            string fullPath = Path.GetFullPath(outputPngPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tempPath = $"{fullPath}.tmp";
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
                    PixelWidth = (uint)_width,
                    PixelHeight = (uint)_height
                };

                imageEncoder.WriteFrame(_bakedOverlayBitmap, frame, ref imageParams);
                frame.Commit();
                pngEncoder.Commit();
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch (Exception ex)
        {
            warnings.Add($"Failed to save baked_overlay.png: {ex.Message}");
        }
    }

    private void ComposeLayersOntoCurrentTarget(
        DimmingProfile profile,
        IReadOnlyList<MaskRegionLayer> enabledLayers,
        IMaskSource maskSource,
        Func<string, string>? resolveMaskPath,
        List<string> warnings,
        float masterMultiplier = 1f)
    {
        if (_d2dContext is null)
        {
            return;
        }

        // Iterate bottom-to-top so index 0 (top of the UI layer list) is drawn last and strictly wins on top.
        bool hasAnyLayerBelow = false;
        for (int i = enabledLayers.Count - 1; i >= 0; i--)
        {
            MaskRegionLayer layer = enabledLayers[i];
            float effectiveDimming = (float)layer.ResolveEffectiveDimming(profile.GlobalDimmingStrength) * masterMultiplier;

            // Skip bottom-most 0% layer over an already empty canvas; upper 0% layers still execute punch-out.
            if (!hasAnyLayerBelow && effectiveDimming <= 0.0005f)
            {
                continue;
            }

            CachedGpuLayerBitmap? gpuLayer = GetOrLoadEditLayerBitmap(layer, maskSource, resolveMaskPath, warnings);
            if (gpuLayer is null)
            {
                continue;
            }

            layer.CachedImageWidth = gpuLayer.ImageInfo.Width;
            layer.CachedImageHeight = gpuLayer.ImageInfo.Height;

            MaskChannelMode resolvedChannelMode = layer.ChannelMode == MaskChannelMode.Auto
                ? gpuLayer.AutoResolvedChannelMode
                : layer.ChannelMode;

            (float scaleX, float scaleY, float uniformScale) = layer.ComputeScaleForMonitor(_width, _height);
            float scaledOffsetX = layer.OffsetX * scaleX;
            float scaledOffsetY = layer.OffsetY * scaleY;

            int baseFeatherSizePx = layer.ResolveEffectiveFeatherSize(profile.GlobalFeatherSizePx);
            int scaledFeatherSizePx = (int)MathF.Round(baseFeatherSizePx * uniformScale);
            float featherStrength = (float)layer.ResolveEffectiveFeatherStrength(profile.GlobalFeatherStrength);

            DrawSingleLayerEffectGraph(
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

        // 1. GPU ColorMatrix normalizes source bitmap into pure-black (#000000) premultiplied alpha (R=0, G=0, B=0, A=srcMask).
        D2DMatrix5x4 normMatrix = BuildPureBlackAlphaMatrix(channelMode, gain: 1f);

        using ID2D1Effect normalizeEffect = CreateEffect(EffectGuids.ColorMatrix);
        normalizeEffect.SetInput(0, sourceBitmap, true);
        SetEffectProp(normalizeEffect, (uint)ColorMatrixProperties.ColorMatrix, normMatrix);
        SetEffectProp(normalizeEffect, (uint)ColorMatrixProperties.AlphaMode, (uint)ColorMatrixAlphaMode.Premultiplied);
        SetEffectProp(normalizeEffect, (uint)ColorMatrixProperties.ClampOutput, 1);

        // 2. GPU AffineTransform2D scales and positions the layer onto target monitor physical pixels.
        Matrix3x2 layerTransform = Matrix3x2.CreateScale(scaleX, scaleY) * Matrix3x2.CreateTranslation(scaledOffsetX, scaledOffsetY);
        AffineTransform2DInterpolationMode transformInterp = isScaled
            ? AffineTransform2DInterpolationMode.HighQualityCubic
            : AffineTransform2DInterpolationMode.Linear;

        using ID2D1Effect translateEffect = CreateEffect(EffectGuids.AffineTransform2D);
        translateEffect.SetInputEffect(0, normalizeEffect);
        SetEffectProp(translateEffect, (uint)AffineTransform2DProperties.TransformMatrix, layerTransform);
        SetEffectProp(translateEffect, (uint)AffineTransform2DProperties.BorderMode, (uint)BorderMode.Soft);
        SetEffectProp(translateEffect, (uint)AffineTransform2DProperties.InterpolationMode, (uint)transformInterp);

        // Core presence stencil: ramps [0..0.05] alpha -> [0..1.0] so any non-transparent core pixel (even semi-transparent PNGs)
        // completely clears underlying layers (1 - stencil = 0) while preserving smooth 1px anti-aliased silhouette edges.
        ID2D1Effect? coreStencilEffect = null;
        ID2D1Effect? dilateEffect = null;
        ID2D1Effect? blurEffect = null;
        ID2D1Effect? curveEffect = null;
        ID2D1Effect? valueCompositeEffect = null;
        ID2D1Effect? eraseCompositeEffect = null;
        ID2D1Effect? dimScaleEffect = null;

        try
        {
            if (overwriteLowerLayers)
            {
                coreStencilEffect = CreateEffect(EffectGuids.LinearTransfer);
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

                dilateEffect = CreateEffect(EffectGuids.Morphology);
                dilateEffect.SetInputEffect(0, translateEffect);
                SetEffectProp(dilateEffect, (uint)MorphologyProperties.Mode, (uint)MorphologyMode.Dilate);
                SetEffectProp(dilateEffect, (uint)MorphologyProperties.Width, kernelDim);
                SetEffectProp(dilateEffect, (uint)MorphologyProperties.Height, kernelDim);

                float sigma = MathF.Max(0.6f, featherSizePx / 2.5f);
                blurEffect = CreateEffect(EffectGuids.GaussianBlur);
                blurEffect.SetInputEffect(0, dilateEffect);
                SetEffectProp(blurEffect, (uint)GaussianBlurProperties.StandardDeviation, sigma);
                SetEffectProp(blurEffect, (uint)GaussianBlurProperties.BorderMode, (uint)BorderMode.Soft);
                SetEffectProp(blurEffect, (uint)GaussianBlurProperties.Optimization, (uint)GaussianBlurOptimization.Balanced);

                float alphaAmplitude = 0.20f + (1.40f * featherStrength);
                float alphaExponent = Math.Clamp(1.85f - (1.30f * featherStrength), 0.35f, 2.20f);

                curveEffect = CreateEffect(EffectGuids.GammaTransfer);
                curveEffect.SetInputEffect(0, blurEffect);
                SetEffectProp(curveEffect, (uint)GammaTransferProperties.RedDisable, 1);
                SetEffectProp(curveEffect, (uint)GammaTransferProperties.GreenDisable, 1);
                SetEffectProp(curveEffect, (uint)GammaTransferProperties.BlueDisable, 1);
                SetEffectProp(curveEffect, (uint)GammaTransferProperties.AlphaAmplitude, alphaAmplitude);
                SetEffectProp(curveEffect, (uint)GammaTransferProperties.AlphaExponent, alphaExponent);
                SetEffectProp(curveEffect, (uint)GammaTransferProperties.AlphaOffset, 0f);
                SetEffectProp(curveEffect, (uint)GammaTransferProperties.ClampOutput, 1);

                valueCompositeEffect = CreateEffect(EffectGuids.Composite);
                valueCompositeEffect.SetInputEffect(0, curveEffect);
                valueCompositeEffect.SetInputEffect(1, translateEffect);
                SetEffectProp(valueCompositeEffect, (uint)CompositeProperties.Mode, (uint)CompositeMode.SourceOver);
                unscaledLayerValueNode = valueCompositeEffect;

                if (overwriteLowerLayers && coreStencilEffect is not null)
                {
                    eraseCompositeEffect = CreateEffect(EffectGuids.Composite);
                    eraseCompositeEffect.SetInputEffect(0, curveEffect);
                    eraseCompositeEffect.SetInputEffect(1, coreStencilEffect);
                    SetEffectProp(eraseCompositeEffect, (uint)CompositeProperties.Mode, (uint)CompositeMode.SourceOver);
                    eraseMaskNode = eraseCompositeEffect;
                }
            }

            // Step A (Superimposed Overwrite): Punch out lower layers where this upper layer is present (Dst = Dst * (1 - EraseMask)).
            if (overwriteLowerLayers && eraseMaskNode is not null)
            {
                using ID2D1Image eraseImage = eraseMaskNode.Output;
                _d2dContext.DrawImage(eraseImage, null, null, InterpolationMode.Linear, CompositeMode.DestinationOut);
            }

            // Step B: Write this layer's own dimmed pure-black alpha without blending onto cleared pixels.
            if (clampedDimming > 0.0001f)
            {
                D2DMatrix5x4 dimMatrix = default;
                dimMatrix.M44 = clampedDimming;

                dimScaleEffect = CreateEffect(EffectGuids.ColorMatrix);
                dimScaleEffect.SetInputEffect(0, unscaledLayerValueNode);
                SetEffectProp(dimScaleEffect, (uint)ColorMatrixProperties.ColorMatrix, dimMatrix);
                SetEffectProp(dimScaleEffect, (uint)ColorMatrixProperties.AlphaMode, (uint)ColorMatrixAlphaMode.Premultiplied);
                SetEffectProp(dimScaleEffect, (uint)ColorMatrixProperties.ClampOutput, 1);

                using ID2D1Image dimmedImage = dimScaleEffect.Output;
                CompositeMode writeMode = overwriteLowerLayers ? CompositeMode.Plus : CompositeMode.SourceOver;
                _d2dContext.DrawImage(dimmedImage, null, null, InterpolationMode.Linear, writeMode);
            }
        }
        finally
        {
            dimScaleEffect?.Dispose();
            eraseCompositeEffect?.Dispose();
            valueCompositeEffect?.Dispose();
            curveEffect?.Dispose();
            blurEffect?.Dispose();
            dilateEffect?.Dispose();
            coreStencilEffect?.Dispose();
        }
    }

    private ID2D1Effect CreateEffect(Guid effectGuid) => new(_d2dContext!.CreateEffect(effectGuid));

    [StructLayout(LayoutKind.Sequential)]
    private struct D2DMatrix5x4
    {
        public float M11, M12, M13, M14;
        public float M21, M22, M23, M24;
        public float M31, M32, M33, M34;
        public float M41, M42, M43, M44;
        public float M51, M52, M53, M54;
    }

    private static D2DMatrix5x4 BuildPureBlackAlphaMatrix(MaskChannelMode mode, float gain)
    {
        float g = Math.Clamp(gain, 0f, 1f);
        D2DMatrix5x4 m = default; // All RGB output columns (1..3) are strictly 0.0f -> pure #000000 black

        switch (mode)
        {
            case MaskChannelMode.LuminanceWhiteDims:
                m.M14 = 0.2126f * g;
                m.M24 = 0.7152f * g;
                m.M34 = 0.0722f * g;
                break;

            case MaskChannelMode.LuminanceBlackDims:
                // Using M44 instead of M54 ensures transparent pixels (A=0) stay untouched (0.0),
                // while opaque black (0,0,0,1) -> gain and opaque white (1,1,1,1) -> 0.0.
                m.M14 = -0.2126f * g;
                m.M24 = -0.7152f * g;
                m.M34 = -0.0722f * g;
                m.M44 = 1.0f * g;
                break;

            default: // AlphaChannel
                m.M44 = g;
                break;
        }

        return m;
    }

    private void PreloadLayerBitmapsAndAnalyze(
        IReadOnlyList<MaskRegionLayer> enabledLayers,
        IMaskSource maskSource,
        Func<string, string>? resolveMaskPath,
        List<string> warnings)
    {
        foreach (MaskRegionLayer layer in enabledLayers)
        {
            _ = GetOrLoadEditLayerBitmap(layer, maskSource, resolveMaskPath, warnings, allowGpuHistogram: true);
        }
    }

    private CachedGpuLayerBitmap? GetOrLoadEditLayerBitmap(
        MaskRegionLayer layer,
        IMaskSource maskSource,
        Func<string, string>? resolveMaskPath,
        List<string> warnings,
        bool allowGpuHistogram = false)
    {
        if (_d2dContext is null)
        {
            return null;
        }

        try
        {
            string candidatePath = resolveMaskPath is not null
                ? resolveMaskPath(layer.PngFilePath)
                : layer.PngFilePath;

            string fullPath = Path.GetFullPath(candidatePath);
            if (!File.Exists(fullPath))
            {
                warnings.Add($"Layer '{layer.Name}': file not found ('{layer.PngFilePath}').");
                return null;
            }

            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(fullPath);

            if (_editLayerCache.TryGetValue(layer.Id, out CachedGpuLayerBitmap? cached))
            {
                if (string.Equals(cached.FullPath, fullPath, StringComparison.OrdinalIgnoreCase) &&
                    cached.LastWriteUtc == lastWriteUtc)
                {
                    return cached;
                }

                cached.Dispose();
                _editLayerCache.Remove(layer.Id);
            }

            ID2D1Bitmap1 gpuBitmap = maskSource.LoadGpuBitmap(_d2dContext, fullPath, out MaskImageInfo info);
            MaskChannelMode autoMode = allowGpuHistogram
                ? DetectAutoChannelModeOnGpu(gpuBitmap, info.HasAlphaChannel)
                : (info.HasAlphaChannel ? MaskChannelMode.AlphaChannel : MaskChannelMode.LuminanceWhiteDims);

            var created = new CachedGpuLayerBitmap
            {
                FullPath = fullPath,
                LastWriteUtc = lastWriteUtc,
                ImageInfo = info,
                AutoResolvedChannelMode = autoMode,
                Bitmap = gpuBitmap
            };
            _editLayerCache[layer.Id] = created;
            return created;
        }
        catch (Exception ex)
        {
            warnings.Add($"Layer '{layer.Name}': {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 100% GPU-accelerated Direct2D Histogram analysis (zero CPU pixel iteration):
    /// 1) Detects whether the image genuinely contains transparent pixels (alpha &lt; 255), handling both 32bpp RGBA
    ///    and palettized/indexed PNGs with tRNS chunks while catching opaque RGBA PNGs where every pixel has Alpha=255.
    /// 2) For opaque Alpha=255 masks, checks mean luminance to distinguish black-on-white (Black=Dim) vs white-on-black (White=Dim).
    /// </summary>
    private unsafe MaskChannelMode DetectAutoChannelModeOnGpu(ID2D1Bitmap1 gpuBitmap, bool headerSupportsAlpha)
    {
        if (_d2dContext is null)
        {
            return headerSupportsAlpha ? MaskChannelMode.AlphaChannel : MaskChannelMode.LuminanceWhiteDims;
        }

        const int bins = 16;
        try
        {
            using ID2D1Bitmap1 scratch1x1 = _d2dContext.CreateBitmap(
                new SizeI(1, 1),
                nint.Zero,
                0,
                new BitmapProperties1(
                    new Vortice.DCommon.PixelFormat(Format.R16G16B16A16_Float, Vortice.DCommon.AlphaMode.Premultiplied),
                    96f,
                    96f,
                    BitmapOptions.Target));

            // Pass 1: Alpha channel histogram on GPU
            float* alphaHist = stackalloc float[bins];
            using (ID2D1Effect histAlpha = CreateEffect(EffectGuids.Histogram))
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

            // If there is meaningful transparency (not 100% Alpha=255), use AlphaChannel directly.
            if (totalWeight > 0.001f && (opaqueFraction / totalWeight) < 0.999f)
            {
                return MaskChannelMode.AlphaChannel;
            }

            // Pass 2: Image is opaque (Alpha=255 everywhere). Measure GPU luminance distribution:
            // White background with black bars (meanLum > 0.5) -> LuminanceBlackDims; dark background -> LuminanceWhiteDims.
            float* lumHist = stackalloc float[bins];
            using (ID2D1Effect lumEffect = CreateEffect(EffectGuids.LuminanceToAlpha))
            using (ID2D1Effect histLum = CreateEffect(EffectGuids.Histogram))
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

            // If an opaque Alpha=255 image is a uniform solid color (e.g. a solid #000000 bar PNG),
            // there is no luminance contrast — use AlphaChannel so the entire layer rectangle dims.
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
            _d2dContext.Target = _swapChainTargetBitmap;
        }
    }

    private void PruneStaleEditCacheEntries(DimmingProfile workingProfile)
    {
        HashSet<Guid> activeIds = workingProfile.Layers.Select(l => l.Id).ToHashSet();
        List<Guid> toRemove = _editLayerCache.Keys.Where(id => !activeIds.Contains(id)).ToList();

        foreach (Guid id in toRemove)
        {
            _editLayerCache[id].Dispose();
            _editLayerCache.Remove(id);
        }
    }

    private void EnsureBakedTargetAllocated()
    {
        if (_d2dContext is null || _d3dDevice is null)
        {
            return;
        }

        if (_bakedOverlayBitmap is not null &&
            _bakedOverlayBitmap.PixelSize.Width == _width &&
            _bakedOverlayBitmap.PixelSize.Height == _height)
        {
            return;
        }

        DisposeAndNull(ref _bakedOverlayBitmap);
        DisposeAndNull(ref _bakedD3DTexture);

        var texDesc = new Texture2DDescription
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R16G16B16A16_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };

        _bakedD3DTexture = _d3dDevice.CreateTexture2D(texDesc);
        using IDXGISurface dxgiSurface = _bakedD3DTexture.QueryInterface<IDXGISurface>();

        var bakedProps = new BitmapProperties1(
            new Vortice.DCommon.PixelFormat(Format.R16G16B16A16_Float, Vortice.DCommon.AlphaMode.Premultiplied),
            96f,
            96f,
            BitmapOptions.Target);

        _bakedOverlayBitmap = _d2dContext.CreateBitmapFromDxgiSurface(dxgiSurface, bakedProps);
    }

    internal unsafe (float R, float G, float B, float A) ReadBakedPixelForSelfTest(int x, int y)
    {
        if (_d3dDevice is null || _d3dContext is null || _bakedD3DTexture is null)
        {
            throw new InvalidOperationException("Baked GPU texture is not available for readback.");
        }

        var stagingDesc = new Texture2DDescription
        {
            Width = 1,
            Height = 1,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R16G16B16A16_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        };

        using ID3D11Texture2D staging = _d3dDevice.CreateTexture2D(stagingDesc);
        var srcBox = new Box(x, y, 0, x + 1, y + 1, 1);
        _d3dContext.CopySubresourceRegion(staging, 0, 0, 0, 0, _bakedD3DTexture, 0, srcBox);

        MappedSubresource mapped = _d3dContext.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            ushort* halfPtr = (ushort*)mapped.DataPointer;
            float r = (float)BitConverter.UInt16BitsToHalf(halfPtr[0]);
            float g = (float)BitConverter.UInt16BitsToHalf(halfPtr[1]);
            float b = (float)BitConverter.UInt16BitsToHalf(halfPtr[2]);
            float a = (float)BitConverter.UInt16BitsToHalf(halfPtr[3]);
            return (r, g, b, a);
        }
        finally
        {
            _d3dContext.Unmap(staging, 0);
        }
    }

    private static unsafe void SetEffectProp<T>(ID2D1Effect effect, uint propIndex, T value) where T : unmanaged
    {
        effect.SetValue(propIndex, PropertyType.Unknown, &value, (uint)sizeof(T));
    }

    private void CreateDevicePipeline()
    {
        ReleaseDeviceResources();

        Result hr = D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            SupportedFeatureLevels,
            out _d3dDevice,
            out _d3dContext);

        if (hr.Failure)
        {
            D3D11.D3D11CreateDevice(
                null,
                DriverType.Warp,
                DeviceCreationFlags.BgraSupport,
                SupportedFeatureLevels,
                out _d3dDevice,
                out _d3dContext).CheckError();
        }

        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(FactoryType.SingleThreaded);

        using IDXGIDevice dxgiDevice = _d3dDevice!.QueryInterface<IDXGIDevice>();
        _d2dDevice = _d2dFactory.CreateDevice(dxgiDevice);
        _d2dContext = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
        _d2dContext.UnitMode = UnitMode.Pixels;

        using (IDXGIAdapter adapter = dxgiDevice.GetAdapter())
        using (IDXGIFactory2 dxgiFactory = adapter.GetParent<IDXGIFactory2>())
        {
            var swapChainDesc = new SwapChainDescription1
            {
                Width = (uint)_width,
                Height = (uint)_height,
                Format = Format.R16G16B16A16_Float,
                Stereo = false,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipSequential,
                AlphaMode = AlphaMode.Premultiplied,
                Flags = SwapChainFlags.None
            };

            _swapChain = dxgiFactory.CreateSwapChainForComposition(_d3dDevice, swapChainDesc);
        }

        ConfigureScRgbColorSpace();
        BindSwapChainBackBufferToD2D();

        _dCompDevice = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
        _dCompDevice.CreateTargetForHwnd(_hwnd, true, out _dCompTarget).CheckError();
        _dCompDevice.CreateVisual(out _rootVisual).CheckError();

        _rootVisual!.SetContent(_swapChain).CheckError();
        _dCompTarget!.SetRoot(_rootVisual).CheckError();
        _dCompDevice.Commit().CheckError();
        _isRootAttached = true;
    }

    private void ConfigureScRgbColorSpace()
    {
        IsHdrColorSpaceActive = false;
        if (_swapChain is null)
        {
            return;
        }

        using IDXGISwapChain3? swapChain3 = _swapChain.QueryInterfaceOrNull<IDXGISwapChain3>();
        if (swapChain3 is null)
        {
            return;
        }

        SwapChainColorSpaceSupportFlags support = swapChain3.CheckColorSpaceSupport(ColorSpaceType.RgbFullG10NoneP709);
        if ((support & SwapChainColorSpaceSupportFlags.Present) != 0)
        {
            swapChain3.SetColorSpace1(ColorSpaceType.RgbFullG10NoneP709);
            IsHdrColorSpaceActive = true;
        }
    }

    private void BindSwapChainBackBufferToD2D()
    {
        if (_swapChain is null || _d2dContext is null)
        {
            return;
        }

        using IDXGISurface backBuffer = _swapChain.GetBuffer<IDXGISurface>(0);
        var targetProps = new BitmapProperties1(
            new Vortice.DCommon.PixelFormat(Format.R16G16B16A16_Float, Vortice.DCommon.AlphaMode.Premultiplied),
            96f,
            96f,
            BitmapOptions.Target | BitmapOptions.CannotDraw);

        _swapChainTargetBitmap = _d2dContext.CreateBitmapFromDxgiSurface(backBuffer, targetProps);
        _d2dContext.Target = _swapChainTargetBitmap;
    }

    private static bool IsDeviceLost(Result hr)
    {
        const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
        const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);
        const int D2DERR_RECREATE_TARGET = unchecked((int)0x8899000C);

        return hr.Code is DXGI_ERROR_DEVICE_REMOVED or DXGI_ERROR_DEVICE_RESET or D2DERR_RECREATE_TARGET;
    }

    private void HandleDeviceLost()
    {
        CreateDevicePipeline();
        DeviceRecreated?.Invoke(this, EventArgs.Empty);
    }

    private void ReleaseDeviceResources()
    {
        if (_d2dContext is not null)
        {
            _d2dContext.Target = null;
        }

        if (_dCompTarget is not null && _dCompDevice is not null && _isRootAttached)
        {
            try
            {
                _dCompTarget.SetRoot(null);
                _dCompDevice.Commit();
            }
            catch
            {
                // Ignore teardown errors during device loss or window destruction.
            }
        }

        _isRootAttached = false;

        ClearIndependentLayers();
        UnloadEditWorkspace();
        DisposeAndNull(ref _bakedOverlayBitmap);
        DisposeAndNull(ref _bakedD3DTexture);
        DisposeAndNull(ref _swapChainTargetBitmap);
        DisposeAndNull(ref _rootVisual);
        DisposeAndNull(ref _dCompTarget);
        DisposeAndNull(ref _dCompDevice);
        DisposeAndNull(ref _swapChain);
        DisposeAndNull(ref _d2dContext);
        DisposeAndNull(ref _d2dDevice);
        DisposeAndNull(ref _d2dFactory);
        DisposeAndNull(ref _d3dContext);
        DisposeAndNull(ref _d3dDevice);
    }

    private static void DisposeAndNull<T>(ref T? disposable) where T : class, IDisposable
    {
        T? copy = disposable;
        disposable = null;
        copy?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleaseDeviceResources();
    }
}
