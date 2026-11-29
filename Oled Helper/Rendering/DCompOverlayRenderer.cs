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
/// Ultra-low-VRAM 100% GPU Direct3D 11 + Direct2D + DirectComposition overlay renderer:
/// - Runtime (Baked or Independent): Allocates ZERO <c>IDXGISwapChain</c> buffers! Renders pure-black (#000000)
///   premultiplied alpha into compact <c>B8G8R8A8_UNorm</c> <c>IDCompositionSurface</c>(s) cropped strictly to the
///   bounding box of active masks, then invokes <c>ID2D1Device.ClearResources()</c> + <c>IDXGIDevice3.Trim()</c>.
/// - Edit Mode: Lazily creates a swap chain only while live-previewing unbaked changes on the monitor,
///   then destroys it immediately upon Save or Cancel.
/// </summary>
public sealed class DCompOverlayRenderer : IOverlayRenderer
{
    private static readonly FeatureLevel[] SupportedFeatureLevels =
    [
        FeatureLevel.Level_11_1,
        FeatureLevel.Level_11_0
    ];

    private enum VisualTreeMode
    {
        None,
        BakedSurface,
        IndependentSurfaces,
        EditSwapChain
    }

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
        public required int Width { get; init; }
        public required int Height { get; init; }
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

    private VisualTreeMode _visualMode = VisualTreeMode.None;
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
    private IDCompositionDevice? _dCompDevice;
    private IDCompositionTarget? _dCompTarget;
    private IDCompositionVisual? _rootVisual;

    // Compact Baked Runtime surface (cropped strictly to union bounding box of active masks)
    private IDCompositionSurface? _bakedCompSurface;
    private IDCompositionVisual? _bakedCompVisual;
    private IDCompositionEffectGroup? _bakedCompEffectGroup;
    private int _bakedRegionX;
    private int _bakedRegionY;
    private int _bakedRegionW;
    private int _bakedRegionH;

    // Lazy Edit Mode swap chain (allocated ONLY during unbaked live monitor preview; null in Overlay Active runtime!)
    private IDXGISwapChain1? _editSwapChain;
    private ID2D1Bitmap1? _editSwapChainTargetBitmap;

    // Optional self-test readback buffer (null in production runs)
    private ID3D11Texture2D? _selfTestReadbackTexture;

    public bool IsInitialized => _d3dDevice is not null && _d2dContext is not null && _dCompDevice is not null;
    public bool IsHdrColorSpaceActive { get; private set; }
    public bool HasBakedTexture => _bakedCompSurface is not null;
    public bool HasIndependentLayers => _independentLayerNodes.Count > 0;
    public int IndependentLayerCount => _independentLayerNodes.Count;
    public int LoadedEditLayerBitmapCount => _editLayerCache.Count;

    internal bool RetainSelfTestReadbackTexture { get; set; }
    internal bool IsEditSwapChainAllocated => _editSwapChain is not null;
    internal long ActiveRuntimeVramBytesEstimate
    {
        get
        {
            long bytes = 0;
            if (_bakedCompSurface is not null)
            {
                bytes += (long)_bakedRegionW * _bakedRegionH * 4L;
            }
            foreach (IndependentLayerVisualNode node in _independentLayerNodes)
            {
                bytes += (long)node.Width * node.Height * 4L;
            }
            if (_editSwapChain is not null)
            {
                bytes += (long)_width * _height * 4L * 2L;
            }
            return bytes;
        }
    }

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

        ClearBakedOverlay();
        ClearIndependentLayers();
        ReleaseEditSwapChain();
        QueryOutputHdrState();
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
        if (!IsInitialized || _d2dContext is null || _d3dDevice is null || _dCompDevice is null)
        {
            return warnings;
        }

        ClearIndependentLayers();
        ReleaseEditSwapChain();

        List<MaskRegionLayer> enabledLayers = profile.Layers
            .Where(l => l.IsEnabled && !string.IsNullOrWhiteSpace(l.PngFilePath))
            .ToList();

        if (enabledLayers.Count == 0)
        {
            ClearBakedOverlay();
            ResetProfileBakeRegion(profile);
            UnloadEditWorkspace();
            DeleteFileBestEffort(outputBakedPngPath);
            TrimGpuResources();
            return warnings;
        }

        try
        {
            PreloadLayerBitmapsAndAnalyze(enabledLayers, maskSource, resolveMaskPath, warnings);

            if (!TryComputeUnionBounds(profile, enabledLayers, out int unionX, out int unionY, out int unionW, out int unionH))
            {
                ClearBakedOverlay();
                ResetProfileBakeRegion(profile);
                DeleteFileBestEffort(outputBakedPngPath);
                return warnings;
            }

            // Render onto a temporary cropped B8G8R8A8_UNorm GPU texture so we can both populate the
            // DirectComposition surface AND encode cropped baked_overlay.png, then immediately free the texture!
            var tempDesc = new Texture2DDescription
            {
                Width = (uint)unionW,
                Height = (uint)unionH,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None
            };

            ID3D11Texture2D? tempTex = _d3dDevice.CreateTexture2D(tempDesc);
            try
            {
                using (IDXGISurface tempDxgi = tempTex.QueryInterface<IDXGISurface>())
                {
                    var targetProps = new BitmapProperties1(
                        new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                        96f,
                        96f,
                        BitmapOptions.Target);

                    using ID2D1Bitmap1 tempTargetBmp = _d2dContext.CreateBitmapFromDxgiSurface(tempDxgi, targetProps);
                    _d2dContext.Target = tempTargetBmp;
                    _d2dContext.BeginDraw();
                    _d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));

                    ComposeLayersOntoCurrentTarget(
                        profile,
                        enabledLayers,
                        maskSource,
                        resolveMaskPath,
                        warnings,
                        originOffsetX: -unionX,
                        originOffsetY: -unionY);

                    Result hr = _d2dContext.EndDraw();
                    _d2dContext.Target = null;
                    if (IsDeviceLost(hr))
                    {
                        HandleDeviceLost();
                        return warnings;
                    }
                    hr.CheckError();

                    if (!string.IsNullOrWhiteSpace(outputBakedPngPath))
                    {
                        SaveBitmapToPng(tempTargetBmp, unionW, unionH, outputBakedPngPath, warnings);
                    }

                    UploadBitmapToBakedCompSurface(tempTargetBmp, unionX, unionY, unionW, unionH);
                }

                profile.BakedWidth = _width;
                profile.BakedHeight = _height;
                profile.BakedRegionX = unionX;
                profile.BakedRegionY = unionY;
                profile.BakedRegionWidth = unionW;
                profile.BakedRegionHeight = unionH;

                if (RetainSelfTestReadbackTexture)
                {
                    DisposeAndNull(ref _selfTestReadbackTexture);
                    _selfTestReadbackTexture = tempTex;
                    tempTex = null;
                }
            }
            finally
            {
                _d2dContext.Target = null;
                tempTex?.Dispose();
            }

            AttachBakedVisualTree();
        }
        finally
        {
            UnloadEditWorkspace();
            TrimGpuResources();
        }

        return warnings;
    }

    public bool TryLoadBakedOverlayFromFile(
        string bakedPngPath,
        IMaskSource maskSource,
        int regionX,
        int regionY,
        int expectedRegionWidth,
        int expectedRegionHeight)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(maskSource);

        if (!IsInitialized || _d2dContext is null || _d3dDevice is null || _dCompDevice is null || string.IsNullOrWhiteSpace(bakedPngPath))
        {
            return false;
        }

        if (expectedRegionWidth <= 0 || expectedRegionHeight <= 0)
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
            if (info.Width != expectedRegionWidth || info.Height != expectedRegionHeight)
            {
                return false;
            }

            ClearIndependentLayers();
            ReleaseEditSwapChain();

            using ID2D1Bitmap1 loadedGpuBitmap = maskSource.LoadGpuBitmap(_d2dContext, fullPath, out _);
            UploadBitmapToBakedCompSurface(loadedGpuBitmap, regionX, regionY, expectedRegionWidth, expectedRegionHeight);

            if (RetainSelfTestReadbackTexture)
            {
                PopulateSelfTestReadbackFromBitmap(loadedGpuBitmap, expectedRegionWidth, expectedRegionHeight);
            }

            AttachBakedVisualTree();
            UnloadEditWorkspace();
            TrimGpuResources();
            return true;
        }
        catch
        {
            _d2dContext.Target = null;
            return false;
        }
    }

    public void ClearBakedOverlay()
    {
        if (_visualMode == VisualTreeMode.BakedSurface && _rootVisual is not null)
        {
            try
            {
                _rootVisual.RemoveAllVisuals();
                _dCompDevice?.Commit();
            }
            catch
            {
                // Ignore teardown errors
            }
            _visualMode = VisualTreeMode.None;
        }

        if (_bakedCompVisual is not null)
        {
            try
            {
                _bakedCompVisual.SetEffect(null);
                _bakedCompVisual.SetContent(null);
            }
            catch
            {
                // Ignore teardown errors
            }
        }

        DisposeAndNull(ref _bakedCompEffectGroup);
        DisposeAndNull(ref _bakedCompVisual);
        DisposeAndNull(ref _bakedCompSurface);
        DisposeAndNull(ref _selfTestReadbackTexture);
        _bakedRegionX = 0;
        _bakedRegionY = 0;
        _bakedRegionW = 0;
        _bakedRegionH = 0;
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
        if (!IsInitialized || _d2dContext is null)
        {
            return warnings;
        }

        EnsureEditSwapChainAllocated();
        if (_editSwapChain is null || _editSwapChainTargetBitmap is null)
        {
            return warnings;
        }

        AttachEditSwapChainVisualTree();
        PruneStaleEditCacheEntries(workingProfile);

        List<MaskRegionLayer> enabledLayers = workingProfile.Layers
            .Where(l => l.IsEnabled && !string.IsNullOrWhiteSpace(l.PngFilePath))
            .ToList();

        if (enabledLayers.Count > 0)
        {
            PreloadLayerBitmapsAndAnalyze(enabledLayers, maskSource, resolveMaskPath, warnings);
        }

        _d2dContext.Target = _editSwapChainTargetBitmap;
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
        _d2dContext.Target = null;
        if (IsDeviceLost(endHr))
        {
            HandleDeviceLost();
            return warnings;
        }
        endHr.CheckError();

        Result presentHr = _editSwapChain.Present(0, PresentFlags.None);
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

        ReleaseEditSwapChain();
    }

    public void RenderBaked(HoverRevealState hoverState)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsInitialized || _bakedCompSurface is null || _bakedCompEffectGroup is null || _dCompDevice is null)
        {
            return;
        }

        AttachBakedVisualTree();

        float opacity = hoverState.IsActive
            ? Math.Clamp(hoverState.RevealOpacityMultiplier, 0f, 1f)
            : 1f;

        _bakedCompEffectGroup.SetOpacity(opacity).CheckError();
        _dCompDevice.Commit().CheckError();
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
            TrimGpuResources();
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

                // Pure-black (R=0, G=0, B=0) premultiplied alpha in B8G8R8A8_UNorm uses 50% less VRAM and GPU bandwidth
                // than FP16 while remaining 100% HDR/scRGB safe (0 RGB never triggers SDR white-level boost).
                _dCompDevice.CreateSurface(
                    (uint)surfW,
                    (uint)surfH,
                    Format.B8G8R8A8_UNorm,
                    AlphaMode.Premultiplied,
                    out IDCompositionSurface surface).CheckError();

                bool begun = false;
                try
                {
                    using IDXGISurface dxgiSurface = surface.BeginDraw<IDXGISurface>(null, out Int2 updateOffset);
                    begun = true;

                    var targetProps = new BitmapProperties1(
                        new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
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
                    _d2dContext.Target = null;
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
                        Width = surfW,
                        Height = surfH,
                        Surface = surface,
                        Visual = visual,
                        EffectGroup = effectGroup
                    };
                    _independentLayerNodes.Add(node);
                    _independentLayerById[layer.Id] = node;
                }
                catch
                {
                    _d2dContext.Target = null;
                    if (begun)
                    {
                        try { surface.EndDraw(); } catch { /* Best effort */ }
                    }
                    surface.Dispose();
                    throw;
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"Layer '{layer.Name}' failed to load: {ex.Message}");
            }
        }

        PresentIndependentLayers();
        TrimGpuResources();
        return warnings;
    }

    public void PresentIndependentLayers()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsInitialized || _dCompDevice is null || _rootVisual is null)
        {
            return;
        }

        if (_visualMode != VisualTreeMode.IndependentSurfaces)
        {
            _rootVisual.SetContent(null).CheckError();
            _rootVisual.RemoveAllVisuals().CheckError();
            foreach (IndependentLayerVisualNode node in _independentLayerNodes)
            {
                _rootVisual.AddVisual(node.Visual, false, null).CheckError();
            }
            _visualMode = VisualTreeMode.IndependentSurfaces;
            _dCompDevice.Commit().CheckError();
        }
    }

    public void ClearIndependentLayers()
    {
        if (_rootVisual is not null && _visualMode == VisualTreeMode.IndependentSurfaces)
        {
            try
            {
                _rootVisual.RemoveAllVisuals();
                _dCompDevice?.Commit();
            }
            catch
            {
                // Best effort during teardown or device lost
            }
            _visualMode = VisualTreeMode.None;
        }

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

    public void TrimGpuResources()
    {
        if (_disposed) return;

        try
        {
            if (_d2dContext is not null)
            {
                _d2dContext.Target = null;
            }
            _d2dDevice?.ClearResources(0);

            if (_d3dContext is not null)
            {
                _d3dContext.ClearState();
                _d3dContext.Flush();
            }

            if (_d3dDevice is not null)
            {
                using IDXGIDevice3? dxgi3 = _d3dDevice.QueryInterfaceOrNull<IDXGIDevice3>();
                dxgi3?.Trim();
            }
        }
        catch
        {
            // Ignore driver-specific trim errors.
        }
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

    private void UploadBitmapToBakedCompSurface(ID2D1Bitmap1 sourceBitmap, int regionX, int regionY, int regionW, int regionH)
    {
        if (_dCompDevice is null || _d2dContext is null)
        {
            return;
        }

        ClearBakedOverlay();

        _dCompDevice.CreateSurface(
            (uint)regionW,
            (uint)regionH,
            Format.B8G8R8A8_UNorm,
            AlphaMode.Premultiplied,
            out IDCompositionSurface surface).CheckError();

        bool begun = false;
        try
        {
            using IDXGISurface dxgiSurface = surface.BeginDraw<IDXGISurface>(null, out Int2 updateOffset);
            begun = true;

            var targetProps = new BitmapProperties1(
                new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                96f,
                96f,
                BitmapOptions.Target | BitmapOptions.CannotDraw);

            using ID2D1Bitmap1 surfTarget = _d2dContext.CreateBitmapFromDxgiSurface(dxgiSurface, targetProps);
            _d2dContext.Target = surfTarget;
            _d2dContext.BeginDraw();
            _d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));

            var destRect = new Rect(updateOffset.X, updateOffset.Y, regionW, regionH);
            _d2dContext.DrawBitmap(sourceBitmap, destRect, 1f, InterpolationMode.NearestNeighbor, null, null);

            Result hr = _d2dContext.EndDraw();
            _d2dContext.Target = null;
            hr.CheckError();

            surface.EndDraw().CheckError();
            begun = false;

            _dCompDevice.CreateVisual(out IDCompositionVisual visual).CheckError();
            _dCompDevice.CreateEffectGroup(out IDCompositionEffectGroup effectGroup).CheckError();

            visual.SetOffsetX(regionX).CheckError();
            visual.SetOffsetY(regionY).CheckError();
            visual.SetContent(surface).CheckError();
            effectGroup.SetOpacity(1.0f).CheckError();
            visual.SetEffect(effectGroup).CheckError();

            _bakedCompSurface = surface;
            _bakedCompVisual = visual;
            _bakedCompEffectGroup = effectGroup;
            _bakedRegionX = regionX;
            _bakedRegionY = regionY;
            _bakedRegionW = regionW;
            _bakedRegionH = regionH;
        }
        catch
        {
            _d2dContext.Target = null;
            if (begun)
            {
                try { surface.EndDraw(); } catch { /* Best effort */ }
            }
            surface.Dispose();
            throw;
        }
    }

    private void AttachBakedVisualTree()
    {
        if (_rootVisual is null || _dCompDevice is null || _bakedCompVisual is null)
        {
            return;
        }

        if (_visualMode != VisualTreeMode.BakedSurface)
        {
            _rootVisual.SetContent(null).CheckError();
            _rootVisual.RemoveAllVisuals().CheckError();
            _rootVisual.AddVisual(_bakedCompVisual, false, null).CheckError();
            _visualMode = VisualTreeMode.BakedSurface;
            _dCompDevice.Commit().CheckError();
        }
    }

    private void AttachEditSwapChainVisualTree()
    {
        if (_rootVisual is null || _dCompDevice is null || _editSwapChain is null)
        {
            return;
        }

        if (_visualMode != VisualTreeMode.EditSwapChain)
        {
            _rootVisual.RemoveAllVisuals().CheckError();
            _rootVisual.SetContent(_editSwapChain).CheckError();
            _visualMode = VisualTreeMode.EditSwapChain;
            _dCompDevice.Commit().CheckError();
        }
    }

    private void EnsureEditSwapChainAllocated()
    {
        if (_editSwapChain is not null && _editSwapChainTargetBitmap is not null)
        {
            return;
        }

        if (_d3dDevice is null || _d2dContext is null)
        {
            return;
        }

        ReleaseEditSwapChain();

        using IDXGIDevice dxgiDevice = _d3dDevice.QueryInterface<IDXGIDevice>();
        using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
        using IDXGIFactory2 dxgiFactory = adapter.GetParent<IDXGIFactory2>();

        var swapChainDesc = new SwapChainDescription1
        {
            Width = (uint)_width,
            Height = (uint)_height,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Premultiplied,
            Flags = SwapChainFlags.None
        };

        _editSwapChain = dxgiFactory.CreateSwapChainForComposition(_d3dDevice, swapChainDesc);
        using IDXGISurface backBuffer = _editSwapChain.GetBuffer<IDXGISurface>(0);
        var targetProps = new BitmapProperties1(
            new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            96f,
            96f,
            BitmapOptions.Target | BitmapOptions.CannotDraw);

        _editSwapChainTargetBitmap = _d2dContext.CreateBitmapFromDxgiSurface(backBuffer, targetProps);
    }

    private void ReleaseEditSwapChain()
    {
        if (_d2dContext is not null && ReferenceEquals(_d2dContext.Target, _editSwapChainTargetBitmap))
        {
            _d2dContext.Target = null;
        }

        if (_visualMode == VisualTreeMode.EditSwapChain && _rootVisual is not null)
        {
            try
            {
                _rootVisual.SetContent(null);
                _dCompDevice?.Commit();
            }
            catch
            {
                // Ignore teardown errors
            }
            _visualMode = VisualTreeMode.None;
        }

        DisposeAndNull(ref _editSwapChainTargetBitmap);
        DisposeAndNull(ref _editSwapChain);
    }

    private bool TryComputeUnionBounds(
        DimmingProfile profile,
        IReadOnlyList<MaskRegionLayer> enabledLayers,
        out int unionX,
        out int unionY,
        out int unionW,
        out int unionH)
    {
        int minLeft = _width;
        int minTop = _height;
        int maxRight = 0;
        int maxBottom = 0;
        bool any = false;

        foreach (MaskRegionLayer layer in enabledLayers)
        {
            float effDim = (float)layer.ResolveEffectiveDimming(profile.GlobalDimmingStrength);
            if (effDim <= 0.0005f || !_editLayerCache.TryGetValue(layer.Id, out CachedGpuLayerBitmap? gpuLayer))
            {
                continue;
            }

            (float scaleX, float scaleY, float uniformScale) = layer.ComputeScaleForMonitor(_width, _height);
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

            int left = Math.Clamp((int)MathF.Floor(scaledOffsetX) - pad, 0, _width);
            int top = Math.Clamp((int)MathF.Floor(scaledOffsetY) - pad, 0, _height);
            int right = Math.Clamp((int)MathF.Ceiling(scaledOffsetX + scaledW) + pad, 0, _width);
            int bottom = Math.Clamp((int)MathF.Ceiling(scaledOffsetY + scaledH) + pad, 0, _height);

            if (right > left && bottom > top)
            {
                if (left < minLeft) minLeft = left;
                if (top < minTop) minTop = top;
                if (right > maxRight) maxRight = right;
                if (bottom > maxBottom) maxBottom = bottom;
                any = true;
            }
        }

        if (!any || maxRight <= minLeft || maxBottom <= minTop)
        {
            unionX = 0;
            unionY = 0;
            unionW = 0;
            unionH = 0;
            return false;
        }

        unionX = minLeft;
        unionY = minTop;
        unionW = maxRight - minLeft;
        unionH = maxBottom - minTop;
        return true;
    }

    private void SaveBitmapToPng(ID2D1Bitmap1 bitmap, int pixelWidth, int pixelHeight, string outputPngPath, List<string> warnings)
    {
        if (_d2dDevice is null || pixelWidth <= 0 || pixelHeight <= 0)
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
            warnings.Add($"Failed to save baked_overlay.png: {ex.Message}");
        }
    }

    private void ComposeLayersOntoCurrentTarget(
        DimmingProfile profile,
        IReadOnlyList<MaskRegionLayer> enabledLayers,
        IMaskSource maskSource,
        Func<string, string>? resolveMaskPath,
        List<string> warnings,
        float masterMultiplier = 1f,
        int originOffsetX = 0,
        int originOffsetY = 0)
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
            float scaledOffsetX = (layer.OffsetX * scaleX) + originOffsetX;
            float scaledOffsetY = (layer.OffsetY * scaleY) + originOffsetY;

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

        D2DMatrix5x4 normMatrix = BuildPureBlackAlphaMatrix(channelMode, gain: 1f);

        using ID2D1Effect normalizeEffect = CreateEffect(EffectGuids.ColorMatrix);
        normalizeEffect.SetInput(0, sourceBitmap, true);
        SetEffectProp(normalizeEffect, (uint)ColorMatrixProperties.ColorMatrix, normMatrix);
        SetEffectProp(normalizeEffect, (uint)ColorMatrixProperties.AlphaMode, (uint)ColorMatrixAlphaMode.Premultiplied);
        SetEffectProp(normalizeEffect, (uint)ColorMatrixProperties.ClampOutput, 1);

        Matrix3x2 layerTransform = Matrix3x2.CreateScale(scaleX, scaleY) * Matrix3x2.CreateTranslation(scaledOffsetX, scaledOffsetY);
        AffineTransform2DInterpolationMode transformInterp = isScaled
            ? AffineTransform2DInterpolationMode.HighQualityCubic
            : AffineTransform2DInterpolationMode.Linear;

        using ID2D1Effect translateEffect = CreateEffect(EffectGuids.AffineTransform2D);
        translateEffect.SetInputEffect(0, normalizeEffect);
        SetEffectProp(translateEffect, (uint)AffineTransform2DProperties.TransformMatrix, layerTransform);
        SetEffectProp(translateEffect, (uint)AffineTransform2DProperties.BorderMode, (uint)BorderMode.Soft);
        SetEffectProp(translateEffect, (uint)AffineTransform2DProperties.InterpolationMode, (uint)transformInterp);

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

            if (overwriteLowerLayers && eraseMaskNode is not null)
            {
                using ID2D1Image eraseImage = eraseMaskNode.Output;
                _d2dContext.DrawImage(eraseImage, null, null, InterpolationMode.Linear, CompositeMode.DestinationOut);
            }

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
            if (_editLayerCache.TryGetValue(layer.Id, out CachedGpuLayerBitmap? existing))
            {
                if (string.Equals(existing.FullPath, fullPath, StringComparison.OrdinalIgnoreCase) &&
                    existing.LastWriteUtc == lastWrite)
                {
                    return existing;
                }

                existing.Dispose();
                _editLayerCache.Remove(layer.Id);
            }

            ID2D1Bitmap1 bitmap = maskSource.LoadGpuBitmap(_d2dContext, fullPath, out MaskImageInfo info);
            MaskChannelMode autoMode = (allowGpuHistogram && layer.ChannelMode == MaskChannelMode.Auto)
                ? DetectAutoChannelModeOnGpu(bitmap, info.HasAlphaChannel)
                : (info.HasAlphaChannel ? MaskChannelMode.AlphaChannel : MaskChannelMode.LuminanceWhiteDims);

            var created = new CachedGpuLayerBitmap
            {
                FullPath = fullPath,
                LastWriteUtc = lastWrite,
                ImageInfo = info,
                AutoResolvedChannelMode = autoMode,
                Bitmap = bitmap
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

            if (totalWeight > 0.001f && (opaqueFraction / totalWeight) < 0.999f)
            {
                return MaskChannelMode.AlphaChannel;
            }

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

    private void PopulateSelfTestReadbackFromBitmap(ID2D1Bitmap1 bitmap, int width, int height)
    {
        if (_d3dDevice is null || _d2dContext is null)
        {
            return;
        }

        DisposeAndNull(ref _selfTestReadbackTexture);
        var desc = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };

        _selfTestReadbackTexture = _d3dDevice.CreateTexture2D(desc);
        using IDXGISurface dxgi = _selfTestReadbackTexture.QueryInterface<IDXGISurface>();
        var targetProps = new BitmapProperties1(
            new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            96f,
            96f,
            BitmapOptions.Target);
        using ID2D1Bitmap1 targetBmp = _d2dContext.CreateBitmapFromDxgiSurface(dxgi, targetProps);
        _d2dContext.Target = targetBmp;
        _d2dContext.BeginDraw();
        _d2dContext.Clear(new Color4(0f, 0f, 0f, 0f));
        _d2dContext.DrawBitmap(bitmap, new Rect(0f, 0f, width, height), 1f, InterpolationMode.NearestNeighbor, null, null);
        _d2dContext.EndDraw();
        _d2dContext.Target = null;
    }

    internal unsafe (float R, float G, float B, float A) ReadBakedPixelForSelfTest(int x, int y)
    {
        if (_d3dDevice is null || _d3dContext is null || _selfTestReadbackTexture is null)
        {
            throw new InvalidOperationException("Self-test readback texture is not available (set RetainSelfTestReadbackTexture = true).");
        }

        int rx = x - _bakedRegionX;
        int ry = y - _bakedRegionY;
        if (rx < 0 || ry < 0 || rx >= _bakedRegionW || ry >= _bakedRegionH)
        {
            return (0f, 0f, 0f, 0f);
        }

        var stagingDesc = new Texture2DDescription
        {
            Width = 1,
            Height = 1,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        };

        using ID3D11Texture2D staging = _d3dDevice.CreateTexture2D(stagingDesc);
        var srcBox = new Box(rx, ry, 0, rx + 1, ry + 1, 1);
        _d3dContext.CopySubresourceRegion(staging, 0, 0, 0, 0, _selfTestReadbackTexture, 0, srcBox);

        MappedSubresource mapped = _d3dContext.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            byte* bytePtr = (byte*)mapped.DataPointer;
            float b = bytePtr[0] / 255f;
            float g = bytePtr[1] / 255f;
            float r = bytePtr[2] / 255f;
            float a = bytePtr[3] / 255f;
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

        DeviceCreationFlags creationFlags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.Singlethreaded;
        Result hr = D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            creationFlags,
            SupportedFeatureLevels,
            out _d3dDevice,
            out _d3dContext);

        if (hr.Failure)
        {
            D3D11.D3D11CreateDevice(
                null,
                DriverType.Warp,
                creationFlags,
                SupportedFeatureLevels,
                out _d3dDevice,
                out _d3dContext).CheckError();
        }

        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(FactoryType.SingleThreaded);

        using IDXGIDevice dxgiDevice = _d3dDevice!.QueryInterface<IDXGIDevice>();
        _d2dDevice = _d2dFactory.CreateDevice(dxgiDevice);
        // Prevent Direct2D from hoarding intermediate effect render targets in VRAM after EndDraw.
        _d2dDevice.MaximumTextureMemory = 0;

        _d2dContext = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
        _d2dContext.UnitMode = UnitMode.Pixels;

        QueryOutputHdrState();

        _dCompDevice = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
        _dCompDevice.CreateTargetForHwnd(_hwnd, true, out _dCompTarget).CheckError();
        _dCompDevice.CreateVisual(out _rootVisual).CheckError();

        _dCompTarget!.SetRoot(_rootVisual).CheckError();
        _dCompDevice.Commit().CheckError();
        _isRootAttached = true;
        _visualMode = VisualTreeMode.None;
    }

    private void QueryOutputHdrState()
    {
        IsHdrColorSpaceActive = false;
        if (_d3dDevice is null)
        {
            return;
        }

        try
        {
            using IDXGIDevice dxgiDevice = _d3dDevice.QueryInterface<IDXGIDevice>();
            using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
            if (adapter.EnumOutputs(0, out IDXGIOutput? output).Success && output is not null)
            {
                using IDXGIOutput safeOutput = output;
                using IDXGIOutput6? output6 = safeOutput.QueryInterfaceOrNull<IDXGIOutput6>();
                if (output6 is not null)
                {
                    ColorSpaceType cs = output6.Description1.ColorSpace;
                    IsHdrColorSpaceActive = cs is ColorSpaceType.RgbFullG2084NoneP2020 or ColorSpaceType.RgbFullG10NoneP709;
                }
            }
        }
        catch
        {
            // Ignore output enumeration errors on headless/virtual displays.
        }
    }

    private static void ResetProfileBakeRegion(DimmingProfile profile)
    {
        profile.BakedWidth = 0;
        profile.BakedHeight = 0;
        profile.BakedRegionX = 0;
        profile.BakedRegionY = 0;
        profile.BakedRegionWidth = 0;
        profile.BakedRegionHeight = 0;
    }

    private static void DeleteFileBestEffort(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch
        {
            // Best effort
        }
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
        _visualMode = VisualTreeMode.None;

        ClearIndependentLayers();
        ClearBakedOverlay();
        UnloadEditWorkspace();

        DisposeAndNull(ref _rootVisual);
        DisposeAndNull(ref _dCompTarget);
        DisposeAndNull(ref _dCompDevice);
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
