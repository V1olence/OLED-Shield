using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OledHelper.UI;

/// <summary>
/// Ultra-lightweight, strictly event-driven preview surface showing scaled monitor bounds,
/// optional custom background screenshot, downscaled layer thumbnails, outward feather halos,
/// and interactive drag positioning in Edit Mode.
/// Completely decoupled from <see cref="SettingsViewModel.IsOverlayEnabled"/> and deterministically
/// releases all background &amp; layer proxy bitmaps from RAM/VRAM upon <see cref="Dispose"/>.
/// </summary>
public sealed class LivePreviewCanvas : FrameworkElement, IDisposable
{
    private static readonly Brush DefaultBackdropBrush;
    private static readonly Pen GridLinePen;
    private static readonly Pen MonitorBorderPen;
    private static readonly Pen SelectedLayerPen;
    private static readonly Pen LockedSelectedLayerPen;
    private static readonly Pen UnselectedLayerPen;
    private static readonly Pen FeatherGuidePen;
    private static readonly Brush TagBackgroundBrush;

    static LivePreviewCanvas()
    {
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

        UnselectedLayerPen = new Pen(new SolidColorBrush(Color.FromArgb(110, 226, 232, 240)), 1.0)
        {
            DashStyle = DashStyles.Dash
        };
        UnselectedLayerPen.Freeze();

        FeatherGuidePen = new Pen(new SolidColorBrush(Color.FromArgb(95, 56, 189, 248)), 1.0)
        {
            DashStyle = DashStyles.Dot
        };
        FeatherGuidePen.Freeze();

        TagBackgroundBrush = new SolidColorBrush(Color.FromArgb(220, 11, 14, 20));
        TagBackgroundBrush.Freeze();
    }

    private readonly Dictionary<string, (DateTime LastWriteUtc, BitmapSource Bitmap)> _proxyThumbnailCache = new(StringComparer.OrdinalIgnoreCase);
    private string? _loadedBackgroundPath;
    private DateTime _loadedBackgroundWriteUtc;
    private BitmapSource? _loadedBackgroundBitmap;

    private SettingsViewModel? _viewModel;
    private LayerItemViewModel? _draggingLayer;
    private Point _dragStartMouseMonitorPx;
    private int _dragOrigOffsetX;
    private int _dragOrigOffsetY;

    private double _zoom = 1.0;
    private double _panX;
    private double _panY;
    private bool _isPanning;
    private Point _panStartMouseCanvas;
    private double _panStartX;
    private double _panStartY;

    public LivePreviewCanvas()
    {
        ClipToBounds = true;
    }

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

    public PreviewScrollState GetScrollState()
    {
        double canvasW = ActualWidth;
        double canvasH = ActualHeight;
        if (canvasW < 8 || canvasH < 8 || _zoom <= 1.01)
        {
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

    public void SetScrollOffset(double? scrollOffsetX, double? scrollOffsetY)
    {
        double canvasW = ActualWidth;
        double canvasH = ActualHeight;
        if (canvasW < 8 || canvasH < 8 || _zoom <= 1.01)
        {
            return;
        }

        int monW = Math.Max(1, _viewModel?.ActiveMonitorWidth ?? 3840);
        int monH = Math.Max(1, _viewModel?.ActiveMonitorHeight ?? 2160);
        Rect baseVp = ComputeAspectFitRect(monW, monH, canvasW, canvasH);

        if (scrollOffsetX.HasValue)
        {
            _panX = (-scrollOffsetX.Value) - baseVp.Left;
        }
        if (scrollOffsetY.HasValue)
        {
            _panY = (-scrollOffsetY.Value) - baseVp.Top;
        }

        _ = ComputeZoomedViewport(monW, monH, canvasW, canvasH);
        InvalidateVisual();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_zoom > 1.01)
        {
            int monW = Math.Max(1, _viewModel?.ActiveMonitorWidth ?? 3840);
            int monH = Math.Max(1, _viewModel?.ActiveMonitorHeight ?? 2160);
            if (ActualWidth >= 8 && ActualHeight >= 8)
            {
                _ = ComputeZoomedViewport(monW, monH, ActualWidth, ActualHeight);
            }
            ViewportChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void AttachViewModel(SettingsViewModel viewModel)
    {
        _viewModel = viewModel;
        RefreshPreview();
    }

    public void RefreshPreview()
    {
        SyncBackgroundBitmapMemory();
        Cursor = _viewModel is { IsEditMode: true } ? Cursors.Hand : Cursors.Arrow;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        LastRenderedLayerCount = 0;

        double canvasW = ActualWidth;
        double canvasH = ActualHeight;
        if (canvasW < 8 || canvasH < 8)
        {
            return;
        }

        int monW = Math.Max(1, _viewModel?.ActiveMonitorWidth ?? 3840);
        int monH = Math.Max(1, _viewModel?.ActiveMonitorHeight ?? 2160);

        // Ensure full canvas area is hit-testable for mouse wheel zoom even in letterbox margins.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, canvasW, canvasH));

        Rect viewport = ComputeZoomedViewport(monW, monH, canvasW, canvasH);
        Rect visibleViewport = Rect.Intersect(viewport, new Rect(0, 0, canvasW, canvasH));
        if (visibleViewport.IsEmpty)
        {
            visibleViewport = new Rect(0, 0, canvasW, canvasH);
        }
        double scale = viewport.Width / monW;

        dc.PushClip(new RectangleGeometry(visibleViewport));

        BitmapSource? customBg = ResolveCustomBackgroundBitmap();
        if (customBg is not null)
        {
            dc.DrawImage(customBg, viewport);
        }
        else
        {
            dc.DrawRectangle(DefaultBackdropBrush, null, viewport);
        }

        // 10x10 coordinate grid lines
        for (int i = 1; i < 10; i++)
        {
            double gx = viewport.Left + (viewport.Width * i / 10.0);
            double gy = viewport.Top + (viewport.Height * i / 10.0);
            dc.DrawLine(GridLinePen, new Point(gx, viewport.Top), new Point(gx, viewport.Bottom));
            dc.DrawLine(GridLinePen, new Point(viewport.Left, gy), new Point(viewport.Right, gy));
        }

        if (_viewModel is not null)
        {
            IReadOnlyList<LayerItemViewModel> layers = _viewModel.DisplayLayers;
            double globalDim = _viewModel.CurrentGlobalDimmingFraction;
            double globalStrength = _viewModel.CurrentGlobalFeatherStrengthFraction;

            // Decoupled from IsOverlayEnabled: ALWAYS composite enabled layers in the Live Preview window.
            // Iterate top-to-bottom (index 0 = topmost layer) and exclude upper layers' footprints from lower layers
            // so superimposed layers never blend or double-darken — the layer on top is strictly displayed.
            var viewportGeom = new RectangleGeometry(viewport);
            Geometry? occludedByUpperLayers = null;

            for (int i = 0; i < layers.Count; i++)
            {
                LayerItemViewModel layer = layers[i];
                if (!layer.IsEnabled)
                {
                    continue;
                }

                double effDim = layer.ResolveEffectiveDimming(globalDim);
                (int lw, int lh, BitmapSource? thumb) = ResolveLayerProxy(layer);
                Rect coreRect = new(
                    viewport.Left + (layer.OffsetX * scale),
                    viewport.Top + (layer.OffsetY * scale),
                    Math.Max(2.0, lw * scale),
                    Math.Max(2.0, lh * scale));

                int effSizePx = layer.ScaledEffectiveFeatherSizePx;
                double effStrength = layer.ResolveEffectiveFeatherStrength(globalStrength);
                double spreadScreenPx = effSizePx * scale;

                if (effDim > 0.005)
                {
                    if (occludedByUpperLayers is not null)
                    {
                        var remainingClip = new CombinedGeometry(GeometryCombineMode.Exclude, viewportGeom, occludedByUpperLayers);
                        dc.PushClip(remainingClip);
                    }

                    if (spreadScreenPx >= 1.0 && effStrength > 0.01)
                    {
                        const int bands = 6;
                        for (int b = bands; b >= 1; b--)
                        {
                            double t0 = (b - 1.0) / bands;
                            double t1 = (double)b / bands;
                            double pad0 = t0 * spreadScreenPx;
                            double pad1 = t1 * spreadScreenPx;
                            double falloff = ComputePreviewFalloff((t0 + t1) * 0.5, effStrength);
                            byte bandAlpha = (byte)Math.Clamp((int)Math.Round(effDim * falloff * 255.0), 0, 255);
                            if (bandAlpha <= 1)
                            {
                                continue;
                            }

                            Rect outer = InflateRect(coreRect, pad1);
                            Rect inner = InflateRect(coreRect, pad0);
                            var ringGeom = new CombinedGeometry(
                                GeometryCombineMode.Exclude,
                                new RectangleGeometry(outer),
                                new RectangleGeometry(inner));

                            var bandBrush = new SolidColorBrush(Color.FromArgb(bandAlpha, 0, 0, 0));
                            dc.DrawGeometry(bandBrush, null, ringGeom);
                        }
                    }

                    byte coreAlpha = (byte)Math.Clamp((int)Math.Round(effDim * 255.0), 0, 255);
                    var coreBrush = new SolidColorBrush(Color.FromArgb(coreAlpha, 0, 0, 0));

                    if (thumb is not null)
                    {
                        dc.PushOpacityMask(new ImageBrush(thumb));
                        dc.DrawRectangle(coreBrush, null, coreRect);
                        dc.Pop();
                    }
                    else
                    {
                        dc.DrawRectangle(coreBrush, null, coreRect);
                    }

                    if (occludedByUpperLayers is not null)
                    {
                        dc.Pop();
                    }
                }

                // Only occlude localized sub-regions via bounding rect so full-screen transparent PNG canvases
                // (e.g., 3840x2160 top/bottom bar masks) never clip out underlying layers through their transparent center.
                bool isFullScreenCanvas = lw >= (int)(monW * 0.90) && lh >= (int)(monH * 0.90);
                if (!isFullScreenCanvas)
                {
                    var layerCoreGeom = new RectangleGeometry(coreRect);
                    occludedByUpperLayers = occludedByUpperLayers is null
                        ? layerCoreGeom
                        : new CombinedGeometry(GeometryCombineMode.Union, occludedByUpperLayers, layerCoreGeom);
                }

                LastRenderedLayerCount++;
            }

            // Interactive layer bounding frames in Edit Mode (drawn bottom-to-top so topmost / selected frame stays clear)
            if (_viewModel.IsEditMode)
            {
                for (int i = layers.Count - 1; i >= 0; i--)
                {
                    LayerItemViewModel layer = layers[i];
                    bool isSelected = ReferenceEquals(layer, _viewModel.SelectedEditLayer);
                    (int lw, int lh, _) = ResolveLayerProxy(layer);
                    Rect rect = new(
                        viewport.Left + (layer.OffsetX * scale),
                        viewport.Top + (layer.OffsetY * scale),
                        Math.Max(6.0, lw * scale),
                        Math.Max(6.0, lh * scale));

                    if (isSelected)
                    {
                        int effSizePx = layer.ScaledEffectiveFeatherSizePx;
                        if (effSizePx > 0)
                        {
                            dc.DrawRectangle(null, FeatherGuidePen, InflateRect(rect, effSizePx * scale));
                        }
                        dc.DrawRectangle(null, layer.IsLocked ? LockedSelectedLayerPen : SelectedLayerPen, rect);
                        string tagPrefix = layer.IsLocked ? "🔒 " : string.Empty;
                        DrawCoordinateTag(dc, visibleViewport, rect, $"{tagPrefix}{layer.Name} ({layer.OffsetX}, {layer.OffsetY})");
                    }
                    else if (layer.IsEnabled)
                    {
                        dc.DrawRectangle(null, UnselectedLayerPen, rect);
                    }
                }
            }
        }

        dc.Pop();
        dc.DrawRectangle(null, MonitorBorderPen, visibleViewport);

        if (_zoom > 1.01)
        {
            DrawZoomBadge(dc, visibleViewport, $"{_zoom:0.0}×");
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_viewModel is not { IsEditMode: true })
        {
            return;
        }

        Point pos = e.GetPosition(this);
        if (!TryMapToMonitorPixels(pos, out Point monPt))
        {
            return;
        }

        LayerItemViewModel? selected = _viewModel.SelectedEditLayer;
        bool insideSelected = selected is not null && IsMonitorPointInsideLayer(selected, monPt);

        if (!insideSelected)
        {
            LayerItemViewModel? hitLayer = _viewModel.DisplayLayers.FirstOrDefault(l =>
                l.IsEnabled && IsMonitorPointInsideLayer(l, monPt));

            if (hitLayer is not null && !ReferenceEquals(hitLayer, selected))
            {
                _viewModel.SelectedEditLayer = hitLayer;
                selected = hitLayer;
            }
        }

        if (selected is null || selected.IsLocked)
        {
            InvalidateVisual();
            return;
        }

        _draggingLayer = selected;
        _dragStartMouseMonitorPx = monPt;
        _dragOrigOffsetX = selected.OffsetX;
        _dragOrigOffsetY = selected.OffsetY;
        CaptureMouse();
        Cursor = Cursors.SizeAll;
        InvalidateVisual();
        e.Handled = true;
    }

    private static bool IsMonitorPointInsideLayer(LayerItemViewModel layer, Point monPt)
    {
        double w = Math.Max(8.0, layer.ScaledImageWidth);
        double h = Math.Max(8.0, layer.ScaledImageHeight);
        return monPt.X >= layer.OffsetX && monPt.X <= layer.OffsetX + w &&
               monPt.Y >= layer.OffsetY && monPt.Y <= layer.OffsetY + h;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);

        if (!IsMouseOver)
        {
            return;
        }

        double canvasW = ActualWidth;
        double canvasH = ActualHeight;
        if (canvasW < 8 || canvasH < 8)
        {
            return;
        }

        Point pos = e.GetPosition(this);
        if (pos.X < 0 || pos.Y < 0 || pos.X > canvasW || pos.Y > canvasH)
        {
            return;
        }

        int monW = Math.Max(1, _viewModel?.ActiveMonitorWidth ?? 3840);
        int monH = Math.Max(1, _viewModel?.ActiveMonitorHeight ?? 2160);
        ModifierKeys mods = Keyboard.Modifiers;

        // Ctrl + Wheel: cursor-centered zoom (1.0x .. 12.0x)
        if ((mods & ModifierKeys.Control) != 0)
        {
            Rect oldVp = ComputeZoomedViewport(monW, monH, canvasW, canvasH);
            double oldScale = Math.Max(0.0001, oldVp.Width / monW);
            double monX = (pos.X - oldVp.Left) / oldScale;
            double monY = (pos.Y - oldVp.Top) / oldScale;

            double factor = e.Delta > 0 ? 1.20 : (1.0 / 1.20);
            double newZoom = Math.Clamp(_zoom * factor, 1.0, 12.0);
            if (newZoom < 1.02)
            {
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
            InvalidateVisual();
            ViewportChanged?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }

        if (_zoom <= 1.01)
        {
            return;
        }

        double notches = e.Delta / 120.0;

        // Alt + Wheel: horizontal scroll
        if ((mods & ModifierKeys.Alt) != 0)
        {
            double stepX = Math.Max(40.0, canvasW * 0.14) * notches;
            _panX += stepX;
            _ = ComputeZoomedViewport(monW, monH, canvasW, canvasH);
            InvalidateVisual();
            ViewportChanged?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }

        // Plain Wheel (no modifiers): vertical scroll
        if (mods == ModifierKeys.None)
        {
            double stepY = Math.Max(40.0, canvasH * 0.14) * notches;
            _panY += stepY;
            _ = ComputeZoomedViewport(monW, monH, canvasW, canvasH);
            InvalidateVisual();
            ViewportChanged?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton == MouseButton.Middle && _zoom > 1.01)
        {
            _isPanning = true;
            _panStartMouseCanvas = e.GetPosition(this);
            _panStartX = _panX;
            _panStartY = _panY;
            CaptureMouse();
            Cursor = Cursors.ScrollAll;
            e.Handled = true;
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.ChangedButton == MouseButton.Middle && _isPanning)
        {
            EndDrag();
            e.Handled = true;
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (_viewModel is null)
        {
            return;
        }

        List<LayerItemViewModel> enabledLayers = _viewModel.IsEditMode
            ? _viewModel.DisplayLayers.Where(l => l.IsEnabled).ToList()
            : [];

        if (enabledLayers.Count == 0 && _zoom <= 1.01)
        {
            return;
        }

        var menu = new ContextMenu();
        if (Application.Current?.TryFindResource("TrayContextMenuStyle") is Style menuStyle)
        {
            menu.Style = menuStyle;
        }

        foreach (LayerItemViewModel layer in enabledLayers)
        {
            LayerItemViewModel captured = layer;
            string header = captured.IsLocked ? $"🔒 {captured.Name}" : captured.Name;
            var item = new MenuItem
            {
                Header = header,
                IsCheckable = true,
                IsChecked = ReferenceEquals(captured, _viewModel.SelectedEditLayer)
            };
            item.Click += (_, _) =>
            {
                if (_viewModel is { IsEditMode: true })
                {
                    _viewModel.SelectedEditLayer = captured;
                    InvalidateVisual();
                }
            };
            menu.Items.Add(item);
        }

        if (_zoom > 1.01)
        {
            if (enabledLayers.Count > 0)
            {
                menu.Items.Add(new Separator());
            }

            var resetZoomItem = new MenuItem { Header = "Reset Zoom (100%)" };
            resetZoomItem.Click += (_, _) =>
            {
                _zoom = 1.0;
                _panX = 0;
                _panY = 0;
                InvalidateVisual();
                ViewportChanged?.Invoke(this, EventArgs.Empty);
            };
            menu.Items.Add(resetZoomItem);
        }

        menu.PlacementTarget = this;
        menu.IsOpen = true;
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (_isPanning)
        {
            Point pos = e.GetPosition(this);
            _panX = _panStartX + (pos.X - _panStartMouseCanvas.X);
            _panY = _panStartY + (pos.Y - _panStartMouseCanvas.Y);
            InvalidateVisual();
            ViewportChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (_draggingLayer is null || _viewModel is not { IsEditMode: true })
        {
            return;
        }

        Point dragPos = e.GetPosition(this);
        TryMapToMonitorPixelsUnclamped(dragPos, out Point monPt);

        int dx = (int)Math.Round(monPt.X - _dragStartMouseMonitorPx.X);
        int dy = (int)Math.Round(monPt.Y - _dragStartMouseMonitorPx.Y);

        _draggingLayer.SetOffsetsFromDrag(_dragOrigOffsetX + dx, _dragOrigOffsetY + dy);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        EndDrag();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        EndDrag();
    }

    private void EndDrag()
    {
        if (_draggingLayer is not null || _isPanning)
        {
            _draggingLayer = null;
            _isPanning = false;
            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }
            Cursor = _viewModel is { IsEditMode: true } ? Cursors.Hand : Cursors.Arrow;
            InvalidateVisual();
        }
    }

    private void SyncBackgroundBitmapMemory()
    {
        string? bgPath = _viewModel?.PreviewBackgroundImagePath;
        if (string.IsNullOrWhiteSpace(bgPath))
        {
            _loadedBackgroundBitmap = null;
            _loadedBackgroundPath = null;
            return;
        }

        ResolveCustomBackgroundBitmap();
    }

    private BitmapSource? ResolveCustomBackgroundBitmap()
    {
        string? bgPath = _viewModel?.PreviewBackgroundImagePath;
        if (string.IsNullOrWhiteSpace(bgPath))
        {
            _loadedBackgroundBitmap = null;
            _loadedBackgroundPath = null;
            return null;
        }

        try
        {
            string resolvedBg = _viewModel?.ResolveLayerFilePath(bgPath) ?? bgPath;
            string fullPath = Path.GetFullPath(resolvedBg);
            if (!File.Exists(fullPath))
            {
                _loadedBackgroundBitmap = null;
                _loadedBackgroundPath = null;
                return null;
            }

            DateTime writeUtc = File.GetLastWriteTimeUtc(fullPath);
            if (_loadedBackgroundBitmap is not null &&
                string.Equals(_loadedBackgroundPath, fullPath, StringComparison.OrdinalIgnoreCase) &&
                _loadedBackgroundWriteUtc == writeUtc)
            {
                return _loadedBackgroundBitmap;
            }

            byte[] bytes = File.ReadAllBytes(fullPath);
            using var ms = new MemoryStream(bytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            _loadedBackgroundPath = fullPath;
            _loadedBackgroundWriteUtc = writeUtc;
            _loadedBackgroundBitmap = bmp;
            return bmp;
        }
        catch
        {
            _loadedBackgroundBitmap = null;
            _loadedBackgroundPath = null;
            return null;
        }
    }

    private bool TryMapToMonitorPixels(Point canvasPoint, out Point monitorPx)
    {
        int monW = Math.Max(1, _viewModel?.ActiveMonitorWidth ?? 3840);
        int monH = Math.Max(1, _viewModel?.ActiveMonitorHeight ?? 2160);
        Rect vp = ComputeZoomedViewport(monW, monH, ActualWidth, ActualHeight);
        Rect visibleVp = Rect.Intersect(vp, new Rect(0, 0, ActualWidth, ActualHeight));
        if (!visibleVp.Contains(canvasPoint))
        {
            monitorPx = default;
            return false;
        }

        double scale = vp.Width / monW;
        monitorPx = new Point((canvasPoint.X - vp.Left) / scale, (canvasPoint.Y - vp.Top) / scale);
        return true;
    }

    private void TryMapToMonitorPixelsUnclamped(Point canvasPoint, out Point monitorPx)
    {
        int monW = Math.Max(1, _viewModel?.ActiveMonitorWidth ?? 3840);
        int monH = Math.Max(1, _viewModel?.ActiveMonitorHeight ?? 2160);
        Rect vp = ComputeZoomedViewport(monW, monH, ActualWidth, ActualHeight);
        double scale = Math.Max(0.0001, vp.Width / monW);
        monitorPx = new Point((canvasPoint.X - vp.Left) / scale, (canvasPoint.Y - vp.Top) / scale);
    }

    private Rect ComputeZoomedViewport(int monW, int monH, double canvasW, double canvasH)
    {
        Rect baseVp = ComputeAspectFitRect(monW, monH, canvasW, canvasH);
        if (_zoom <= 1.0001)
        {
            _zoom = 1.0;
            _panX = 0;
            _panY = 0;
            return baseVp;
        }

        double w = baseVp.Width * _zoom;
        double h = baseVp.Height * _zoom;
        double left = baseVp.Left + _panX;
        double top = baseVp.Top + _panY;

        if (w <= canvasW)
        {
            left = (canvasW - w) * 0.5;
        }
        else
        {
            left = Math.Clamp(left, canvasW - w, 0.0);
        }

        if (h <= canvasH)
        {
            top = (canvasH - h) * 0.5;
        }
        else
        {
            top = Math.Clamp(top, canvasH - h, 0.0);
        }

        _panX = left - baseVp.Left;
        _panY = top - baseVp.Top;
        return new Rect(left, top, w, h);
    }

    private (int Width, int Height, BitmapSource? Thumbnail) ResolveLayerProxy(LayerItemViewModel layer)
    {
        int scaledW = layer.ScaledImageWidth;
        int scaledH = layer.ScaledImageHeight;

        if (string.IsNullOrWhiteSpace(layer.PngFilePath))
        {
            return (scaledW, scaledH, null);
        }

        string path = _viewModel?.ResolveLayerFilePath(layer.PngFilePath) ?? layer.PngFilePath;
        try
        {
            if (!File.Exists(path))
            {
                return (scaledW, scaledH, null);
            }

            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(path);
            if (_proxyThumbnailCache.TryGetValue(path, out (DateTime LastWriteUtc, BitmapSource Bitmap) cached) &&
                cached.LastWriteUtc == lastWriteUtc)
            {
                return (scaledW, scaledH, cached.Bitmap);
            }

            byte[] bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            if (layer.ImageWidth > 384)
            {
                bmp.DecodePixelWidth = 384;
            }
            bmp.EndInit();
            bmp.Freeze();

            _proxyThumbnailCache[path] = (lastWriteUtc, bmp);
            return (scaledW, scaledH, bmp);
        }
        catch
        {
            return (scaledW, scaledH, null);
        }
    }

    private static void DrawCoordinateTag(DrawingContext dc, Rect viewport, Rect layerRect, string text)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface("Consolas"),
            11.0,
            Brushes.White,
            1.0);

        double boxW = formatted.Width + 10;
        double boxH = formatted.Height + 4;
        double x = Math.Clamp(layerRect.Left, viewport.Left + 2, Math.Max(viewport.Left + 2, viewport.Right - boxW - 2));
        double y = layerRect.Top - boxH - 2 >= viewport.Top + 2
            ? layerRect.Top - boxH - 2
            : Math.Min(viewport.Bottom - boxH - 2, layerRect.Top + 3);

        dc.DrawRoundedRectangle(TagBackgroundBrush, null, new Rect(x, y, boxW, boxH), 3, 3);
        dc.DrawText(formatted, new Point(x + 5, y + 2));
    }

    private static void DrawZoomBadge(DrawingContext dc, Rect visibleViewport, string text)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface("Consolas"),
            11.0,
            Brushes.White,
            1.0);

        double boxW = formatted.Width + 12;
        double boxH = formatted.Height + 6;
        double x = Math.Max(visibleViewport.Left + 6, visibleViewport.Right - boxW - 6);
        double y = visibleViewport.Top + 6;

        dc.DrawRoundedRectangle(TagBackgroundBrush, MonitorBorderPen, new Rect(x, y, boxW, boxH), 4, 4);
        dc.DrawText(formatted, new Point(x + 6, y + 3));
    }

    private static Rect ComputeAspectFitRect(int srcW, int srcH, double dstW, double dstH)
    {
        double scale = Math.Min(dstW / srcW, dstH / srcH);
        double w = srcW * scale;
        double h = srcH * scale;
        return new Rect((dstW - w) * 0.5, (dstH - h) * 0.5, w, h);
    }

    private static Rect InflateRect(Rect r, double pad) =>
        new(r.Left - pad, r.Top - pad, Math.Max(1, r.Width + (pad * 2)), Math.Max(1, r.Height + (pad * 2)));

    private static double ComputePreviewFalloff(double normDist, double strength)
    {
        if (normDist <= 0) return 1.0;
        if (normDist >= 1) return 0.0;
        double s = Math.Max(0.05, strength);
        double exponent = 0.45 + ((1.0 - s) * 2.4);
        double t = 1.0 - normDist;
        return Math.Pow(t * t * (3.0 - (2.0 * t)), exponent);
    }

    public void Dispose()
    {
        _draggingLayer = null;
        _viewModel = null;
        _loadedBackgroundBitmap = null;
        _loadedBackgroundPath = null;
        _proxyThumbnailCache.Clear();
    }
}
