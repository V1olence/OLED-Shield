using System.IO;
using OledShield.Abstractions;
using OledShield.Infrastructure;
using OledShield.Models;
using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using AlphaMode = Vortice.DXGI.AlphaMode;
using FeatureLevel = Vortice.Direct3D.FeatureLevel;
using InterpolationMode = Vortice.Direct2D1.InterpolationMode;

namespace OledShield.Rendering;

/// <summary>
/// Event-driven DirectComposition presenter (<see cref="IOverlayRenderer"/>):
/// - Delegates offscreen layer composition, outward feathering, and PNG baking to <see cref="IOverlayBakePipeline"/>
///   so all intermediate GPU textures and D2D effects are deterministically freed after baking.
/// - Dirty-checks root attachment, visual tree mode, and opacity so <c>IDCompositionDevice.Commit()</c>
///   executes strictly on actual visual state changes (zero commits while static/idle).
/// - Reuses existing D3D11/D2D/DComp devices across monitor resize and DPI topology changes.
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

    private sealed class IndependentLayerVisualNode : IDisposable
    {
        public required Guid LayerId { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required IDCompositionSurface Surface { get; init; }
        public required IDCompositionVisual Visual { get; init; }
        public required IDCompositionEffectGroup EffectGroup { get; init; }
        public float LastStaticOpacity { get; set; } = 1.0f;
        public bool HasActiveAnimation { get; set; }

        public void Dispose()
        {
            try
            {
                Visual.SetEffect(null);
                Visual.SetContent(null);
            }
            catch
            {
                // Best effort during teardown or device reset
            }
            EffectGroup.Dispose();
            Visual.Dispose();
            Surface.Dispose();
        }
    }

    private readonly IOverlayBakePipeline _bakePipeline;
    private readonly bool _ownsBakePipeline;
    private readonly List<IndependentLayerVisualNode> _independentLayerNodes = [];
    private readonly Dictionary<Guid, IndependentLayerVisualNode> _independentLayerById = [];

    private VisualTreeMode _visualMode = VisualTreeMode.None;
    private nint _hwnd;
    private int _width;
    private int _height;
    private bool _isRootAttached;
    private bool _isCompositionDirty;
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
    private float _lastCommittedBakedOpacity = 1.0f;
    private int _bakedRegionX;
    private int _bakedRegionY;
    private int _bakedRegionW;
    private int _bakedRegionH;

    // Lazy Edit Mode swap chain (allocated ONLY during unbaked live monitor preview; null in Overlay Active runtime!)
    private IDXGISwapChain1? _editSwapChain;
    private ID2D1Bitmap1? _editSwapChainTargetBitmap;

    // Optional self-test readback buffer (null in production runs)
    private ID3D11Texture2D? _selfTestReadbackTexture;

    public DCompOverlayRenderer(IOverlayBakePipeline? bakePipeline = null)
    {
        if (bakePipeline is null)
        {
            _bakePipeline = new D2DOverlayBakePipeline();
            _ownsBakePipeline = true;
        }
        else
        {
            _bakePipeline = bakePipeline;
            _ownsBakePipeline = false;
        }
    }

    public bool IsInitialized => _d3dDevice is not null && _d2dContext is not null && _dCompDevice is not null;
    public bool IsHdrColorSpaceActive { get; private set; }
    public bool HasBakedTexture => _bakedCompSurface is not null;
    public bool HasIndependentLayers => _independentLayerNodes.Count > 0;
    public int IndependentLayerCount => _independentLayerNodes.Count;
    public int LoadedEditLayerBitmapCount => _bakePipeline.LoadedEditLayerBitmapCount;

    internal int CompositionCommitCount { get; private set; }
    internal bool RetainSelfTestReadbackTexture { get; set; }
    internal bool IsEditSwapChainAllocated => _editSwapChain is not null;

    /// <summary>
    /// Queries WDDM kernel per-process local GPU video memory usage via <see cref="IDXGIAdapter3.QueryVideoMemoryInfo"/>.
    /// </summary>
    internal long QueryProcessVramBytes()
    {
        if (_d3dDevice is null)
        {
            return 0;
        }

        try
        {
            using IDXGIDevice dxgiDevice = _d3dDevice.QueryInterface<IDXGIDevice>();
            using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
            using IDXGIAdapter3? adapter3 = adapter.QueryInterfaceOrNull<IDXGIAdapter3>();
            if (adapter3 is not null)
            {
                QueryVideoMemoryInfo memInfo = adapter3.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
                return (long)memInfo.CurrentUsage;
            }
        }
        catch
        {
            // Fallback on software/WARP adapters
        }

        return ActiveRuntimeVramBytesEstimate;
    }

    internal long ActiveRuntimeVramBytesEstimate
    {
        get
        {
            long bytes = 0;
            if (_bakedCompSurface is not null)
            {
                bytes += (long)_bakedRegionW * _bakedRegionH * 4L;
            }
            for (int i = 0; i < _independentLayerNodes.Count; i++)
            {
                IndependentLayerVisualNode node = _independentLayerNodes[i];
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

        // Reuse D3D11/D2D/DComp devices; if physical pixel dimensions are unchanged (e.g. secondary monitor
        // changed or pure virtual-desktop offset moved), keep existing GPU surfaces intact!
        if (clampedWidth == _width && clampedHeight == _height)
        {
            QueryOutputHdrState();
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

        ClearIndependentLayers(commitImmediately: false);
        ReleaseEditSwapChain(commitImmediately: false);

        try
        {
            OffscreenBakeResult bakeResult = _bakePipeline.BakeToOffscreenTexture(
                profile,
                _width,
                _height,
                maskSource,
                resolveMaskPath,
                outputBakedPngPath,
                warnings);

            if (IsDeviceLost(bakeResult.DrawResult))
            {
                bakeResult.Texture?.Dispose();
                HandleDeviceLost();
                return warnings;
            }
            bakeResult.DrawResult.CheckError();

            if (!bakeResult.HasContent || bakeResult.Texture is null)
            {
                ClearBakedOverlay();
                ResetProfileBakeRegion(profile);
                DeleteFileBestEffort(outputBakedPngPath);
                return warnings;
            }

            ID3D11Texture2D? offscreenTex = bakeResult.Texture;
            PixelRect bounds = bakeResult.CroppedBounds;
            try
            {
                using (IDXGISurface tempDxgi = offscreenTex.QueryInterface<IDXGISurface>())
                {
                    var sourceProps = new BitmapProperties1(
                        new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                        96f,
                        96f,
                        BitmapOptions.None);

                    using ID2D1Bitmap1 tempSourceBmp = _d2dContext.CreateBitmapFromDxgiSurface(tempDxgi, sourceProps);
                    UploadBitmapToBakedCompSurface(tempSourceBmp, bounds.Left, bounds.Top, bounds.Width, bounds.Height);
                }

                profile.BakedWidth = _width;
                profile.BakedHeight = _height;
                profile.BakedRegionX = bounds.Left;
                profile.BakedRegionY = bounds.Top;
                profile.BakedRegionWidth = bounds.Width;
                profile.BakedRegionHeight = bounds.Height;

                if (RetainSelfTestReadbackTexture)
                {
                    DisposeAndNull(ref _selfTestReadbackTexture);
                    _selfTestReadbackTexture = offscreenTex;
                    offscreenTex = null;
                }
            }
            finally
            {
                _d2dContext.Target = null;
                offscreenTex?.Dispose();
            }

            AttachBakedVisualTree();
            CommitIfDirty();
        }
        finally
        {
            _bakePipeline.ReleaseIntermediateResources();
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
            // Single-pass dimension verification + WIC->GPU upload (avoids opening file & WIC decoder twice).
            using ID2D1Bitmap1? loadedGpuBitmap = maskSource.TryLoadGpuBitmapWithExpectedSize(
                _d2dContext,
                bakedPngPath,
                expectedRegionWidth,
                expectedRegionHeight,
                out _);

            if (loadedGpuBitmap is null)
            {
                return false;
            }

            ClearIndependentLayers(commitImmediately: false);
            ReleaseEditSwapChain(commitImmediately: false);

            UploadBitmapToBakedCompSurface(loadedGpuBitmap, regionX, regionY, expectedRegionWidth, expectedRegionHeight);

            if (RetainSelfTestReadbackTexture)
            {
                PopulateSelfTestReadbackFromBitmap(loadedGpuBitmap, expectedRegionWidth, expectedRegionHeight);
            }

            AttachBakedVisualTree();
            CommitIfDirty();

            _bakePipeline.ReleaseIntermediateResources();
            maskSource.TrimCache();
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
        ClearBakedOverlayCore(commitImmediately: true);
    }

    private void ClearBakedOverlayCore(bool commitImmediately)
    {
        if (_visualMode == VisualTreeMode.BakedSurface && _rootVisual is not null)
        {
            try
            {
                _rootVisual.RemoveAllVisuals();
                _isCompositionDirty = true;
                if (commitImmediately)
                {
                    CommitIfDirty();
                }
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
        _lastCommittedBakedOpacity = 1.0f;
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
        CommitIfDirty();

        float hoverMultiplier = hoverState.IsActive
            ? Math.Clamp(hoverState.RevealOpacityMultiplier, 0f, 1f)
            : 1f;

        Result endHr = _bakePipeline.ComposeEditPreviewOntoTarget(
            _editSwapChainTargetBitmap,
            workingProfile,
            _width,
            _height,
            maskSource,
            resolveMaskPath,
            hoverMultiplier,
            warnings);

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
        _bakePipeline.ReleaseIntermediateResources();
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

        // Strictly avoid redundant DComp SetOpacity + Commit calls when static opacity has not changed!
        if (MathF.Abs(opacity - _lastCommittedBakedOpacity) > 0.0005f)
        {
            _bakedCompEffectGroup.SetOpacity(opacity).CheckError();
            _lastCommittedBakedOpacity = opacity;
            _isCompositionDirty = true;
        }

        CommitIfDirty();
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

        ClearBakedOverlayCore(commitImmediately: false);
        ClearIndependentLayers(commitImmediately: false);
        _bakePipeline.ReleaseIntermediateResources();
        ReleaseEditSwapChain(commitImmediately: false);

        List<MaskRegionLayer> allLayers = profile.Layers;
        bool anyEnabled = false;
        for (int i = 0; i < allLayers.Count; i++)
        {
            if (allLayers[i].IsEnabled && !string.IsNullOrWhiteSpace(allLayers[i].PngFilePath))
            {
                anyEnabled = true;
                break;
            }
        }

        if (!anyEnabled)
        {
            CommitIfDirty();
            TrimGpuResources();
            return warnings;
        }

        try
        {
            // Build visuals bottom-to-top so index 0 (top of UI list) renders on top in DirectComposition Z-order.
            for (int i = allLayers.Count - 1; i >= 0; i--)
            {
                MaskRegionLayer layer = allLayers[i];
                if (!layer.IsEnabled || string.IsNullOrWhiteSpace(layer.PngFilePath))
                {
                    continue;
                }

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

                    var surfBounds = new PixelRect(
                        (int)MathF.Floor(scaledOffsetX) - pad,
                        (int)MathF.Floor(scaledOffsetY) - pad,
                        (int)MathF.Ceiling(scaledOffsetX + scaledW) + pad,
                        (int)MathF.Ceiling(scaledOffsetY + scaledH) + pad).Clamp(_width, _height);

                    if (surfBounds.IsEmpty)
                    {
                        continue;
                    }

                    // Pure-black (R=0, G=0, B=0) premultiplied alpha in B8G8R8A8_UNorm uses 50% less VRAM and GPU bandwidth
                    // than FP16 while remaining 100% HDR/scRGB safe (0 RGB never triggers SDR white-level boost).
                    _dCompDevice.CreateSurface(
                        (uint)surfBounds.Width,
                        (uint)surfBounds.Height,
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
                        Result drawHr = _bakePipeline.RenderSingleLayerOntoTarget(
                            surfTargetBmp,
                            gpuBmp,
                            scaleX,
                            scaleY,
                            scaledOffsetX - surfBounds.Left + updateOffset.X,
                            scaledOffsetY - surfBounds.Top + updateOffset.Y,
                            MaskChannelMode.AlphaChannel,
                            effectiveDimming,
                            scaledFeatherSizePx,
                            featherStrength);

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

                        visual.SetOffsetX(surfBounds.Left).CheckError();
                        visual.SetOffsetY(surfBounds.Top).CheckError();
                        visual.SetContent(surface).CheckError();
                        effectGroup.SetOpacity(1.0f).CheckError();
                        visual.SetEffect(effectGroup).CheckError();

                        var node = new IndependentLayerVisualNode
                        {
                            LayerId = layer.Id,
                            Width = surfBounds.Width,
                            Height = surfBounds.Height,
                            Surface = surface,
                            Visual = visual,
                            EffectGroup = effectGroup,
                            LastStaticOpacity = 1.0f,
                            HasActiveAnimation = false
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

            // Force visual tree rebuild with the newly created per-layer visuals.
            _visualMode = VisualTreeMode.None;
            PresentIndependentLayers();
        }
        finally
        {
            _bakePipeline.ReleaseIntermediateResources();
            maskSource.TrimCache();
            TrimGpuResources();
        }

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
            for (int i = 0; i < _independentLayerNodes.Count; i++)
            {
                _rootVisual.AddVisual(_independentLayerNodes[i].Visual, false, null).CheckError();
            }
            _visualMode = VisualTreeMode.IndependentSurfaces;
            _isCompositionDirty = true;
        }

        CommitIfDirty();
    }

    public void ClearIndependentLayers() => ClearIndependentLayers(commitImmediately: true);

    private void ClearIndependentLayers(bool commitImmediately)
    {
        if (_rootVisual is not null && _visualMode == VisualTreeMode.IndependentSurfaces)
        {
            try
            {
                _rootVisual.RemoveAllVisuals();
                _isCompositionDirty = true;
                if (commitImmediately)
                {
                    CommitIfDirty();
                }
            }
            catch
            {
                // Best effort during teardown or device lost
            }
            _visualMode = VisualTreeMode.None;
        }

        for (int i = 0; i < _independentLayerNodes.Count; i++)
        {
            _independentLayerNodes[i].Dispose();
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

        float clamped = Math.Clamp(opacity, 0f, 1f);
        if (!node.HasActiveAnimation && MathF.Abs(clamped - node.LastStaticOpacity) <= 0.0005f)
        {
            if (commit)
            {
                CommitIfDirty();
            }
            return;
        }

        node.EffectGroup.SetOpacity(clamped).CheckError();
        node.LastStaticOpacity = clamped;
        node.HasActiveAnimation = false;
        _isCompositionDirty = true;

        if (commit)
        {
            CommitIfDirty();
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
            if (node.HasActiveAnimation || MathF.Abs(clampedTo - node.LastStaticOpacity) > 0.0005f)
            {
                node.EffectGroup.SetOpacity(clampedTo).CheckError();
                node.LastStaticOpacity = clampedTo;
                node.HasActiveAnimation = false;
                _isCompositionDirty = true;
            }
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

            node.LastStaticOpacity = clampedTo;
            node.HasActiveAnimation = true;
            _isCompositionDirty = true;
        }

        if (commit)
        {
            CommitIfDirty();
        }
    }

    public void CommitComposition()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CommitIfDirty();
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
            _isRootAttached = true;
            _isCompositionDirty = true;
            CommitIfDirty();
        }
        else if (!visible && _isRootAttached)
        {
            _dCompTarget.SetRoot(null).CheckError();
            _isRootAttached = false;
            _isCompositionDirty = false;
            _dCompDevice.Commit().CheckError();
            CompositionCommitCount++;
        }
    }

    private void CommitIfDirty()
    {
        if (!_isCompositionDirty || !_isRootAttached || _dCompDevice is null)
        {
            return;
        }

        _dCompDevice.Commit().CheckError();
        _isCompositionDirty = false;
        CompositionCommitCount++;
    }

    private void UploadBitmapToBakedCompSurface(ID2D1Bitmap1 sourceBitmap, int regionX, int regionY, int regionW, int regionH)
    {
        if (_dCompDevice is null || _d2dContext is null)
        {
            return;
        }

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

            // Reuse existing visual & effect group when already allocated so profile switches are atomic (zero intermediate blank commit!).
            if (_bakedCompVisual is null || _bakedCompEffectGroup is null)
            {
                DisposeAndNull(ref _bakedCompEffectGroup);
                DisposeAndNull(ref _bakedCompVisual);

                _dCompDevice.CreateVisual(out IDCompositionVisual visual).CheckError();
                _dCompDevice.CreateEffectGroup(out IDCompositionEffectGroup effectGroup).CheckError();
                effectGroup.SetOpacity(1.0f).CheckError();
                visual.SetEffect(effectGroup).CheckError();

                _bakedCompVisual = visual;
                _bakedCompEffectGroup = effectGroup;
                _lastCommittedBakedOpacity = 1.0f;
            }
            else if (MathF.Abs(_lastCommittedBakedOpacity - 1.0f) > 0.0005f)
            {
                _bakedCompEffectGroup.SetOpacity(1.0f).CheckError();
                _lastCommittedBakedOpacity = 1.0f;
            }

            _bakedCompVisual.SetOffsetX(regionX).CheckError();
            _bakedCompVisual.SetOffsetY(regionY).CheckError();
            _bakedCompVisual.SetContent(surface).CheckError();

            IDCompositionSurface? oldSurface = _bakedCompSurface;
            _bakedCompSurface = surface;
            oldSurface?.Dispose();

            _bakedRegionX = regionX;
            _bakedRegionY = regionY;
            _bakedRegionW = regionW;
            _bakedRegionH = regionH;
            _isCompositionDirty = true;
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
            _isCompositionDirty = true;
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
            _isCompositionDirty = true;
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

        ReleaseEditSwapChain(commitImmediately: false);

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

    private void ReleaseEditSwapChain(bool commitImmediately = true)
    {
        // Unconditionally clear Target = null without calling the Target getter (which AddRefs a new COM RCW wrapper!).
        if (_d2dContext is not null)
        {
            _d2dContext.Target = null;
        }

        if (_visualMode == VisualTreeMode.EditSwapChain && _rootVisual is not null)
        {
            try
            {
                _rootVisual.SetContent(null);
                _isCompositionDirty = true;
                if (commitImmediately)
                {
                    CommitIfDirty();
                }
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

        _bakePipeline.AttachDevices(_d3dDevice, _d2dDevice, _d2dContext);

        QueryOutputHdrState();

        _dCompDevice = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
        _dCompDevice.CreateTargetForHwnd(_hwnd, true, out _dCompTarget).CheckError();
        _dCompDevice.CreateVisual(out _rootVisual).CheckError();

        // Defer SetRoot + Commit until actual overlay content is ready and SetVisible(true) is called!
        _isRootAttached = false;
        _isCompositionDirty = false;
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
            Windows.Win32.Foundation.RECT winRect = default;
            bool hasWinRect = _hwnd != 0 && Windows.Win32.PInvoke.GetWindowRect(new Windows.Win32.Foundation.HWND(_hwnd), out winRect);
            int centerX = hasWinRect ? (winRect.left + winRect.right) / 2 : 0;
            int centerY = hasWinRect ? (winRect.top + winRect.bottom) / 2 : 0;

            using IDXGIDevice dxgiDevice = _d3dDevice.QueryInterface<IDXGIDevice>();
            using IDXGIAdapter adapter = dxgiDevice.GetAdapter();

            IDXGIOutput? matchedOutput = null;
            IDXGIOutput? fallbackOutput = null;

            try
            {
                for (uint idx = 0; adapter.EnumOutputs(idx, out IDXGIOutput? candidate).Success && candidate is not null; idx++)
                {
                    if (idx == 0)
                    {
                        fallbackOutput = candidate;
                    }

                    if (hasWinRect)
                    {
                        var bounds = candidate.Description.DesktopCoordinates;
                        if (centerX >= bounds.Left && centerX < bounds.Right &&
                            centerY >= bounds.Top && centerY < bounds.Bottom)
                        {
                            matchedOutput = candidate;
                            if (!ReferenceEquals(candidate, fallbackOutput))
                            {
                                fallbackOutput?.Dispose();
                                fallbackOutput = null;
                            }
                            break;
                        }
                    }

                    if (!ReferenceEquals(candidate, fallbackOutput))
                    {
                        candidate.Dispose();
                    }
                }

                IDXGIOutput? targetOutput = matchedOutput ?? fallbackOutput;
                if (targetOutput is not null)
                {
                    using IDXGIOutput6? output6 = targetOutput.QueryInterfaceOrNull<IDXGIOutput6>();
                    if (output6 is not null)
                    {
                        ColorSpaceType cs = output6.Description1.ColorSpace;
                        IsHdrColorSpaceActive = cs is ColorSpaceType.RgbFullG2084NoneP2020 or ColorSpaceType.RgbFullG10NoneP709;
                    }
                }
            }
            finally
            {
                if (!ReferenceEquals(matchedOutput, fallbackOutput))
                {
                    matchedOutput?.Dispose();
                }
                fallbackOutput?.Dispose();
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

        _bakePipeline.DetachDevices();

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
        _isCompositionDirty = false;
        _visualMode = VisualTreeMode.None;

        ClearIndependentLayers(commitImmediately: false);
        ClearBakedOverlayCore(commitImmediately: false);
        ReleaseEditSwapChain(commitImmediately: false);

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
        if (_ownsBakePipeline)
        {
            _bakePipeline.Dispose();
        }
    }
}
