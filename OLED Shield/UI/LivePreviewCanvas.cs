using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OledShield.UI.Preview;
using OledShield.UI.ViewModels;

namespace OledShield.UI;

/// <summary>
/// Ultra-lightweight, strictly event-driven preview surface showing scaled monitor bounds,
/// optional custom background screenshot, downscaled layer thumbnails, outward feather halos,
/// and interactive drag/resize positioning in Edit Mode.
/// Completely decoupled from <see cref="SettingsViewModel.IsOverlayEnabled"/> and deterministically
/// releases all background &amp; layer proxy bitmaps from RAM/VRAM upon <see cref="Dispose"/>.
/// </summary>
public sealed class LivePreviewCanvas : FrameworkElement, IDisposable {
  private enum InteractionMode {
    None,
    DragLayer,
    ResizeLayer,
    PanViewport
  }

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

  private readonly PreviewViewportController _viewport = new();
  private readonly PreviewAssetCache _assets = new();
  private readonly PreviewChromeRenderer _chrome = new();

  private Rect _sceneViewport;
  private Rect _sceneVisibleViewport;
  private double _sceneScale = 1.0;
  private double _scenePixelsPerDip = 1.0;
  private LayerVisualEntry? _selectedVisualEntry;

  private BitmapSource? _cachedBackdropBitmap;
  private Rect _cachedBackdropViewport;
  private Rect _cachedBackdropVisibleViewport;
  private int _cachedBackdropPxW;
  private int _cachedBackdropPxH;
  private BitmapSource? _cachedBackdropSourceBg;
  private Rect _cachedClipRect;
  private RectangleGeometry? _cachedClipGeometry;

  private ILivePreviewSurfaceHost? _viewModel;
  private bool _suppressSelectionRebuild;
  private bool _isApplyingInteractiveDrag;

  private InteractionMode _interactionMode;
  private LayerItemViewModel? _activeLayer;
  private LayerVisualEntry? _activeVisualEntry;

  private Point _dragStartMouseMonitorPx;
  private int _dragOrigOffsetX;
  private int _dragOrigOffsetY;
  private bool _hasPendingDragTarget;
  private int _pendingDragTargetX;
  private int _pendingDragTargetY;

  private PreviewResizeHandle _activeResizeHandle;
  private int _resizeOrigX;
  private int _resizeOrigY;
  private int _resizeOrigW;
  private int _resizeOrigH;
  private int _resizeMinW;
  private int _resizeMinH;
  private int _resizeCurX;
  private int _resizeCurY;
  private int _resizeCurW;
  private int _resizeCurH;
  private bool _hasPendingResizeUpdate;
  private readonly ScaleTransform _resizeScaleTransform = new();
  private readonly TranslateTransform _resizeTranslateTransform = new();
  private TransformGroup? _resizeTransformGroup;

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

    _visualChildren = new VisualCollection(this) {
      _backdropVisual,
      _layersClipHost,
      _chromeVisual,
      _coordTagVisual
    };
  }

  protected override int VisualChildrenCount => _visualChildren.Count;

  protected override Visual GetVisualChild(int index) => _visualChildren[index];

  public bool HasLoadedBackgroundInMemory => _assets.HasLoadedBackgroundInMemory;
  public int LastRenderedLayerCount { get; private set; }
  public bool IsDraggingLayer => _interactionMode is InteractionMode.DragLayer or InteractionMode.ResizeLayer;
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
    (int monW, int monH) = GetMonitorSize();
    return _viewport.GetScrollState(monW, monH, ActualWidth, ActualHeight);
  }

  public void SetScrollOffset(double? scrollOffsetX, double? scrollOffsetY) {
    (int monW, int monH) = GetMonitorSize();
    if (_viewport.SetScrollOffset(scrollOffsetX, scrollOffsetY, monW, monH, ActualWidth, ActualHeight)) {
      RebuildSceneVisuals();
    }
  }

  public void AttachViewModel(ILivePreviewSurfaceHost viewModel) {
    _viewModel = viewModel;
    RefreshPreview();
  }

  public void RefreshPreview() {
    if (_suppressSelectionRebuild || _isApplyingInteractiveDrag) {
      return;
    }

    if (_interactionMode is InteractionMode.DragLayer or InteractionMode.ResizeLayer) {
      if (IsActiveLayerStillValid()) {
        if (_interactionMode == InteractionMode.ResizeLayer) {
          UpdateResizedVisualTransform();
        } else {
          UpdateDraggedVisualTransform(_activeVisualEntry, _activeLayer);
        }
        return;
      }

      // Layer list changed externally (e.g., Ctrl+Z / Ctrl+Y during an active drag): abort interaction and rebuild.
      EndInteraction(commitPending: false);
    }

    _assets.SyncBackground(_viewModel?.PreviewBackgroundImagePath, ResolvePath);
    if (_viewModel is not null) {
      _assets.InvalidateStaleProxies(_viewModel.DisplayLayers, ResolvePath);
    }
    SetCursorIfChanged(_viewModel is { IsEditMode: true } ? Cursors.Hand : Cursors.Arrow);
    RebuildSceneVisuals();
  }

  protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo) {
    base.OnRenderSizeChanged(sizeInfo);
    if (_interactionMode != InteractionMode.None) {
      EndInteraction(commitPending: true);
    }

    bool notifyViewport = false;
    if (_viewport.IsZoomed &&
        ActualWidth >= PreviewViewportController.MinCanvasDimension &&
        ActualHeight >= PreviewViewportController.MinCanvasDimension) {
      (int monW, int monH) = GetMonitorSize();
      _viewport.ClampState(monW, monH, ActualWidth, ActualHeight);
      notifyViewport = true;
    }

    RebuildSceneVisuals();
    if (notifyViewport) {
      ViewportChanged?.Invoke(this, EventArgs.Empty);
    }
  }

  protected override void OnRender(DrawingContext dc) {
    base.OnRender(dc);

    double canvasW = ActualWidth;
    double canvasH = ActualHeight;
    if (canvasW < PreviewViewportController.MinCanvasDimension ||
        canvasH < PreviewViewportController.MinCanvasDimension) {
      return;
    }

    // Ensure full canvas area is hit-testable for mouse wheel zoom even in letterbox margins.
    dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, canvasW, canvasH));
  }

  protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) {
    base.OnMouseLeftButtonDown(e);
    if (_interactionMode != InteractionMode.None || _viewModel is not { IsEditMode: true }) {
      return;
    }

    Point pos = e.GetPosition(this);
    (int monW, int monH) = GetMonitorSize();
    PreviewResizeHandle hitHandle = HitTestSelectedResizeHandle(pos);
    if (hitHandle != PreviewResizeHandle.None && _selectedVisualEntry is not null) {
      LayerItemViewModel target = _selectedVisualEntry.Layer;
      Point resizeMonPt = _viewport.MapCanvasToMonitorUnclamped(pos, monW, monH, ActualWidth, ActualHeight);
      _viewModel.BeginUndoBatch();
      _interactionMode = InteractionMode.ResizeLayer;
      _activeLayer = target;
      _activeVisualEntry = _selectedVisualEntry;
      _activeResizeHandle = hitHandle;
      _resizeOrigX = target.OffsetX;
      _resizeOrigY = target.OffsetY;
      _resizeOrigW = Math.Max(1, target.ScaledImageWidth);
      _resizeOrigH = Math.Max(1, target.ScaledImageHeight);
      double baseScaledW = _resizeOrigW / Math.Max(0.01, target.EffectiveScaleX);
      double baseScaledH = _resizeOrigH / Math.Max(0.01, target.EffectiveScaleY);
      _resizeMinW = Math.Max(PreviewResizeGeometry.MinLayerSizePx, (int)Math.Ceiling(baseScaledW * 0.01));
      _resizeMinH = Math.Max(PreviewResizeGeometry.MinLayerSizePx, (int)Math.Ceiling(baseScaledH * 0.01));
      _resizeCurX = _resizeOrigX;
      _resizeCurY = _resizeOrigY;
      _resizeCurW = _resizeOrigW;
      _resizeCurH = _resizeOrigH;
      _hasPendingResizeUpdate = false;
      RenderOptions.SetBitmapScalingMode(_activeVisualEntry.Visual, BitmapScalingMode.NearestNeighbor);
      _dragStartMouseMonitorPx = resizeMonPt;
      CaptureMouse();
      EnsureRenderingHooked();
      SetCursorIfChanged(PreviewResizeGeometry.GetCursorForHandle(hitHandle));
      e.Handled = true;
      return;
    }

    if (!_viewport.TryMapCanvasToMonitor(pos, monW, monH, ActualWidth, ActualHeight, out Point monPt)) {
      return;
    }

    LayerItemViewModel? selected = _viewModel.SelectedEditLayer;
    bool insideSelected = selected is not null &&
                          selected.IsEnabled &&
                          IsMonitorPointInsideLayer(selected, monPt);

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

    if (selected is null || !selected.IsEnabled || selected.IsLocked) {
      return;
    }

    _viewModel.BeginUndoBatch();
    _interactionMode = InteractionMode.DragLayer;
    _activeLayer = selected;
    _activeVisualEntry = FindVisualEntry(selected);
    if (_activeVisualEntry is not null) {
      RenderOptions.SetBitmapScalingMode(_activeVisualEntry.Visual, BitmapScalingMode.NearestNeighbor);
    }
    _dragStartMouseMonitorPx = monPt;
    _dragOrigOffsetX = selected.OffsetX;
    _dragOrigOffsetY = selected.OffsetY;
    _hasPendingDragTarget = false;
    CaptureMouse();
    EnsureRenderingHooked();
    SetCursorIfChanged(Cursors.SizeAll);
    e.Handled = true;
  }

  protected override void OnMouseWheel(MouseWheelEventArgs e) {
    base.OnMouseWheel(e);
    if (!IsMouseOver) {
      return;
    }

    double canvasW = ActualWidth;
    double canvasH = ActualHeight;
    if (canvasW < PreviewViewportController.MinCanvasDimension ||
        canvasH < PreviewViewportController.MinCanvasDimension) {
      return;
    }

    Point pos = e.GetPosition(this);
    if (pos.X < 0 || pos.Y < 0 || pos.X > canvasW || pos.Y > canvasH) {
      return;
    }

    (int monW, int monH) = GetMonitorSize();
    ModifierKeys mods = Keyboard.Modifiers;

    if ((mods & ModifierKeys.Control) != 0) {
      if (_viewport.ApplyCursorZoom(pos, e.Delta, monW, monH, canvasW, canvasH)) {
        CommitViewportChange();
      }
      e.Handled = true;
      return;
    }

    if (!_viewport.IsZoomed) {
      return;
    }

    if ((mods & ModifierKeys.Shift) != 0) {
      if (_viewport.ApplyWheelScroll(horizontal: true, e.Delta, monW, monH, canvasW, canvasH)) {
        CommitViewportChange();
      }
      e.Handled = true;
      return;
    }

    if (mods == ModifierKeys.None) {
      if (_viewport.ApplyWheelScroll(horizontal: false, e.Delta, monW, monH, canvasW, canvasH)) {
        CommitViewportChange();
      }
      e.Handled = true;
    }
  }

  protected override void OnMouseDown(MouseButtonEventArgs e) {
    base.OnMouseDown(e);
    if (e.ChangedButton == MouseButton.Middle &&
        _interactionMode == InteractionMode.None &&
        _viewport.IsZoomed) {
      _interactionMode = InteractionMode.PanViewport;
      _panStartMouseCanvas = e.GetPosition(this);
      _panStartX = _viewport.PanX;
      _panStartY = _viewport.PanY;
      _hasPendingPanUpdate = false;
      CaptureMouse();
      EnsureRenderingHooked();
      SetCursorIfChanged(Cursors.ScrollAll);
      e.Handled = true;
    }
  }

  protected override void OnMouseUp(MouseButtonEventArgs e) {
    base.OnMouseUp(e);
    if (e.ChangedButton == MouseButton.Middle && _interactionMode == InteractionMode.PanViewport) {
      EndInteraction(commitPending: true);
      e.Handled = true;
    }
  }

  protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) {
    base.OnMouseLeftButtonUp(e);
    if (_interactionMode is InteractionMode.DragLayer or InteractionMode.ResizeLayer) {
      EndInteraction(commitPending: true);
    }
  }

  protected override void OnLostMouseCapture(MouseEventArgs e) {
    base.OnLostMouseCapture(e);
    if (_interactionMode != InteractionMode.None) {
      EndInteraction(commitPending: true);
    }
  }

  protected override void OnMouseRightButtonUp(MouseButtonEventArgs e) {
    base.OnMouseRightButtonUp(e);
    if (_interactionMode != InteractionMode.None || _viewModel is null) {
      return;
    }

    List<LayerItemViewModel> enabledLayers = _viewModel.IsEditMode
        ? _viewModel.DisplayLayers.Where(l => l.IsEnabled).ToList()
        : [];

    if (enabledLayers.Count == 0 && !_viewport.IsZoomed) {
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

    if (_viewport.IsZoomed) {
      if (enabledLayers.Count > 0) {
        menu.Items.Add(new Separator());
      }

      var resetZoomItem = new MenuItem { Header = "Reset Zoom (100%)" };
      resetZoomItem.Click += (_, _) => {
        if (_viewport.ResetZoom()) {
          CommitViewportChange();
        }
      };
      menu.Items.Add(resetZoomItem);
    }

    menu.PlacementTarget = this;
    menu.IsOpen = true;
    e.Handled = true;
  }

  protected override void OnMouseMove(MouseEventArgs e) {
    base.OnMouseMove(e);

    if (_interactionMode == InteractionMode.PanViewport) {
      Point pos = e.GetPosition(this);
      _pendingPanX = _panStartX + (pos.X - _panStartMouseCanvas.X);
      _pendingPanY = _panStartY + (pos.Y - _panStartMouseCanvas.Y);
      _hasPendingPanUpdate = true;
      EnsureRenderingHooked();
      return;
    }

    if (_interactionMode == InteractionMode.None || _activeLayer is null || _viewModel is not { IsEditMode: true }) {
      UpdateHoverCursor(e.GetPosition(this));
      return;
    }

    Point dragPos = e.GetPosition(this);
    (int monW, int monH) = GetMonitorSize();
    Point monPt = _viewport.MapCanvasToMonitorUnclamped(dragPos, monW, monH, ActualWidth, ActualHeight);

    if (_interactionMode == InteractionMode.ResizeLayer) {
      PreviewResizeGeometry.ComputeResizedBounds(
          _activeResizeHandle,
          _dragStartMouseMonitorPx,
          monPt,
          _resizeOrigX,
          _resizeOrigY,
          _resizeOrigW,
          _resizeOrigH,
          monW,
          monH,
          _activeLayer.IsGeometricShape,
          _viewModel.ConstrainMasksToPreviewBounds,
          _resizeMinW,
          _resizeMinH,
          out _resizeCurX,
          out _resizeCurY,
          out _resizeCurW,
          out _resizeCurH);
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

  private void RebuildSceneVisuals() {
    LastRenderedLayerCount = 0;
    _layerVisualEntries.Clear();
    _layersClipHost.Children.Clear();
    _selectedVisualEntry = null;

    double canvasW = ActualWidth;
    double canvasH = ActualHeight;
    if (canvasW < PreviewViewportController.MinCanvasDimension ||
        canvasH < PreviewViewportController.MinCanvasDimension) {
      ClearAllVisuals();
      return;
    }

    (int monW, int monH) = GetMonitorSize();
    _viewport.ClampState(monW, monH, canvasW, canvasH);
    Rect viewport = _viewport.ComputeViewport(monW, monH, canvasW, canvasH);
    Rect visibleViewport = Rect.Intersect(viewport, new Rect(0, 0, canvasW, canvasH));
    if (visibleViewport.IsEmpty) {
      visibleViewport = new Rect(0, 0, canvasW, canvasH);
    }
    double scale = viewport.Width / monW;
    DpiScale dpi = VisualTreeHelper.GetDpi(this);

    _sceneViewport = viewport;
    _sceneVisibleViewport = visibleViewport;
    _sceneScale = scale;
    _scenePixelsPerDip = dpi.PixelsPerDip > 0.1 ? dpi.PixelsPerDip : 1.0;

    BitmapSource? customBg = _assets.ResolveBackground(_viewModel?.PreviewBackgroundImagePath, ResolvePath);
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
              dc.DrawRectangle(null, PreviewChromeRenderer.UnselectedLayerOutlinePen, frameRect);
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

    _layersClipHost.Children.Add(_selectedFrameVisual);
    RedrawSelectedFrameAndTag();

    using (DrawingContext dc = _chromeVisual.RenderOpen()) {
      dc.DrawRectangle(null, PreviewChromeRenderer.MonitorOutlinePen, visibleViewport);
      if (_viewport.IsZoomed) {
        _chrome.DrawZoomBadge(dc, visibleViewport, $"{_viewport.Zoom:0.0}×", _scenePixelsPerDip);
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
      PreviewChromeRenderer.DrawSelectedFrame(
          dc,
          _selectedVisualEntry.BaseFrameRect,
          layer.IsLocked,
          showHandles: layer.IsUnlocked && layer.IsEnabled,
          includeEdgeHandles: layer.IsGeometricShape);
    }

    UpdateCoordTagVisual();
  }

  private PreviewResizeHandle HitTestSelectedResizeHandle(Point canvasPos) {
    if (_viewModel is not { IsEditMode: true } || _selectedVisualEntry is null) {
      return PreviewResizeHandle.None;
    }

    LayerItemViewModel layer = _selectedVisualEntry.Layer;
    if (layer.IsLocked || !layer.IsEnabled) {
      return PreviewResizeHandle.None;
    }

    Rect frame = GetTranslatedFrameRect(_selectedVisualEntry);
    return PreviewResizeGeometry.HitTestHandle(frame, canvasPos, layer.IsGeometricShape);
  }

  private void UpdateCoordTagVisual() {
    using DrawingContext dc = _coordTagVisual.RenderOpen();
    if (_viewModel is not { IsEditMode: true } || _selectedVisualEntry is null) {
      return;
    }

    LayerItemViewModel layer = _selectedVisualEntry.Layer;
    Rect movedRect = GetTranslatedFrameRect(_selectedVisualEntry);
    string tagPrefix = layer.IsLocked ? "🔒 " : string.Empty;
    _chrome.DrawCoordinateTag(
        dc,
        _sceneVisibleViewport,
        movedRect,
        $"{tagPrefix}{layer.Name} ({layer.OffsetX}, {layer.OffsetY})",
        _scenePixelsPerDip);
  }

  private void UpdateDraggedVisualTransform(LayerVisualEntry? entry, LayerItemViewModel? layer) {
    if (entry is null || layer is null) {
      return;
    }

    double dx = (layer.OffsetX - entry.BaseOffsetX) * _sceneScale;
    double dy = (layer.OffsetY - entry.BaseOffsetY) * _sceneScale;
    entry.Transform.X = dx;
    entry.Transform.Y = dy;
    if (ReferenceEquals(_selectedVisualEntry, entry)) {
      _selectedFrameTransform.X = dx;
      _selectedFrameTransform.Y = dy;
    }
    UpdateCoordTagVisual();
  }

  private void UpdateResizedVisualTransform() {
    if (_activeVisualEntry is null || _activeLayer is null) {
      return;
    }

    Rect baseRect = _activeVisualEntry.BaseFrameRect;
    double scaleX = _resizeCurW / (double)Math.Max(1, _resizeOrigW);
    double scaleY = _resizeCurH / (double)Math.Max(1, _resizeOrigH);
    double dx = (_resizeCurX - _activeVisualEntry.BaseOffsetX) * _sceneScale;
    double dy = (_resizeCurY - _activeVisualEntry.BaseOffsetY) * _sceneScale;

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
    _activeVisualEntry.Visual.Transform = _resizeTransformGroup;

    Rect liveRect = new(
        _sceneViewport.Left + (_resizeCurX * _sceneScale),
        _sceneViewport.Top + (_resizeCurY * _sceneScale),
        Math.Max(6.0, _resizeCurW * _sceneScale),
        Math.Max(6.0, _resizeCurH * _sceneScale));

    if (ReferenceEquals(_selectedVisualEntry, _activeVisualEntry)) {
      _selectedFrameTransform.X = 0;
      _selectedFrameTransform.Y = 0;
      using (DrawingContext dc = _selectedFrameVisual.RenderOpen()) {
        PreviewChromeRenderer.DrawSelectedFrame(
            dc,
            liveRect,
            isLocked: false,
            showHandles: true,
            includeEdgeHandles: _activeLayer.IsGeometricShape);
      }

      using DrawingContext tagDc = _coordTagVisual.RenderOpen();
      _chrome.DrawCoordinateTag(
          tagDc,
          _sceneVisibleViewport,
          liveRect,
          $"{_activeLayer.Name} ({_resizeCurX}, {_resizeCurY}) • {_resizeCurW}×{_resizeCurH}",
          _scenePixelsPerDip);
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
      double origOffsetX = entry.Layer.OffsetX;
      double origOffsetY = entry.Layer.OffsetY;
      Rect baseViewport = new(
          _sceneViewport.Left + ((entry.BaseOffsetX - origOffsetX) * _sceneScale),
          _sceneViewport.Top + ((entry.BaseOffsetY - origOffsetY) * _sceneScale),
          _sceneViewport.Width,
          _sceneViewport.Height);
      DrawLayerMaskIntoContext(dc, entry.Layer, baseViewport, _sceneScale, globalDim, globalStrength);
      if (_viewModel is { IsEditMode: true } && !isSelected) {
        dc.DrawRectangle(null, PreviewChromeRenderer.UnselectedLayerOutlinePen, entry.BaseFrameRect);
      }
    }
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
    if (_interactionMode == InteractionMode.PanViewport && _hasPendingPanUpdate) {
      FlushPendingPan();
    } else if (_interactionMode == InteractionMode.ResizeLayer && _hasPendingResizeUpdate) {
      _hasPendingResizeUpdate = false;
      UpdateResizedVisualTransform();
    } else if (_interactionMode == InteractionMode.DragLayer && _hasPendingDragTarget) {
      FlushPendingDrag(_activeVisualEntry, _activeLayer);
    }

    if (_interactionMode == InteractionMode.None) {
      UnhookRendering();
    }
  }

  private void FlushPendingPan() {
    _hasPendingPanUpdate = false;
    (int monW, int monH) = GetMonitorSize();
    _viewport.SetPan(_pendingPanX, _pendingPanY, monW, monH, ActualWidth, ActualHeight);
    CommitViewportChange();
  }

  private bool FlushPendingDrag(LayerVisualEntry? entry, LayerItemViewModel? layer) {
    _hasPendingDragTarget = false;
    if (layer is null || !layer.SetOffsetsFromDrag(_pendingDragTargetX, _pendingDragTargetY, notifyModified: false)) {
      return false;
    }

    UpdateDraggedVisualTransform(entry, layer);
    NotifyInteractiveDragSafely();
    return true;
  }

  private void EndInteraction(bool commitPending) {
    if (_interactionMode == InteractionMode.None) {
      return;
    }

    InteractionMode mode = _interactionMode;
    LayerItemViewModel? layer = _activeLayer;
    LayerVisualEntry? visualEntry = _activeVisualEntry;
    bool hadPendingPan = _hasPendingPanUpdate;
    bool hadPendingDrag = _hasPendingDragTarget;

    _interactionMode = InteractionMode.None;
    _activeLayer = null;
    _activeVisualEntry = null;
    _activeResizeHandle = PreviewResizeHandle.None;
    _hasPendingResizeUpdate = false;
    _hasPendingDragTarget = false;
    _hasPendingPanUpdate = false;

    UnhookRendering();
    if (IsMouseCaptured) {
      ReleaseMouseCapture();
    }

    if (visualEntry is not null) {
      RenderOptions.SetBitmapScalingMode(visualEntry.Visual, BitmapScalingMode.LowQuality);
      if (mode == InteractionMode.ResizeLayer) {
        visualEntry.Visual.Transform = visualEntry.Transform;
      }
    }

    bool needsRebuild = false;
    bool needsNotifyDrag = false;

    if (commitPending) {
      if (mode == InteractionMode.PanViewport && hadPendingPan) {
        (int monW, int monH) = GetMonitorSize();
        _viewport.SetPan(_pendingPanX, _pendingPanY, monW, monH, ActualWidth, ActualHeight);
        ViewportChanged?.Invoke(this, EventArgs.Empty);
        needsRebuild = true;
      } else if (mode == InteractionMode.ResizeLayer && layer is not null) {
        if (layer.SetBoundsFromResize(_resizeCurX, _resizeCurY, _resizeCurW, _resizeCurH, notifyModified: false)) {
          needsNotifyDrag = true;
          needsRebuild = true;
        } else {
          RedrawSelectedFrameAndTag();
        }
      } else if (mode == InteractionMode.DragLayer && hadPendingDrag && layer is not null) {
        if (layer.SetOffsetsFromDrag(_pendingDragTargetX, _pendingDragTargetY, notifyModified: false)) {
          UpdateDraggedVisualTransform(visualEntry, layer);
          needsNotifyDrag = true;
        }
      }
    } else if (mode == InteractionMode.ResizeLayer) {
      needsRebuild = true;
    }

    if (mode is InteractionMode.DragLayer or InteractionMode.ResizeLayer) {
      _viewModel?.EndUndoBatch();
    }

    if (needsNotifyDrag) {
      NotifyInteractiveDragSafely();
    }

    if (needsRebuild) {
      RebuildSceneVisuals();
    }

    UpdateHoverCursor(Mouse.GetPosition(this));
  }

  private void NotifyInteractiveDragSafely() {
    _isApplyingInteractiveDrag = true;
    try {
      _viewModel?.NotifyInteractiveDragChanged();
    } finally {
      _isApplyingInteractiveDrag = false;
    }
  }

  private void CommitViewportChange() {
    RebuildSceneVisuals();
    ViewportChanged?.Invoke(this, EventArgs.Empty);
  }

  private void UpdateHoverCursor(Point canvasPos) {
    Cursor desired = Cursors.Arrow;
    if (_viewModel is { IsEditMode: true }) {
      PreviewResizeHandle hoverHandle = HitTestSelectedResizeHandle(canvasPos);
      desired = PreviewResizeGeometry.GetCursorForHandle(hoverHandle);
    }
    SetCursorIfChanged(desired);
  }

  private void SetCursorIfChanged(Cursor desired) {
    if (!ReferenceEquals(Cursor, desired)) {
      Cursor = desired;
    }
  }

  private bool IsActiveLayerStillValid() {
    if (_activeLayer is null || _viewModel is not { IsEditMode: true } || !_activeLayer.IsEnabled || _activeLayer.IsLocked) {
      return false;
    }

    IReadOnlyList<LayerItemViewModel> layers = _viewModel.DisplayLayers;
    for (int i = 0; i < layers.Count; i++) {
      if (ReferenceEquals(layers[i], _activeLayer)) {
        return true;
      }
    }
    return false;
  }

  private (int Width, int Height) GetMonitorSize() =>
      PreviewViewportController.NormalizeMonitorSize(_viewModel?.ActiveMonitorWidth, _viewModel?.ActiveMonitorHeight);

  private string ResolvePath(string rawPath) => _viewModel?.ResolveLayerFilePath(rawPath) ?? rawPath;

  private static bool IsMonitorPointInsideLayer(LayerItemViewModel layer, Point monPt) {
    double w = Math.Max(8.0, layer.ScaledImageWidth);
    double h = Math.Max(8.0, layer.ScaledImageHeight);
    return monPt.X >= layer.OffsetX && monPt.X <= layer.OffsetX + w &&
           monPt.Y >= layer.OffsetY && monPt.Y <= layer.OffsetY + h;
  }

  private static Rect ComputeLayerFrameRect(LayerItemViewModel layer, Rect viewport, double scale) =>
      new(
          viewport.Left + (layer.OffsetX * scale),
          viewport.Top + (layer.OffsetY * scale),
          Math.Max(6.0, layer.ScaledImageWidth * scale),
          Math.Max(6.0, layer.ScaledImageHeight * scale));

  private static Rect GetTranslatedFrameRect(LayerVisualEntry entry) =>
      new(
          entry.BaseFrameRect.Left + entry.Transform.X,
          entry.BaseFrameRect.Top + entry.Transform.Y,
          entry.BaseFrameRect.Width,
          entry.BaseFrameRect.Height);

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

    (int lw, int lh, BitmapSource? thumb, string? resolvedPath, DateTime lastWriteUtc) =
        _assets.ResolveLayerProxy(layer, ResolvePath);
    Rect coreRect = new(
        viewport.Left + (layer.OffsetX * scale),
        viewport.Top + (layer.OffsetY * scale),
        Math.Max(2.0, lw * scale),
        Math.Max(2.0, lh * scale));

    if (thumb is not null && resolvedPath is not null) {
      FeatheredProxyEntry feathered = _assets.ResolveFeatheredMaskProxy(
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

        dc.DrawRectangle(_assets.GetCachedLayerBrush(feathered.Bitmap, effDim), null, drawRect);
      }
    } else {
      byte coreAlpha = (byte)Math.Clamp((int)Math.Round(effDim * 255.0), 0, 255);
      dc.DrawRectangle(PreviewChromeRenderer.GetCachedBlackAlphaBrush(coreAlpha), null, coreRect);
    }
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
      PreviewChromeRenderer.DrawBackdropContent(dc, viewport, customBg);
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
    var geom = new RectangleGeometry(rect);
    geom.Freeze();
    _cachedClipGeometry = geom;
    return geom;
  }

  private void ClearAllVisuals() {
    using (_backdropVisual.RenderOpen()) { }
    using (_selectedFrameVisual.RenderOpen()) { }
    using (_chromeVisual.RenderOpen()) { }
    using (_coordTagVisual.RenderOpen()) { }
  }

  public void Dispose() {
    EndInteraction(commitPending: false);
    _layerVisualEntries.Clear();
    _layersClipHost.Children.Clear();
    _layersClipHost.Clip = null;
    ClearAllVisuals();
    _selectedVisualEntry = null;
    _resizeTransformGroup = null;
    _viewModel = null;
    _cachedBackdropBitmap = null;
    _cachedBackdropSourceBg = null;
    _cachedClipGeometry = null;
    _chrome.ClearCachedText();
    _assets.Dispose();
  }
}
