using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OledShield.UI;

/// <summary>
/// Ultra-lightweight, strictly event-driven preview surface showing scaled monitor bounds,
/// optional custom background screenshot, downscaled layer thumbnails, outward feather halos,
/// and interactive drag positioning in Edit Mode.
/// Completely decoupled from <see cref="SettingsViewModel.IsOverlayEnabled"/> and deterministically
/// releases all background &amp; layer proxy bitmaps from RAM/VRAM upon <see cref="Dispose"/>.
/// </summary>
public sealed class LivePreviewCanvas : FrameworkElement, IDisposable {
  private static readonly Brush DefaultBackdropBrush;
  private static readonly Pen GridLinePen;
  private static readonly Pen MonitorBorderPen;
  private static readonly Pen SelectedLayerPen;
  private static readonly Pen LockedSelectedLayerPen;
  private static readonly Pen UnselectedLayerPen;
  private static readonly Brush HandleFillBrush;
  private static readonly Pen HandleBorderPen;
  private static readonly Brush TagBackgroundBrush;
  private static readonly Typeface ConsolasTypeface = new("Consolas");
  private static readonly SolidColorBrush?[] CachedBlackAlphaBrushes = new SolidColorBrush?[256];

  static LivePreviewCanvas() {
    var grad = new LinearGradientBrush(
        Color.FromRgb(24, 46, 74),
        Color.FromRgb(54, 48, 86),
        new Point(0, 0),
        new Point(1, 1));
    grad.Freeze();
    DefaultBackdropBrush = grad;

    GridLinePen = new Pen(new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)), 1.0);
    GridLinePen.Freeze();

    MonitorBorderPen = new Pen(new SolidColorBrush(Color.FromRgb(51, 65, 85)), 1.5);
    MonitorBorderPen.Freeze();

    SelectedLayerPen = new Pen(new SolidColorBrush(Color.FromRgb(56, 189, 248)), 1.8);
    SelectedLayerPen.Freeze();

    LockedSelectedLayerPen = new Pen(new SolidColorBrush(Color.FromRgb(250, 204, 21)), 1.8);
    LockedSelectedLayerPen.Freeze();

    UnselectedLayerPen = new Pen(new SolidColorBrush(Color.FromArgb(110, 226, 232, 240)), 1.0) {
      DashStyle = DashStyles.Dash
    };
    UnselectedLayerPen.Freeze();

    HandleFillBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248));
    HandleFillBrush.Freeze();

    HandleBorderPen = new Pen(new SolidColorBrush(Color.FromRgb(11, 13, 16)), 1.0);
    HandleBorderPen.Freeze();

    TagBackgroundBrush = new SolidColorBrush(Color.FromArgb(220, 11, 14, 20));
    TagBackgroundBrush.Freeze();
  }

  private readonly record struct FeatheredProxyKey(
      string Path,
      DateTime LastWriteUtc,
      int ScaledWidth,
      int ScaledHeight,
      int FeatherSizePx,
      int FeatherStrengthBucket);

  private readonly record struct FeatheredProxyEntry(
      BitmapSource Bitmap,
      double OffsetMonitorX,
      double OffsetMonitorY,
      double WidthMonitor,
      double HeightMonitor,
      bool HasVisiblePixels);

  private readonly record struct LayerBrushKey(
      BitmapSource Bitmap,
      byte OpacityByte);

  private sealed class LayerVisualEntry {
    public required LayerItemViewModel Layer { get; init; }
    public required DrawingVisual Visual { get; init; }
    public required TranslateTransform Transform { get; init; }
    public required int BaseOffsetX { get; init; }
    public required int BaseOffsetY { get; init; }
    public required Rect BaseFrameRect { get; init; }
  }

  private readonly VisualCollection _visualChildren;
  private readonly DrawingVisual _backdropVisual;
  private readonly DrawingVisual _layersClipHost;
  private readonly DrawingVisual _selectedFrameVisual;
  private readonly TranslateTransform _selectedFrameTransform = new();
  private readonly DrawingVisual _chromeVisual;
  private readonly DrawingVisual _coordTagVisual;
  private readonly List<LayerVisualEntry> _layerVisualEntries = new();

  private Rect _sceneViewport;
  private Rect _sceneVisibleViewport;
  private double _sceneScale = 1.0;
  private LayerVisualEntry? _selectedVisualEntry;
  private LayerVisualEntry? _draggingVisualEntry;
  private bool _suppressSelectionRebuild;

  private readonly Dictionary<string, (DateTime LastWriteUtc, BitmapSource Bitmap)> _proxyThumbnailCache = new(StringComparer.OrdinalIgnoreCase);
  private readonly Dictionary<FeatheredProxyKey, FeatheredProxyEntry> _featheredProxyCache = new();
  private readonly Dictionary<LayerBrushKey, ImageBrush> _layerBrushCache = new();
  private string? _loadedBackgroundPath;
  private DateTime _loadedBackgroundWriteUtc;
  private BitmapSource? _loadedBackgroundBitmap;
  private BitmapSource? _cachedBackdropBitmap;
  private Rect _cachedBackdropViewport;
  private Rect _cachedBackdropVisibleViewport;
  private int _cachedBackdropPxW;
  private int _cachedBackdropPxH;
  private BitmapSource? _cachedBackdropSourceBg;
  private Rect _cachedClipRect;
  private RectangleGeometry? _cachedClipGeometry;
  private string? _cachedCoordTagText;
  private FormattedText? _cachedCoordTagFormatted;
  private string? _cachedZoomBadgeText;
  private FormattedText? _cachedZoomBadgeFormatted;

  // Instance-owned reusable feathering scratch buffers: zero per-scrub LOH churn while editing,
  // and 100% deterministically released to GC on Dispose() (unlike static ArrayPool<T>.Shared).
  private byte[]? _scratchSrcBytes;
  private byte[]? _scratchOutBytes;
  private float[]? _scratchCoreAlpha;
  private float[]? _scratchDilated;
  private float[]? _scratchTemp;
  private float[]? _scratchBlurAlt;

  private enum ResizeHandle {
    None,
    TopLeft,
    Top,
    TopRight,
    Right,
    BottomRight,
    Bottom,
    BottomLeft,
    Left
  }

  private SettingsViewModel? _viewModel;
  private LayerItemViewModel? _draggingLayer;
  private Point _dragStartMouseMonitorPx;
  private int _dragOrigOffsetX;
  private int _dragOrigOffsetY;
  private bool _hasPendingDragTarget;
  private int _pendingDragTargetX;
  private int _pendingDragTargetY;

  private ResizeHandle _activeResizeHandle;
  private int _resizeOrigX;
  private int _resizeOrigY;
  private int _resizeOrigW;
  private int _resizeOrigH;
  private int _resizeCurX;
  private int _resizeCurY;
  private int _resizeCurW;
  private int _resizeCurH;
  private bool _hasPendingResizeUpdate;
  private readonly ScaleTransform _resizeScaleTransform = new();
  private readonly TranslateTransform _resizeTranslateTransform = new();
  private TransformGroup? _resizeTransformGroup;

  private double _zoom = 1.0;
  private double _panX;
  private double _panY;
  private bool _isPanning;
  private Point _panStartMouseCanvas;
  private double _panStartX;
  private double _panStartY;
  private bool _hasPendingPanUpdate;
  private double _pendingPanX;
  private double _pendingPanY;
  private bool _isRenderingHooked;

  public LivePreviewCanvas() {
    ClipToBounds = true;
    RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.LowQuality);

    _backdropVisual = new DrawingVisual();
    RenderOptions.SetBitmapScalingMode(_backdropVisual, BitmapScalingMode.NearestNeighbor);

    _layersClipHost = new DrawingVisual();
    _selectedFrameVisual = new DrawingVisual {
      Transform = _selectedFrameTransform
    };

    _chromeVisual = new DrawingVisual();
    _coordTagVisual = new DrawingVisual();

    _visualChildren = new VisualCollection(this)
    {
            _backdropVisual,
            _layersClipHost,
            _chromeVisual,
            _coordTagVisual
        };
  }

  protected override int VisualChildrenCount => _visualChildren.Count;

  protected override Visual GetVisualChild(int index) => _visualChildren[index];

  public bool HasLoadedBackgroundInMemory => _loadedBackgroundBitmap is not null;
  public int LastRenderedLayerCount { get; private set; }
  public event EventHandler? ViewportChanged;

  public readonly record struct PreviewScrollState(
      bool IsZoomed,
      double ScrollOffsetX,
      double MaxScrollX,
      double ViewportWidth,
      double ScrollOffsetY,
      double MaxScrollY,
      double ViewportHeight);

  public PreviewScrollState GetScrollState() {
    double canvasW = ActualWidth;
    double canvasH = ActualHeight;
    if (canvasW < 8 || canvasH < 8 || _zoom <= 1.01) {
      return new PreviewScrollState(false, 0, 0, Math.Max(1, canvasW), 0, 0, Math.Max(1, canvasH));
    }

    int monW = Math.Max(1, _viewModel?.ActiveMonitorWidth ?? 3840);
    int monH = Math.Max(1, _viewModel?.ActiveMonitorHeight ?? 2160);
    Rect vp = ComputeZoomedViewport(monW, monH, canvasW, canvasH);

    double maxX = Math.Max(0.0, vp.Width - canvasW);
    double maxY = Math.Max(0.0, vp.Height - canvasH);
    double offsetX = maxX > 0.0 ? Math.Clamp(-vp.Left, 0.0, maxX) : 0.0;
    double offsetY = maxY > 0.0 ? Math.Clamp(-vp.Top, 0.0, maxY) : 0.0;

    return new PreviewScrollState(true, offsetX, maxX, canvasW, offsetY, maxY, canvasH);
  }

  public void SetScrollOffset(double? scrollOffsetX, double? scrollOffsetY) {
    double canvasW = ActualWidth;
    double canvasH = ActualHeight;
    if (canvasW < 8 || canvasH < 8 || _zoom <= 1.01) {
      return;
    }

    int monW = Math.Max(1, _viewModel?.ActiveMonitorWidth ?? 3840);
    int monH = Math.Max(1, _viewModel?.ActiveMonitorHeight ?? 2160);
    Rect baseVp = ComputeAspectFitRect(monW, monH, canvasW, canvasH);

    if (scrollOffsetX.HasValue) {
      _panX = (-scrollOffsetX.Value) - baseVp.Left;
    }
    if (scrollOffsetY.HasValue) {
      _panY = (-scrollOffsetY.Value) - baseVp.Top;
    }

    _ = ComputeZoomedViewport(monW, monH, canvasW, canvasH);
    RebuildSceneVisuals();
  }

  protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo) {
    base.OnRenderSizeChanged(sizeInfo);
    if (_draggingLayer is not null || _isPanning) {
      EndDrag();
    }
    if (_zoom > 1.01) {
      int monW = Math.Max(1, _viewModel?.ActiveMonitorWidth ?? 3840);
      int monH = Math.Max(1, _viewModel?.ActiveMonitorHeight ?? 2160);
      if (ActualWidth >= 8 && ActualHeight >= 8) {
        _ = ComputeZoomedViewport(monW, monH, ActualWidth, ActualHeight);
      }
      ViewportChanged?.Invoke(this, EventArgs.Empty);
    }
    RebuildSceneVisuals();
    InvalidateVisual();
  }

  public void AttachViewModel(SettingsViewModel viewModel) {
    _viewModel = viewModel;
    RefreshPreview();
  }

  public bool IsDraggingLayer => _draggingLayer is not null;

  public void RefreshPreview() {
    if (_suppressSelectionRebuild) {
      return;
    }

    if (_draggingLayer is not null) {
      UpdateDraggedVisualTransform();
      return;
    }

    SyncBackgroundBitmapMemory();
    Cursor = _viewModel is { IsEditMode: true } ? Cursors.Hand : Cursors.Arrow;
    RebuildSceneVisuals();
  }

  protected override void OnRender(DrawingContext dc) {
    base.OnRender(dc);

    double canvasW = ActualWidth;
    double canvasH = ActualHeight;
    if (canvasW < 8 || canvasH < 8) {
      return;
    }

    // Ensure full canvas area is hit-testable for mouse wheel zoom even in letterbox margins.
    dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, canvasW, canvasH));
  }

  private void RebuildSceneVisuals() {
    LastRenderedLayerCount = 0;
    _layerVisualEntries.Clear();
    _layersClipHost.Children.Clear();
    _selectedVisualEntry = null;

    double canvasW = ActualWidth;
    double canvasH = ActualHeight;
    if (canvasW < 8 || canvasH < 8) {
      using (_backdropVisual.RenderOpen()) { }
      using (_selectedFrameVisual.RenderOpen()) { }
      using (_chromeVisual.RenderOpen()) { }
      using (_coordTagVisual.RenderOpen()) { }
      return;
    }

    int monW = Math.Max(1, _viewModel?.ActiveMonitorWidth ?? 3840);
    int monH = Math.Max(1, _viewModel?.ActiveMonitorHeight ?? 2160);

    Rect viewport = ComputeZoomedViewport(monW, monH, canvasW, canvasH);
    Rect visibleViewport = Rect.Intersect(viewport, new Rect(0, 0, canvasW, canvasH));
    if (visibleViewport.IsEmpty) {
      visibleViewport = new Rect(0, 0, canvasW, canvasH);
    }
    double scale = viewport.Width / monW;

    _sceneViewport = viewport;
    _sceneVisibleViewport = visibleViewport;
    _sceneScale = scale;

    // 1. Cached 1:1 backdrop (background image/gradient + 10x10 grid)
    BitmapSource? customBg = ResolveCustomBackgroundBitmap();
    DpiScale dpi = VisualTreeHelper.GetDpi(this);
    (BitmapSource backdropBmp, Rect backdropDipRect) = GetOrBuildCachedBackdrop(
        viewport,
        visibleViewport,
        canvasW,
        canvasH,
        dpi,
        customBg);
    using (DrawingContext dc = _backdropVisual.RenderOpen()) {
      dc.DrawImage(backdropBmp, backdropDipRect);
    }

    // 2. Persistent per-layer DrawingVisuals inside _layersClipHost (bottom-to-top so index 0 is topmost)
    _layersClipHost.Clip = GetCachedClipGeometry(visibleViewport);

    if (_viewModel is not null) {
      IReadOnlyList<LayerItemViewModel> layers = _viewModel.DisplayLayers;
      double globalDim = _viewModel.CurrentGlobalDimmingFraction;
      double globalStrength = _viewModel.CurrentGlobalFeatherStrengthFraction;

      for (int i = layers.Count - 1; i >= 0; i--) {
        LayerItemViewModel layer = layers[i];
        if (layer.IsEnabled) {
          LastRenderedLayerCount++;
        }

        var transform = new TranslateTransform();
        var layerVisual = new DrawingVisual {
          Transform = transform
        };
        RenderOptions.SetBitmapScalingMode(layerVisual, BitmapScalingMode.LowQuality);

        Rect frameRect = ComputeLayerFrameRect(layer, viewport, scale);
        using (DrawingContext dc = layerVisual.RenderOpen()) {
          if (layer.IsEnabled) {
            DrawLayerMaskIntoContext(dc, layer, viewport, scale, globalDim, globalStrength);
            if (_viewModel.IsEditMode && !ReferenceEquals(layer, _viewModel.SelectedEditLayer)) {
              dc.DrawRectangle(null, UnselectedLayerPen, frameRect);
            }
          }
        }

        var entry = new LayerVisualEntry {
          Layer = layer,
          Visual = layerVisual,
          Transform = transform,
          BaseOffsetX = layer.OffsetX,
          BaseOffsetY = layer.OffsetY,
          BaseFrameRect = frameRect
        };
        _layerVisualEntries.Add(entry);
        _layersClipHost.Children.Add(layerVisual);

        if (_viewModel.IsEditMode && ReferenceEquals(layer, _viewModel.SelectedEditLayer)) {
          _selectedVisualEntry = entry;
        }
      }
    }

    // Selected layer border stays on top of all layer masks inside the viewport clip.
    _layersClipHost.Children.Add(_selectedFrameVisual);
    RedrawSelectedFrameAndTag();

    // 3. Static chrome: monitor border + zoom badge.
    using (DrawingContext dc = _chromeVisual.RenderOpen()) {
      dc.DrawRectangle(null, MonitorBorderPen, visibleViewport);
      if (_zoom > 1.01) {
        DrawZoomBadge(dc, visibleViewport, $"{_zoom:0.0}×");
      }
    }
  }

  private void RedrawSelectedFrameAndTag() {
    if (_viewModel is not { IsEditMode: true } || _selectedVisualEntry is null) {
      _selectedFrameTransform.X = 0;
      _selectedFrameTransform.Y = 0;
      using (_selectedFrameVisual.RenderOpen()) { }
      using (_coordTagVisual.RenderOpen()) { }
      return;
    }

    LayerItemViewModel layer = _selectedVisualEntry.Layer;
    _selectedFrameTransform.X = _selectedVisualEntry.Transform.X;
    _selectedFrameTransform.Y = _selectedVisualEntry.Transform.Y;

    using (DrawingContext dc = _selectedFrameVisual.RenderOpen()) {
      dc.DrawRectangle(null, layer.IsLocked ? LockedSelectedLayerPen : SelectedLayerPen, _selectedVisualEntry.BaseFrameRect);
      if (layer.IsUnlocked && layer.IsEnabled) {
        DrawResizeHandles(dc, _selectedVisualEntry.BaseFrameRect, layer.IsGeometricShape);
      }
    }

    UpdateCoordTagVisual();
  }

  private static void DrawResizeHandles(DrawingContext dc, Rect frame, bool includeEdges) {
    const double half = 4.0;
    double cx = frame.Left + frame.Width * 0.5;
    double cy = frame.Top + frame.Height * 0.5;

    DrawHandle(dc, frame.Left, frame.Top, half);
    DrawHandle(dc, frame.Right, frame.Top, half);
    DrawHandle(dc, frame.Right, frame.Bottom, half);
    DrawHandle(dc, frame.Left, frame.Bottom, half);

    if (includeEdges) {
      DrawHandle(dc, cx, frame.Top, half);
      DrawHandle(dc, frame.Right, cy, half);
      DrawHandle(dc, cx, frame.Bottom, half);
      DrawHandle(dc, frame.Left, cy, half);
    }
  }

  private static void DrawHandle(DrawingContext dc, double x, double y, double half) {
    dc.DrawRectangle(HandleFillBrush, HandleBorderPen, new Rect(x - half, y - half, half * 2.0, half * 2.0));
  }

  private ResizeHandle HitTestSelectedResizeHandle(Point canvasPos) {
    if (_viewModel is not { IsEditMode: true } || _selectedVisualEntry is null) {
      return ResizeHandle.None;
    }

    LayerItemViewModel layer = _selectedVisualEntry.Layer;
    if (layer.IsLocked || !layer.IsEnabled) {
      return ResizeHandle.None;
    }

    Rect frame = new(
        _selectedVisualEntry.BaseFrameRect.Left + _selectedVisualEntry.Transform.X,
        _selectedVisualEntry.BaseFrameRect.Top + _selectedVisualEntry.Transform.Y,
        _selectedVisualEntry.BaseFrameRect.Width,
        _selectedVisualEntry.BaseFrameRect.Height);

    const double hitRadius = 7.0;
    double cx = frame.Left + frame.Width * 0.5;
    double cy = frame.Top + frame.Height * 0.5;

    if (IsNear(canvasPos, frame.Left, frame.Top, hitRadius)) return ResizeHandle.TopLeft;
    if (IsNear(canvasPos, frame.Right, frame.Top, hitRadius)) return ResizeHandle.TopRight;
    if (IsNear(canvasPos, frame.Right, frame.Bottom, hitRadius)) return ResizeHandle.BottomRight;
    if (IsNear(canvasPos, frame.Left, frame.Bottom, hitRadius)) return ResizeHandle.BottomLeft;

    if (layer.IsGeometricShape) {
      if (IsNear(canvasPos, cx, frame.Top, hitRadius)) return ResizeHandle.Top;
      if (IsNear(canvasPos, frame.Right, cy, hitRadius)) return ResizeHandle.Right;
      if (IsNear(canvasPos, cx, frame.Bottom, hitRadius)) return ResizeHandle.Bottom;
      if (IsNear(canvasPos, frame.Left, cy, hitRadius)) return ResizeHandle.Left;
    }

    return ResizeHandle.None;
  }

  private static bool IsNear(Point p, double hx, double hy, double radius) =>
      Math.Abs(p.X - hx) <= radius && Math.Abs(p.Y - hy) <= radius;

  private static Cursor GetCursorForHandle(ResizeHandle handle) => handle switch {
    ResizeHandle.TopLeft or ResizeHandle.BottomRight => Cursors.SizeNWSE,
    ResizeHandle.TopRight or ResizeHandle.BottomLeft => Cursors.SizeNESW,
    ResizeHandle.Top or ResizeHandle.Bottom => Cursors.SizeNS,
    ResizeHandle.Left or ResizeHandle.Right => Cursors.SizeWE,
    _ => Cursors.Hand
  };

  private void UpdateCoordTagVisual() {
    using DrawingContext dc = _coordTagVisual.RenderOpen();
    if (_viewModel is not { IsEditMode: true } || _selectedVisualEntry is null) {
      return;
    }

    LayerItemViewModel layer = _selectedVisualEntry.Layer;
    Rect movedRect = new(
        _selectedVisualEntry.BaseFrameRect.Left + _selectedVisualEntry.Transform.X,
        _selectedVisualEntry.BaseFrameRect.Top + _selectedVisualEntry.Transform.Y,
        _selectedVisualEntry.BaseFrameRect.Width,
        _selectedVisualEntry.BaseFrameRect.Height);
    string tagPrefix = layer.IsLocked ? "🔒 " : string.Empty;
    DrawCoordinateTag(dc, _sceneVisibleViewport, movedRect, $"{tagPrefix}{layer.Name} ({layer.OffsetX}, {layer.OffsetY})");
  }

  private void UpdateDraggedVisualTransform() {
    if (_draggingVisualEntry is null || _draggingLayer is null) {
      return;
    }

    double dx = (_draggingLayer.OffsetX - _draggingVisualEntry.BaseOffsetX) * _sceneScale;
    double dy = (_draggingLayer.OffsetY - _draggingVisualEntry.BaseOffsetY) * _sceneScale;
    _draggingVisualEntry.Transform.X = dx;
    _draggingVisualEntry.Transform.Y = dy;
    if (ReferenceEquals(_selectedVisualEntry, _draggingVisualEntry)) {
      _selectedFrameTransform.X = dx;
      _selectedFrameTransform.Y = dy;
    }
    UpdateCoordTagVisual();
  }

  private void ComputeResizedBounds(Point monPt, out int outX, out int outY, out int outW, out int outH) {
    const int minSize = 16;
    int dx = (int)Math.Round(monPt.X - _dragStartMouseMonitorPx.X);
    int dy = (int)Math.Round(monPt.Y - _dragStartMouseMonitorPx.Y);

    bool moveLeft = _activeResizeHandle is ResizeHandle.TopLeft or ResizeHandle.Left or ResizeHandle.BottomLeft;
    bool moveRight = _activeResizeHandle is ResizeHandle.TopRight or ResizeHandle.Right or ResizeHandle.BottomRight;
    bool moveTop = _activeResizeHandle is ResizeHandle.TopLeft or ResizeHandle.Top or ResizeHandle.TopRight;
    bool moveBottom = _activeResizeHandle is ResizeHandle.BottomLeft or ResizeHandle.Bottom or ResizeHandle.BottomRight;

    int origRight = _resizeOrigX + _resizeOrigW;
    int origBottom = _resizeOrigY + _resizeOrigH;

    int monW = _viewModel?.ActiveMonitorWidth ?? 1920;
    int monH = _viewModel?.ActiveMonitorHeight ?? 1080;
    bool clampToBounds = _viewModel?.ConstrainMasksToPreviewBounds == true;

    if (_draggingLayer is not { IsGeometricShape: true }) {
      double aspect = _resizeOrigW / (double)Math.Max(1, _resizeOrigH);
      int rawW = moveRight ? _resizeOrigW + dx : _resizeOrigW - dx;
      int rawH = moveBottom ? _resizeOrigH + dy : _resizeOrigH - dy;

      double scaleW = rawW / (double)_resizeOrigW;
      double scaleH = rawH / (double)_resizeOrigH;
      double scale = Math.Abs(dx) >= Math.Abs(dy) ? scaleW : scaleH;

      double minScale = Math.Max(minSize / (double)_resizeOrigW, minSize / (double)_resizeOrigH);
      scale = Math.Max(minScale, scale);

      if (clampToBounds) {
        int availW = moveLeft ? origRight : Math.Max(minSize, monW - _resizeOrigX);
        int availH = moveTop ? origBottom : Math.Max(minSize, monH - _resizeOrigY);
        double maxScale = Math.Min(availW / (double)_resizeOrigW, availH / (double)_resizeOrigH);
        scale = Math.Clamp(scale, minScale, Math.Max(minScale, maxScale));
      }

      outW = Math.Max(minSize, (int)Math.Round(_resizeOrigW * scale));
      outH = Math.Max(minSize, (int)Math.Round(outW / aspect));
      outX = moveLeft ? origRight - outW : _resizeOrigX;
      outY = moveTop ? origBottom - outH : _resizeOrigY;
      return;
    }

    int nx = _resizeOrigX;
    int ny = _resizeOrigY;
    int nw = _resizeOrigW;
    int nh = _resizeOrigH;

    if (moveRight) {
      nw = Math.Max(minSize, _resizeOrigW + dx);
      if (clampToBounds) {
        nw = Math.Min(nw, Math.Max(minSize, monW - _resizeOrigX));
      }
    } else if (moveLeft) {
      nx = Math.Min(_resizeOrigX + dx, origRight - minSize);
      if (clampToBounds) {
        nx = Math.Max(0, nx);
      }
      nw = origRight - nx;
    }

    if (moveBottom) {
      nh = Math.Max(minSize, _resizeOrigH + dy);
      if (clampToBounds) {
        nh = Math.Min(nh, Math.Max(minSize, monH - _resizeOrigY));
      }
    } else if (moveTop) {
      ny = Math.Min(_resizeOrigY + dy, origBottom - minSize);
      if (clampToBounds) {
        ny = Math.Max(0, ny);
      }
      nh = origBottom - ny;
    }

    outX = nx;
    outY = ny;
    outW = nw;
    outH = nh;
  }

  private void UpdateResizedVisualTransform() {
    if (_draggingVisualEntry is null || _draggingLayer is null) {
      return;
    }

    Rect baseRect = _draggingVisualEntry.BaseFrameRect;
    double scaleX = _resizeCurW / (double)Math.Max(1, _resizeOrigW);
    double scaleY = _resizeCurH / (double)Math.Max(1, _resizeOrigH);
    double dx = (_resizeCurX - _draggingVisualEntry.BaseOffsetX) * _sceneScale;
    double dy = (_resizeCurY - _draggingVisualEntry.BaseOffsetY) * _sceneScale;

    _resizeScaleTransform.ScaleX = scaleX;
    _resizeScaleTransform.ScaleY = scaleY;
    _resizeScaleTransform.CenterX = baseRect.Left;
    _resizeScaleTransform.CenterY = baseRect.Top;
    _resizeTranslateTransform.X = dx;
    _resizeTranslateTransform.Y = dy;

    if (_resizeTransformGroup is null) {
      _resizeTransformGroup = new TransformGroup();
      _resizeTransformGroup.Children.Add(_resizeScaleTransform);
      _resizeTransformGroup.Children.Add(_resizeTranslateTransform);
    }
    _draggingVisualEntry.Visual.Transform = _resizeTransformGroup;

    Rect liveRect = new(
        _sceneViewport.Left + (_resizeCurX * _sceneScale),
        _sceneViewport.Top + (_resizeCurY * _sceneScale),
        Math.Max(6.0, _resizeCurW * _sceneScale),
        Math.Max(6.0, _resizeCurH * _sceneScale));

    if (ReferenceEquals(_selectedVisualEntry, _draggingVisualEntry)) {
      _selectedFrameTransform.X = 0;
      _selectedFrameTransform.Y = 0;
      using (DrawingContext dc = _selectedFrameVisual.RenderOpen()) {
        dc.DrawRectangle(null, SelectedLayerPen, liveRect);
        DrawResizeHandles(dc, liveRect, _draggingLayer.IsGeometricShape);
      }

      using DrawingContext tagDc = _coordTagVisual.RenderOpen();
      DrawCoordinateTag(
          tagDc,
          _sceneVisibleViewport,
          liveRect,
          $"{_draggingLayer.Name} ({_resizeCurX}, {_resizeCurY}) • {_resizeCurW}×{_resizeCurH}");
    }
  }

  private LayerVisualEntry? FindVisualEntry(LayerItemViewModel layer) {
    for (int i = 0; i < _layerVisualEntries.Count; i++) {
      if (ReferenceEquals(_layerVisualEntries[i].Layer, layer)) {
        return _layerVisualEntries[i];
      }
    }
    return null;
  }

  private void SwitchSelectedVisualEntryFast(LayerItemViewModel newSelected) {
    LayerVisualEntry? prev = _selectedVisualEntry;
    LayerVisualEntry? next = FindVisualEntry(newSelected);
    if (ReferenceEquals(prev, next)) {
      return;
    }

    _selectedVisualEntry = next;
    if (_viewModel is not null) {
      double globalDim = _viewModel.CurrentGlobalDimmingFraction;
      double globalStrength = _viewModel.CurrentGlobalFeatherStrengthFraction;
      if (prev is not null) {
        RedrawSingleLayerVisual(prev, isSelected: false, globalDim, globalStrength);
      }
      if (next is not null) {
        RedrawSingleLayerVisual(next, isSelected: true, globalDim, globalStrength);
      }
    }

    RedrawSelectedFrameAndTag();
  }

  private void RedrawSingleLayerVisual(LayerVisualEntry entry, bool isSelected, double globalDim, double globalStrength) {
    using DrawingContext dc = entry.Visual.RenderOpen();
    if (entry.Layer.IsEnabled) {
      // Draw at the entry's original base position so its TranslateTransform stays consistent.
      double origOffsetX = entry.Layer.OffsetX;
      double origOffsetY = entry.Layer.OffsetY;
      Rect baseViewport = new(
          _sceneViewport.Left + ((entry.BaseOffsetX - origOffsetX) * _sceneScale),
          _sceneViewport.Top + ((entry.BaseOffsetY - origOffsetY) * _sceneScale),
          _sceneViewport.Width,
          _sceneViewport.Height);
      DrawLayerMaskIntoContext(dc, entry.Layer, baseViewport, _sceneScale, globalDim, globalStrength);
      if (_viewModel is { IsEditMode: true } && !isSelected) {
        dc.DrawRectangle(null, UnselectedLayerPen, entry.BaseFrameRect);
      }
    }
  }

  protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) {
    base.OnMouseLeftButtonDown(e);
    if (_viewModel is not { IsEditMode: true }) {
      return;
    }

    Point pos = e.GetPosition(this);
    ResizeHandle hitHandle = HitTestSelectedResizeHandle(pos);
    if (hitHandle != ResizeHandle.None && _selectedVisualEntry is not null) {
      LayerItemViewModel target = _selectedVisualEntry.Layer;
      TryMapToMonitorPixelsUnclamped(pos, out Point resizeMonPt);
      _viewModel.BeginUndoBatch();
      _draggingLayer = target;
      _draggingVisualEntry = _selectedVisualEntry;
      _activeResizeHandle = hitHandle;
      _resizeOrigX = target.OffsetX;
      _resizeOrigY = target.OffsetY;
      _resizeOrigW = Math.Max(1, target.ScaledImageWidth);
      _resizeOrigH = Math.Max(1, target.ScaledImageHeight);
      _resizeCurX = _resizeOrigX;
      _resizeCurY = _resizeOrigY;
      _resizeCurW = _resizeOrigW;
      _resizeCurH = _resizeOrigH;
      _hasPendingResizeUpdate = false;
      RenderOptions.SetBitmapScalingMode(_draggingVisualEntry.Visual, BitmapScalingMode.NearestNeighbor);
      _dragStartMouseMonitorPx = resizeMonPt;
      CaptureMouse();
      EnsureRenderingHooked();
      Cursor = GetCursorForHandle(hitHandle);
      e.Handled = true;
      return;
    }

    if (!TryMapToMonitorPixels(pos, out Point monPt)) {
      return;
    }

    LayerItemViewModel? selected = _viewModel.SelectedEditLayer;
    bool insideSelected = selected is not null && IsMonitorPointInsideLayer(selected, monPt);

    if (!insideSelected) {
      LayerItemViewModel? hitLayer = _viewModel.DisplayLayers.FirstOrDefault(l =>
          l.IsEnabled && IsMonitorPointInsideLayer(l, monPt));

      if (hitLayer is not null && !ReferenceEquals(hitLayer, selected)) {
        _suppressSelectionRebuild = true;
        try {
          _viewModel.SelectedEditLayer = hitLayer;
        } finally {
          _suppressSelectionRebuild = false;
        }
        selected = hitLayer;
        SwitchSelectedVisualEntryFast(hitLayer);
      }
    }

    if (selected is null || selected.IsLocked) {
      return;
    }

    _viewModel.BeginUndoBatch();
    _draggingLayer = selected;
    _draggingVisualEntry = FindVisualEntry(selected);
    if (_draggingVisualEntry is not null) {
      RenderOptions.SetBitmapScalingMode(_draggingVisualEntry.Visual, BitmapScalingMode.NearestNeighbor);
    }
    _dragStartMouseMonitorPx = monPt;
    _dragOrigOffsetX = selected.OffsetX;
    _dragOrigOffsetY = selected.OffsetY;
    _hasPendingDragTarget = false;
    CaptureMouse();
    EnsureRenderingHooked();
    Cursor = Cursors.SizeAll;
    e.Handled = true;
  }

  private static bool IsMonitorPointInsideLayer(LayerItemViewModel layer, Point monPt) {
    double w = Math.Max(8.0, layer.ScaledImageWidth);
    double h = Math.Max(8.0, layer.ScaledImageHeight);
    return monPt.X >= layer.OffsetX && monPt.X <= layer.OffsetX + w &&
           monPt.Y >= layer.OffsetY && monPt.Y <= layer.OffsetY + h;
  }

  protected override void OnMouseWheel(MouseWheelEventArgs e) {
    base.OnMouseWheel(e);

    if (!IsMouseOver) {
      return;
    }

    double canvasW = ActualWidth;
    double canvasH = ActualHeight;
    if (canvasW < 8 || canvasH < 8) {
      return;
    }

    Point pos = e.GetPosition(this);
    if (pos.X < 0 || pos.Y < 0 || pos.X > canvasW || pos.Y > canvasH) {
      return;
    }

    int monW = Math.Max(1, _viewModel?.ActiveMonitorWidth ?? 3840);
    int monH = Math.Max(1, _viewModel?.ActiveMonitorHeight ?? 2160);
    ModifierKeys mods = Keyboard.Modifiers;

    // Ctrl + Wheel: cursor-centered zoom (1.0x .. 12.0x)
    if ((mods & ModifierKeys.Control) != 0) {
      Rect oldVp = ComputeZoomedViewport(monW, monH, canvasW, canvasH);
      double oldScale = Math.Max(0.0001, oldVp.Width / monW);
      double monX = (pos.X - oldVp.Left) / oldScale;
      double monY = (pos.Y - oldVp.Top) / oldScale;

      double factor = e.Delta > 0 ? 1.20 : (1.0 / 1.20);
      double newZoom = Math.Clamp(_zoom * factor, 1.0, 12.0);
      if (newZoom < 1.02) {
        newZoom = 1.0;
      }

      Rect baseVp = ComputeAspectFitRect(monW, monH, canvasW, canvasH);
      double newScale = (baseVp.Width * newZoom) / monW;
      double newLeft = pos.X - (monX * newScale);
      double newTop = pos.Y - (monY * newScale);

      _zoom = newZoom;
      _panX = newLeft - baseVp.Left;
      _panY = newTop - baseVp.Top;

      _ = ComputeZoomedViewport(monW, monH, canvasW, canvasH);
      RebuildSceneVisuals();
      ViewportChanged?.Invoke(this, EventArgs.Empty);
      e.Handled = true;
      return;
    }

    if (_zoom <= 1.01) {
      return;
    }

    double notches = e.Delta / 120.0;

    // Shift + Wheel: horizontal scroll
    if ((mods & ModifierKeys.Shift) != 0) {
      double stepX = Math.Max(40.0, canvasW * 0.14) * notches;
      _panX += stepX;
      _ = ComputeZoomedViewport(monW, monH, canvasW, canvasH);
      RebuildSceneVisuals();
      ViewportChanged?.Invoke(this, EventArgs.Empty);
      e.Handled = true;
      return;
    }

    // Plain Wheel (no modifiers): vertical scroll
    if (mods == ModifierKeys.None) {
      double stepY = Math.Max(40.0, canvasH * 0.14) * notches;
      _panY += stepY;
      _ = ComputeZoomedViewport(monW, monH, canvasW, canvasH);
      RebuildSceneVisuals();
      ViewportChanged?.Invoke(this, EventArgs.Empty);
      e.Handled = true;
    }
  }

  protected override void OnMouseDown(MouseButtonEventArgs e) {
    base.OnMouseDown(e);
    if (e.ChangedButton == MouseButton.Middle && _zoom > 1.01) {
      _isPanning = true;
      _panStartMouseCanvas = e.GetPosition(this);
      _panStartX = _panX;
      _panStartY = _panY;
      _hasPendingPanUpdate = false;
      CaptureMouse();
      EnsureRenderingHooked();
      Cursor = Cursors.ScrollAll;
      e.Handled = true;
    }
  }

  protected override void OnMouseUp(MouseButtonEventArgs e) {
    base.OnMouseUp(e);
    if (e.ChangedButton == MouseButton.Middle && _isPanning) {
      EndDrag();
      e.Handled = true;
    }
  }

  protected override void OnMouseRightButtonUp(MouseButtonEventArgs e) {
    base.OnMouseRightButtonUp(e);
    if (_viewModel is null) {
      return;
    }

    List<LayerItemViewModel> enabledLayers = _viewModel.IsEditMode
        ? _viewModel.DisplayLayers.Where(l => l.IsEnabled).ToList()
        : [];

    if (enabledLayers.Count == 0 && _zoom <= 1.01) {
      return;
    }

    var menu = new ContextMenu();
    if (Application.Current?.TryFindResource("TrayContextMenuStyle") is Style menuStyle) {
      menu.Style = menuStyle;
    }

    foreach (LayerItemViewModel layer in enabledLayers) {
      LayerItemViewModel captured = layer;
      string header = captured.IsLocked ? $"🔒 {captured.Name}" : captured.Name;
      var item = new MenuItem {
        Header = header,
        IsCheckable = true,
        IsChecked = ReferenceEquals(captured, _viewModel.SelectedEditLayer)
      };
      item.Click += (_, _) => {
        if (_viewModel is { IsEditMode: true }) {
          _viewModel.SelectedEditLayer = captured;
        }
      };
      menu.Items.Add(item);
    }

    if (_zoom > 1.01) {
      if (enabledLayers.Count > 0) {
        menu.Items.Add(new Separator());
      }

      var resetZoomItem = new MenuItem { Header = "Reset Zoom (100%)" };
      resetZoomItem.Click += (_, _) => {
        _zoom = 1.0;
        _panX = 0;
        _panY = 0;
        RebuildSceneVisuals();
        ViewportChanged?.Invoke(this, EventArgs.Empty);
      };
      menu.Items.Add(resetZoomItem);
    }

    menu.PlacementTarget = this;
    menu.IsOpen = true;
    e.Handled = true;
  }

  protected override void OnMouseMove(MouseEventArgs e) {
    base.OnMouseMove(e);

    if (_isPanning) {
      Point pos = e.GetPosition(this);
      _pendingPanX = _panStartX + (pos.X - _panStartMouseCanvas.X);
      _pendingPanY = _panStartY + (pos.Y - _panStartMouseCanvas.Y);
      _hasPendingPanUpdate = true;
      EnsureRenderingHooked();
      return;
    }

    if (_draggingLayer is null || _viewModel is not { IsEditMode: true }) {
      if (_viewModel is { IsEditMode: true }) {
        ResizeHandle hoverHandle = HitTestSelectedResizeHandle(e.GetPosition(this));
        Cursor = GetCursorForHandle(hoverHandle);
      }
      return;
    }

    Point dragPos = e.GetPosition(this);
    TryMapToMonitorPixelsUnclamped(dragPos, out Point monPt);

    if (_activeResizeHandle != ResizeHandle.None) {
      ComputeResizedBounds(monPt, out _resizeCurX, out _resizeCurY, out _resizeCurW, out _resizeCurH);
      _hasPendingResizeUpdate = true;
      EnsureRenderingHooked();
      return;
    }

    int dx = (int)Math.Round(monPt.X - _dragStartMouseMonitorPx.X);
    int dy = (int)Math.Round(monPt.Y - _dragStartMouseMonitorPx.Y);

    _pendingDragTargetX = _dragOrigOffsetX + dx;
    _pendingDragTargetY = _dragOrigOffsetY + dy;
    _hasPendingDragTarget = true;
    EnsureRenderingHooked();
  }

  private void EnsureRenderingHooked() {
    if (!_isRenderingHooked) {
      CompositionTarget.Rendering += OnCompositionTargetRendering;
      _isRenderingHooked = true;
    }
  }

  private void UnhookRendering() {
    if (_isRenderingHooked) {
      CompositionTarget.Rendering -= OnCompositionTargetRendering;
      _isRenderingHooked = false;
    }
  }

  private void OnCompositionTargetRendering(object? sender, EventArgs e) {
    if (_isPanning && _hasPendingPanUpdate) {
      _hasPendingPanUpdate = false;
      _panX = _pendingPanX;
      _panY = _pendingPanY;
      RebuildSceneVisuals();
      ViewportChanged?.Invoke(this, EventArgs.Empty);
    }

    if (_draggingLayer is not null && _activeResizeHandle != ResizeHandle.None && _hasPendingResizeUpdate) {
      _hasPendingResizeUpdate = false;
      UpdateResizedVisualTransform();
    } else if (_draggingLayer is not null && _hasPendingDragTarget) {
      _hasPendingDragTarget = false;
      if (_draggingLayer.SetOffsetsFromDrag(_pendingDragTargetX, _pendingDragTargetY, notifyModified: false)) {
        UpdateDraggedVisualTransform();
        _viewModel?.NotifyInteractiveDragChanged();
      }
    }

    if (_draggingLayer is null && !_isPanning) {
      UnhookRendering();
    }
  }

  private void DrawLayerMaskIntoContext(
      DrawingContext dc,
      LayerItemViewModel layer,
      Rect viewport,
      double scale,
      double globalDim,
      double globalStrength) {
    if (!layer.IsEnabled) {
      return;
    }

    double effDim = layer.ResolveEffectiveDimming(globalDim);
    if (effDim <= 0.005) {
      return;
    }

    (int lw, int lh, BitmapSource? thumb, string? resolvedPath, DateTime lastWriteUtc) = ResolveLayerProxy(layer);
    Rect coreRect = new(
        viewport.Left + (layer.OffsetX * scale),
        viewport.Top + (layer.OffsetY * scale),
        Math.Max(2.0, lw * scale),
        Math.Max(2.0, lh * scale));

    if (thumb is not null && resolvedPath is not null) {
      FeatheredProxyEntry feathered = ResolveFeatheredMaskProxy(
          resolvedPath,
          lastWriteUtc,
          thumb,
          lw,
          lh,
          layer.ScaledEffectiveFeatherSizePx,
          layer.ResolveEffectiveFeatherStrength(globalStrength));

      if (feathered.HasVisiblePixels) {
        Rect drawRect = new(
            coreRect.Left + (feathered.OffsetMonitorX * scale),
            coreRect.Top + (feathered.OffsetMonitorY * scale),
            Math.Max(1.0, feathered.WidthMonitor * scale),
            Math.Max(1.0, feathered.HeightMonitor * scale));

        dc.DrawRectangle(GetCachedLayerBrush(feathered.Bitmap, effDim), null, drawRect);
      }
    } else {
      byte coreAlpha = (byte)Math.Clamp((int)Math.Round(effDim * 255.0), 0, 255);
      dc.DrawRectangle(GetCachedBlackAlphaBrush(coreAlpha), null, coreRect);
    }
  }

  private static Rect ComputeLayerFrameRect(LayerItemViewModel layer, Rect viewport, double scale) =>
      new(
          viewport.Left + (layer.OffsetX * scale),
          viewport.Top + (layer.OffsetY * scale),
          Math.Max(6.0, layer.ScaledImageWidth * scale),
          Math.Max(6.0, layer.ScaledImageHeight * scale));

  protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) {
    base.OnMouseLeftButtonUp(e);
    EndDrag();
  }

  protected override void OnLostMouseCapture(MouseEventArgs e) {
    base.OnLostMouseCapture(e);
    EndDrag();
  }

  private void EndDrag() {
    if (_draggingLayer is not null || _isPanning) {
      bool wasPanning = _isPanning;
      if (_isPanning && _hasPendingPanUpdate) {
        _hasPendingPanUpdate = false;
        _panX = _pendingPanX;
        _panY = _pendingPanY;
        RebuildSceneVisuals();
        ViewportChanged?.Invoke(this, EventArgs.Empty);
      }

      bool wasResizing = _activeResizeHandle != ResizeHandle.None;
      if (wasResizing && _draggingLayer is not null) {
        if (_draggingVisualEntry is not null) {
          _draggingVisualEntry.Visual.Transform = _draggingVisualEntry.Transform;
        }
        _draggingLayer.SetBoundsFromResize(_resizeCurX, _resizeCurY, _resizeCurW, _resizeCurH, notifyModified: false);
        _viewModel?.NotifyInteractiveDragChanged();
      } else if (_draggingLayer is not null && _hasPendingDragTarget) {
        _hasPendingDragTarget = false;
        if (_draggingLayer.SetOffsetsFromDrag(_pendingDragTargetX, _pendingDragTargetY, notifyModified: false)) {
          UpdateDraggedVisualTransform();
          _viewModel?.NotifyInteractiveDragChanged();
        }
      }

      bool wasDraggingLayer = _draggingLayer is not null;
      if (_draggingVisualEntry is not null) {
        RenderOptions.SetBitmapScalingMode(_draggingVisualEntry.Visual, BitmapScalingMode.LowQuality);
      }
      _draggingVisualEntry = null;
      _draggingLayer = null;
      _activeResizeHandle = ResizeHandle.None;
      _hasPendingResizeUpdate = false;
      _isPanning = false;
      _hasPendingDragTarget = false;
      _hasPendingPanUpdate = false;
      UnhookRendering();
      if (IsMouseCaptured) {
        ReleaseMouseCapture();
      }
      if (wasDraggingLayer) {
        _viewModel?.EndUndoBatch();
      }
      Cursor = _viewModel is { IsEditMode: true } ? Cursors.Hand : Cursors.Arrow;
      if (wasPanning || wasResizing) {
        RebuildSceneVisuals();
      }
    }
  }

  private void SyncBackgroundBitmapMemory() {
    string? bgPath = _viewModel?.PreviewBackgroundImagePath;
    if (string.IsNullOrWhiteSpace(bgPath)) {
      _loadedBackgroundBitmap = null;
      _loadedBackgroundPath = null;
      return;
    }

    LoadOrRefreshCustomBackgroundBitmap();
  }

  private BitmapSource? ResolveCustomBackgroundBitmap() {
    if (string.IsNullOrWhiteSpace(_viewModel?.PreviewBackgroundImagePath)) {
      _loadedBackgroundBitmap = null;
      _loadedBackgroundPath = null;
      return null;
    }

    return _loadedBackgroundBitmap ?? LoadOrRefreshCustomBackgroundBitmap();
  }

  private BitmapSource? LoadOrRefreshCustomBackgroundBitmap() {
    string? bgPath = _viewModel?.PreviewBackgroundImagePath;
    if (string.IsNullOrWhiteSpace(bgPath)) {
      _loadedBackgroundBitmap = null;
      _loadedBackgroundPath = null;
      return null;
    }

    try {
      string resolvedBg = _viewModel?.ResolveLayerFilePath(bgPath) ?? bgPath;
      string fullPath = Path.GetFullPath(resolvedBg);
      if (!File.Exists(fullPath)) {
        _loadedBackgroundBitmap = null;
        _loadedBackgroundPath = null;
        return null;
      }

      DateTime writeUtc = File.GetLastWriteTimeUtc(fullPath);
      if (_loadedBackgroundBitmap is not null &&
          string.Equals(_loadedBackgroundPath, fullPath, StringComparison.OrdinalIgnoreCase) &&
          _loadedBackgroundWriteUtc == writeUtc) {
        return _loadedBackgroundBitmap;
      }

      using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      var bmp = new BitmapImage();
      bmp.BeginInit();
      bmp.CacheOption = BitmapCacheOption.OnLoad;
      bmp.StreamSource = fs;
      bmp.EndInit();
      bmp.Freeze();

      _loadedBackgroundPath = fullPath;
      _loadedBackgroundWriteUtc = writeUtc;
      _loadedBackgroundBitmap = bmp;
      return bmp;
    } catch {
      _loadedBackgroundBitmap = null;
      _loadedBackgroundPath = null;
      return null;
    }
  }

  private bool TryMapToMonitorPixels(Point canvasPoint, out Point monitorPx) {
    int monW = Math.Max(1, _viewModel?.ActiveMonitorWidth ?? 3840);
    int monH = Math.Max(1, _viewModel?.ActiveMonitorHeight ?? 2160);
    Rect vp = ComputeZoomedViewport(monW, monH, ActualWidth, ActualHeight);
    Rect visibleVp = Rect.Intersect(vp, new Rect(0, 0, ActualWidth, ActualHeight));
    if (!visibleVp.Contains(canvasPoint)) {
      monitorPx = default;
      return false;
    }

    double scale = vp.Width / monW;
    monitorPx = new Point((canvasPoint.X - vp.Left) / scale, (canvasPoint.Y - vp.Top) / scale);
    return true;
  }

  private void TryMapToMonitorPixelsUnclamped(Point canvasPoint, out Point monitorPx) {
    int monW = Math.Max(1, _viewModel?.ActiveMonitorWidth ?? 3840);
    int monH = Math.Max(1, _viewModel?.ActiveMonitorHeight ?? 2160);
    Rect vp = ComputeZoomedViewport(monW, monH, ActualWidth, ActualHeight);
    double scale = Math.Max(0.0001, vp.Width / monW);
    monitorPx = new Point((canvasPoint.X - vp.Left) / scale, (canvasPoint.Y - vp.Top) / scale);
  }

  private Rect ComputeZoomedViewport(int monW, int monH, double canvasW, double canvasH) {
    Rect baseVp = ComputeAspectFitRect(monW, monH, canvasW, canvasH);
    if (_zoom <= 1.0001) {
      _zoom = 1.0;
      _panX = 0;
      _panY = 0;
      return baseVp;
    }

    double w = baseVp.Width * _zoom;
    double h = baseVp.Height * _zoom;
    double left = baseVp.Left + _panX;
    double top = baseVp.Top + _panY;

    if (w <= canvasW) {
      left = (canvasW - w) * 0.5;
    } else {
      left = Math.Clamp(left, canvasW - w, 0.0);
    }

    if (h <= canvasH) {
      top = (canvasH - h) * 0.5;
    } else {
      top = Math.Clamp(top, canvasH - h, 0.0);
    }

    _panX = left - baseVp.Left;
    _panY = top - baseVp.Top;
    return new Rect(left, top, w, h);
  }

  private (int Width, int Height, BitmapSource? Thumbnail, string? ResolvedPath, DateTime LastWriteUtc) ResolveLayerProxy(LayerItemViewModel layer) {
    int scaledW = layer.ScaledImageWidth;
    int scaledH = layer.ScaledImageHeight;

    if (string.IsNullOrWhiteSpace(layer.PngFilePath)) {
      return (scaledW, scaledH, null, null, default);
    }

    string path = _viewModel?.ResolveLayerFilePath(layer.PngFilePath) ?? layer.PngFilePath;
    if (_proxyThumbnailCache.TryGetValue(path, out (DateTime LastWriteUtc, BitmapSource Bitmap) fastHit)) {
      return (scaledW, scaledH, fastHit.Bitmap, path, fastHit.LastWriteUtc);
    }

    try {
      if (!File.Exists(path)) {
        return (scaledW, scaledH, null, null, default);
      }

      DateTime lastWriteUtc = File.GetLastWriteTimeUtc(path);
      using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      var bmp = new BitmapImage();
      bmp.BeginInit();
      bmp.CacheOption = BitmapCacheOption.OnLoad;
      bmp.StreamSource = fs;
      if (layer.ImageWidth >= layer.ImageHeight && layer.ImageWidth > 512) {
        bmp.DecodePixelWidth = 512;
      } else if (layer.ImageHeight > 512) {
        bmp.DecodePixelHeight = 512;
      }
      bmp.EndInit();
      bmp.Freeze();

      _proxyThumbnailCache[path] = (lastWriteUtc, bmp);
      return (scaledW, scaledH, bmp, path, lastWriteUtc);
    } catch {
      return (scaledW, scaledH, null, null, default);
    }
  }

  private unsafe FeatheredProxyEntry ResolveFeatheredMaskProxy(
      string resolvedPath,
      DateTime lastWriteUtc,
      BitmapSource sourceThumb,
      int scaledW,
      int scaledH,
      int featherSizePx,
      double featherStrength) {
    int strengthBucket = Math.Clamp((int)Math.Round(featherStrength * 100.0), 0, 100);
    int effectiveSize = strengthBucket <= 0 ? 0 : Math.Max(0, featherSizePx);
    var key = new FeatheredProxyKey(resolvedPath, lastWriteUtc, scaledW, scaledH, effectiveSize, strengthBucket);

    if (_featheredProxyCache.TryGetValue(key, out FeatheredProxyEntry cached)) {
      return cached;
    }

    if (_featheredProxyCache.Count > 24) {
      _featheredProxyCache.Clear();
      _layerBrushCache.Clear();
    }

    BitmapSource pbgra = sourceThumb.Format == PixelFormats.Pbgra32
        ? sourceThumb
        : new FormatConvertedBitmap(sourceThumb, PixelFormats.Pbgra32, null, 0);

    int srcW = Math.Max(1, pbgra.PixelWidth);
    int srcH = Math.Max(1, pbgra.PixelHeight);
    int srcStride = srcW * 4;
    int srcByteLen = srcStride * srcH;

    double proxyScaleX = srcW / (double)Math.Max(1, scaledW);
    double proxyScaleY = srcH / (double)Math.Max(1, scaledH);
    double uniformProxyScale = Math.Min(proxyScaleX, proxyScaleY);
    double spreadProxyPx = effectiveSize * uniformProxyScale;

    bool useFeather = spreadProxyPx >= 0.4 && featherStrength > 0.005;
    int padPx = useFeather
        ? Math.Clamp((int)Math.Ceiling(spreadProxyPx * 2.2) + 2, 1, 96)
        : 0;

    int dstW = srcW + (padPx * 2);
    int dstH = srcH + (padPx * 2);
    int pixelCount = dstW * dstH;
    int dstStride = dstW * 4;
    int dstByteLen = dstStride * dstH;

    byte[] srcBytes = EnsureScratchBuffer(ref _scratchSrcBytes, srcByteLen);
    float[] coreAlpha = EnsureScratchBuffer(ref _scratchCoreAlpha, pixelCount);
    byte[] outBytes = EnsureScratchBuffer(ref _scratchOutBytes, dstByteLen);

    BitmapSource resultBmp;
    fixed (byte* pSrc = srcBytes) {
      pbgra.CopyPixels(Int32Rect.Empty, (nint)pSrc, srcByteLen, srcStride);
    }

    coreAlpha.AsSpan(0, pixelCount).Clear();
    outBytes.AsSpan(0, dstByteLen).Clear();

    for (int y = 0; y < srcH; y++) {
      int srcRow = y * srcStride;
      int dstRow = ((y + padPx) * dstW) + padPx;
      for (int x = 0; x < srcW; x++) {
        coreAlpha[dstRow + x] = srcBytes[srcRow + (x * 4) + 3] / 255.0f;
      }
    }

    if (!useFeather) {
      for (int i = 0; i < pixelCount; i++) {
        outBytes[(i * 4) + 3] = (byte)Math.Clamp((int)Math.Round(coreAlpha[i] * 255.0f), 0, 255);
      }
    } else {
      // Mirror D2DOverlayBakePipeline.DrawSingleLayerEffectGraph:
      // Dilate -> GaussianBlur -> GammaTransfer -> SourceOver(core) directly on the mask's alpha silhouette.
      int dilateRadius = Math.Clamp((int)Math.Round(spreadProxyPx * (0.12 + (0.30 * featherStrength))), 1, 24);
      float[] dilated = EnsureScratchBuffer(ref _scratchDilated, pixelCount);
      float[] scratch = EnsureScratchBuffer(ref _scratchTemp, pixelCount);
      float[] blurAlt = EnsureScratchBuffer(ref _scratchBlurAlt, pixelCount);

      ApplySeparableDilate(coreAlpha, scratch, dilated, dstW, dstH, dilateRadius);

      double sigma = Math.Max(0.6, spreadProxyPx / 2.5);
      float[] blurred = ApplyGaussianApproxBlur(dilated, scratch, blurAlt, dstW, dstH, sigma);

      double alphaAmplitude = 0.20 + (1.40 * featherStrength);
      double alphaExponent = Math.Clamp(1.85 - (1.30 * featherStrength), 0.35, 2.20);

      for (int i = 0; i < pixelCount; i++) {
        float c = coreAlpha[i];
        double b = blurred[i];
        double featherA = b > 0.0001
            ? Math.Clamp(alphaAmplitude * Math.Pow(b, alphaExponent), 0.0, 1.0)
            : 0.0;
        double combined = Math.Clamp(c + (featherA * (1.0 - c)), 0.0, 1.0);
        outBytes[(i * 4) + 3] = (byte)Math.Clamp((int)Math.Round(combined * 255.0), 0, 255);
      }
    }

    int minX = dstW;
    int minY = dstH;
    int maxX = -1;
    int maxY = -1;
    for (int y = 0; y < dstH; y++) {
      int rowBase = y * dstStride;
      for (int x = 0; x < dstW; x++) {
        if (outBytes[rowBase + (x * 4) + 3] != 0) {
          if (x < minX)
            minX = x;
          if (x > maxX)
            maxX = x;
          if (y < minY)
            minY = y;
          if (y > maxY)
            maxY = y;
        }
      }
    }

    double invScaleX = 1.0 / Math.Max(0.0001, proxyScaleX);
    double invScaleY = 1.0 / Math.Max(0.0001, proxyScaleY);

    if (maxX < minX || maxY < minY) {
      byte[] emptyPixel = new byte[4];
      resultBmp = BitmapSource.Create(1, 1, 96.0, 96.0, PixelFormats.Pbgra32, null, emptyPixel, 4);
      resultBmp.Freeze();
      var emptyEntry = new FeatheredProxyEntry(resultBmp, 0, 0, 0, 0, HasVisiblePixels: false);
      _featheredProxyCache[key] = emptyEntry;
      return emptyEntry;
    }

    int cropW = (maxX - minX) + 1;
    int cropH = (maxY - minY) + 1;
    bool useCrop = (long)cropW * cropH < ((long)dstW * dstH * 9) / 10;

    if (useCrop) {
      int cropStride = cropW * 4;
      int cropByteLen = cropStride * cropH;
      byte[] croppedBytes = new byte[cropByteLen];
      for (int y = 0; y < cropH; y++) {
        int srcOff = ((minY + y) * dstStride) + (minX * 4);
        int dstOff = y * cropStride;
        Buffer.BlockCopy(outBytes, srcOff, croppedBytes, dstOff, cropStride);
      }

      resultBmp = BitmapSource.Create(
          cropW,
          cropH,
          96.0,
          96.0,
          PixelFormats.Pbgra32,
          null,
          croppedBytes,
          cropStride);
      resultBmp.Freeze();

      double offsetMonX = (minX - padPx) * invScaleX;
      double offsetMonY = (minY - padPx) * invScaleY;
      double widthMon = cropW * invScaleX;
      double heightMon = cropH * invScaleY;
      var croppedEntry = new FeatheredProxyEntry(resultBmp, offsetMonX, offsetMonY, widthMon, heightMon, HasVisiblePixels: true);
      _featheredProxyCache[key] = croppedEntry;
      return croppedEntry;
    }

    fixed (byte* pOut = outBytes) {
      resultBmp = BitmapSource.Create(
          dstW,
          dstH,
          96.0,
          96.0,
          PixelFormats.Pbgra32,
          null,
          (nint)pOut,
          dstByteLen,
          dstStride);
    }
    resultBmp.Freeze();

    double padMonitorX = padPx > 0 ? padPx * invScaleX : 0.0;
    double padMonitorY = padPx > 0 ? padPx * invScaleY : 0.0;
    var entry = new FeatheredProxyEntry(
        resultBmp,
        -padMonitorX,
        -padMonitorY,
        dstW * invScaleX,
        dstH * invScaleY,
        HasVisiblePixels: true);
    _featheredProxyCache[key] = entry;
    return entry;
  }

  private (BitmapSource Bitmap, Rect DipRect) GetOrBuildCachedBackdrop(
      Rect viewport,
      Rect visibleViewport,
      double canvasW,
      double canvasH,
      DpiScale dpi,
      BitmapSource? customBg) {
    double dpiX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
    double dpiY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
    int pxW = Math.Max(1, (int)Math.Ceiling(canvasW * dpiX));
    int pxH = Math.Max(1, (int)Math.Ceiling(canvasH * dpiY));
    Rect dipRect = new(0, 0, pxW / dpiX, pxH / dpiY);

    if (_cachedBackdropBitmap is not null &&
        _cachedBackdropPxW == pxW &&
        _cachedBackdropPxH == pxH &&
        _cachedBackdropViewport == viewport &&
        _cachedBackdropVisibleViewport == visibleViewport &&
        ReferenceEquals(_cachedBackdropSourceBg, customBg)) {
      return (_cachedBackdropBitmap, dipRect);
    }

    var tempVisual = new DrawingVisual();
    RenderOptions.SetBitmapScalingMode(tempVisual, BitmapScalingMode.LowQuality);
    using (DrawingContext dc = tempVisual.RenderOpen()) {
      dc.PushClip(GetCachedClipGeometry(visibleViewport));

      if (customBg is not null) {
        dc.DrawImage(customBg, viewport);
      } else {
        dc.DrawRectangle(DefaultBackdropBrush, null, viewport);
      }

      for (int i = 1; i < 10; i++) {
        double gx = viewport.Left + (viewport.Width * i / 10.0);
        double gy = viewport.Top + (viewport.Height * i / 10.0);
        dc.DrawLine(GridLinePen, new Point(gx, viewport.Top), new Point(gx, viewport.Bottom));
        dc.DrawLine(GridLinePen, new Point(viewport.Left, gy), new Point(viewport.Right, gy));
      }

      dc.Pop();
    }

    var rtb = new RenderTargetBitmap(pxW, pxH, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
    rtb.Render(tempVisual);
    rtb.Freeze();

    _cachedBackdropBitmap = rtb;
    _cachedBackdropViewport = viewport;
    _cachedBackdropVisibleViewport = visibleViewport;
    _cachedBackdropPxW = pxW;
    _cachedBackdropPxH = pxH;
    _cachedBackdropSourceBg = customBg;
    return (rtb, dipRect);
  }

  private RectangleGeometry GetCachedClipGeometry(Rect rect) {
    if (_cachedClipGeometry is not null && _cachedClipRect == rect) {
      return _cachedClipGeometry;
    }

    _cachedClipRect = rect;
    _cachedClipGeometry = CreateFrozenRectGeometry(rect);
    return _cachedClipGeometry;
  }

  private static RectangleGeometry CreateFrozenRectGeometry(Rect rect) {
    var geom = new RectangleGeometry(rect);
    geom.Freeze();
    return geom;
  }

  private ImageBrush GetCachedLayerBrush(BitmapSource bitmap, double opacity) {
    byte opacityByte = (byte)Math.Clamp((int)Math.Round(opacity * 255.0), 0, 255);
    var key = new LayerBrushKey(bitmap, opacityByte);
    if (_layerBrushCache.TryGetValue(key, out ImageBrush? cached)) {
      return cached;
    }

    if (_layerBrushCache.Count > 48) {
      _layerBrushCache.Clear();
    }

    var brush = new ImageBrush(bitmap) {
      Opacity = opacityByte / 255.0,
      Stretch = Stretch.Fill
    };
    RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.LowQuality);
    brush.Freeze();
    _layerBrushCache[key] = brush;
    return brush;
  }

  private static SolidColorBrush GetCachedBlackAlphaBrush(byte alpha) {
    SolidColorBrush? brush = CachedBlackAlphaBrushes[alpha];
    if (brush is null) {
      brush = new SolidColorBrush(Color.FromArgb(alpha, 0, 0, 0));
      brush.Freeze();
      CachedBlackAlphaBrushes[alpha] = brush;
    }
    return brush;
  }

  private static void ApplySeparableDilate(float[] src, float[] tmp, float[] dst, int w, int h, int radius) {
    int pixelCount = w * h;
    if (radius <= 0) {
      Array.Copy(src, dst, pixelCount);
      return;
    }

    for (int y = 0; y < h; y++) {
      int row = y * w;
      for (int x = 0; x < w; x++) {
        int x0 = Math.Max(0, x - radius);
        int x1 = Math.Min(w - 1, x + radius);
        float maxVal = 0f;
        for (int k = x0; k <= x1; k++) {
          float v = src[row + k];
          if (v > maxVal)
            maxVal = v;
        }
        tmp[row + x] = maxVal;
      }
    }

    for (int y = 0; y < h; y++) {
      int y0 = Math.Max(0, y - radius);
      int y1 = Math.Min(h - 1, y + radius);
      int dstRow = y * w;
      for (int x = 0; x < w; x++) {
        float maxVal = 0f;
        for (int ky = y0; ky <= y1; ky++) {
          float v = tmp[(ky * w) + x];
          if (v > maxVal)
            maxVal = v;
        }
        dst[dstRow + x] = maxVal;
      }
    }
  }

  private static float[] ApplyGaussianApproxBlur(float[] src, float[] tmp, float[] nextBuf, int w, int h, double sigma) {
    double wIdeal = Math.Sqrt((12.0 * sigma * sigma / 3.0) + 1.0);
    int wl = (int)Math.Floor(wIdeal);
    if ((wl & 1) == 0)
      wl--;
    wl = Math.Max(1, wl);
    int wu = wl + 2;
    double mIdeal = ((12.0 * sigma * sigma) - (3.0 * wl * wl) - (12.0 * wl) - 9.0) / ((-4.0 * wl) - 4.0);
    int m = (int)Math.Round(mIdeal);

    float[] curr = src;
    float[] next = nextBuf;

    for (int pass = 0; pass < 3; pass++) {
      int boxSize = pass < m ? wl : wu;
      int radius = (boxSize - 1) / 2;
      if (radius <= 0) {
        continue;
      }

      ApplyBoxBlurHorizontal(curr, tmp, w, h, radius);
      ApplyBoxBlurVertical(tmp, next, w, h, radius);
      (curr, next) = (next, curr);
    }

    return curr;
  }

  private static void ApplyBoxBlurHorizontal(float[] src, float[] dst, int w, int h, int radius) {
    float invWindow = 1.0f / ((radius * 2) + 1);
    for (int y = 0; y < h; y++) {
      int row = y * w;
      float sum = 0f;
      int initEnd = Math.Min(w - 1, radius);
      for (int x = 0; x <= initEnd; x++) {
        sum += src[row + x];
      }

      for (int x = 0; x < w; x++) {
        dst[row + x] = sum * invWindow;
        int removeIdx = x - radius;
        int addIdx = x + radius + 1;
        if (removeIdx >= 0)
          sum -= src[row + removeIdx];
        if (addIdx < w)
          sum += src[row + addIdx];
      }
    }
  }

  private static void ApplyBoxBlurVertical(float[] src, float[] dst, int w, int h, int radius) {
    float invWindow = 1.0f / ((radius * 2) + 1);
    for (int x = 0; x < w; x++) {
      float sum = 0f;
      int initEnd = Math.Min(h - 1, radius);
      for (int y = 0; y <= initEnd; y++) {
        sum += src[(y * w) + x];
      }

      for (int y = 0; y < h; y++) {
        dst[(y * w) + x] = sum * invWindow;
        int removeIdx = y - radius;
        int addIdx = y + radius + 1;
        if (removeIdx >= 0)
          sum -= src[(removeIdx * w) + x];
        if (addIdx < h)
          sum += src[(addIdx * w) + x];
      }
    }
  }

  private void DrawCoordinateTag(DrawingContext dc, Rect viewport, Rect layerRect, string text) {
    FormattedText formatted;
    if (_cachedCoordTagFormatted is not null && string.Equals(_cachedCoordTagText, text, StringComparison.Ordinal)) {
      formatted = _cachedCoordTagFormatted;
    } else {
      formatted = new FormattedText(
          text,
          CultureInfo.InvariantCulture,
          FlowDirection.LeftToRight,
          ConsolasTypeface,
          11.0,
          Brushes.White,
          1.0);
      _cachedCoordTagText = text;
      _cachedCoordTagFormatted = formatted;
    }

    double boxW = formatted.Width + 10;
    double boxH = formatted.Height + 4;
    double x = Math.Clamp(layerRect.Left, viewport.Left + 2, Math.Max(viewport.Left + 2, viewport.Right - boxW - 2));
    double y = layerRect.Top - boxH - 2 >= viewport.Top + 2
        ? layerRect.Top - boxH - 2
        : Math.Min(viewport.Bottom - boxH - 2, layerRect.Top + 3);

    dc.DrawRoundedRectangle(TagBackgroundBrush, null, new Rect(x, y, boxW, boxH), 3, 3);
    dc.DrawText(formatted, new Point(x + 5, y + 2));
  }

  private void DrawZoomBadge(DrawingContext dc, Rect visibleViewport, string text) {
    FormattedText formatted;
    if (_cachedZoomBadgeFormatted is not null && string.Equals(_cachedZoomBadgeText, text, StringComparison.Ordinal)) {
      formatted = _cachedZoomBadgeFormatted;
    } else {
      formatted = new FormattedText(
          text,
          CultureInfo.InvariantCulture,
          FlowDirection.LeftToRight,
          ConsolasTypeface,
          11.0,
          Brushes.White,
          1.0);
      _cachedZoomBadgeText = text;
      _cachedZoomBadgeFormatted = formatted;
    }

    double boxW = formatted.Width + 12;
    double boxH = formatted.Height + 6;
    double x = Math.Max(visibleViewport.Left + 6, visibleViewport.Right - boxW - 6);
    double y = visibleViewport.Top + 6;

    dc.DrawRoundedRectangle(TagBackgroundBrush, MonitorBorderPen, new Rect(x, y, boxW, boxH), 4, 4);
    dc.DrawText(formatted, new Point(x + 6, y + 3));
  }

  private static Rect ComputeAspectFitRect(int srcW, int srcH, double dstW, double dstH) {
    double scale = Math.Min(dstW / srcW, dstH / srcH);
    double w = srcW * scale;
    double h = srcH * scale;
    return new Rect((dstW - w) * 0.5, (dstH - h) * 0.5, w, h);
  }

  private static T[] EnsureScratchBuffer<T>(ref T[]? buffer, int minLength) {
    if (buffer is null || buffer.Length < minLength) {
      buffer = new T[minLength];
    }
    return buffer;
  }

  public void Dispose() {
    UnhookRendering();
    _layerVisualEntries.Clear();
    _layersClipHost.Children.Clear();
    _layersClipHost.Clip = null;
    using (_backdropVisual.RenderOpen()) { }
    using (_selectedFrameVisual.RenderOpen()) { }
    using (_chromeVisual.RenderOpen()) { }
    using (_coordTagVisual.RenderOpen()) { }
    _selectedVisualEntry = null;
    _draggingVisualEntry = null;
    _draggingLayer = null;
    _isPanning = false;
    _hasPendingDragTarget = false;
    _hasPendingPanUpdate = false;
    _viewModel = null;
    _loadedBackgroundBitmap = null;
    _loadedBackgroundPath = null;
    _cachedBackdropBitmap = null;
    _cachedBackdropSourceBg = null;
    _cachedClipGeometry = null;
    _cachedCoordTagText = null;
    _cachedCoordTagFormatted = null;
    _cachedZoomBadgeText = null;
    _cachedZoomBadgeFormatted = null;
    _proxyThumbnailCache.Clear();
    _featheredProxyCache.Clear();
    _layerBrushCache.Clear();
    _scratchSrcBytes = null;
    _scratchOutBytes = null;
    _scratchCoreAlpha = null;
    _scratchDilated = null;
    _scratchTemp = null;
    _scratchBlurAlt = null;
  }
}
