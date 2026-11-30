using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OledShield.UI.Preview;

/// <summary>
/// Renders static frozen preview chrome (backdrop gradient/grid, monitor border,
/// selection frame + resize handles, coordinate tag, and zoom badge) for <see cref="LivePreviewCanvas"/>.
/// </summary>
internal sealed class PreviewChromeRenderer {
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

  static PreviewChromeRenderer() {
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

  private struct CachedFormattedText {
    public string? Text;
    public double PixelsPerDip;
    public FormattedText? Formatted;
  }

  private CachedFormattedText _coordTagCache;
  private CachedFormattedText _zoomBadgeCache;

  public static Pen UnselectedLayerOutlinePen => UnselectedLayerPen;
  public static Pen MonitorOutlinePen => MonitorBorderPen;

  public static SolidColorBrush GetCachedBlackAlphaBrush(byte alpha) {
    SolidColorBrush? brush = CachedBlackAlphaBrushes[alpha];
    if (brush is null) {
      brush = new SolidColorBrush(Color.FromArgb(alpha, 0, 0, 0));
      brush.Freeze();
      CachedBlackAlphaBrushes[alpha] = brush;
    }
    return brush;
  }

  public static void DrawBackdropContent(DrawingContext dc, Rect viewport, BitmapSource? customBg) {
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
  }

  public static void DrawSelectedFrame(
      DrawingContext dc,
      Rect frame,
      bool isLocked,
      bool showHandles,
      bool includeEdgeHandles) {
    dc.DrawRectangle(null, isLocked ? LockedSelectedLayerPen : SelectedLayerPen, frame);
    if (!showHandles) {
      return;
    }

    Span<(PreviewResizeHandle Handle, Point Position)> handles = stackalloc (PreviewResizeHandle, Point)[8];
    int count = PreviewResizeGeometry.GetHandlePositions(frame, includeEdgeHandles, handles);
    const double half = PreviewResizeGeometry.HandleHalfSize;
    const double size = half * 2.0;

    for (int i = 0; i < count; i++) {
      Point hp = handles[i].Position;
      dc.DrawRectangle(HandleFillBrush, HandleBorderPen, new Rect(hp.X - half, hp.Y - half, size, size));
    }
  }

  public void DrawCoordinateTag(
      DrawingContext dc,
      Rect viewport,
      Rect layerRect,
      string text,
      double pixelsPerDip) {
    FormattedText formatted = GetOrCreateFormattedText(ref _coordTagCache, text, pixelsPerDip);
    double boxW = formatted.Width + 10;
    double boxH = formatted.Height + 4;
    double x = Math.Clamp(layerRect.Left, viewport.Left + 2, Math.Max(viewport.Left + 2, viewport.Right - boxW - 2));
    double y = layerRect.Top - boxH - 2 >= viewport.Top + 2
        ? layerRect.Top - boxH - 2
        : Math.Min(viewport.Bottom - boxH - 2, layerRect.Top + 3);

    dc.DrawRoundedRectangle(TagBackgroundBrush, null, new Rect(x, y, boxW, boxH), 3, 3);
    dc.DrawText(formatted, new Point(x + 5, y + 2));
  }

  public void DrawZoomBadge(
      DrawingContext dc,
      Rect visibleViewport,
      string text,
      double pixelsPerDip) {
    FormattedText formatted = GetOrCreateFormattedText(ref _zoomBadgeCache, text, pixelsPerDip);
    double boxW = formatted.Width + 12;
    double boxH = formatted.Height + 6;
    double x = Math.Max(visibleViewport.Left + 6, visibleViewport.Right - boxW - 6);
    double y = visibleViewport.Top + 6;

    dc.DrawRoundedRectangle(TagBackgroundBrush, MonitorBorderPen, new Rect(x, y, boxW, boxH), 4, 4);
    dc.DrawText(formatted, new Point(x + 6, y + 3));
  }

  public void ClearCachedText() {
    _coordTagCache = default;
    _zoomBadgeCache = default;
  }

  private static FormattedText GetOrCreateFormattedText(
      ref CachedFormattedText cache,
      string text,
      double pixelsPerDip) {
    double safeDpi = pixelsPerDip > 0.1 ? pixelsPerDip : 1.0;
    if (cache.Formatted is not null &&
        Math.Abs(cache.PixelsPerDip - safeDpi) < 0.001 &&
        string.Equals(cache.Text, text, StringComparison.Ordinal)) {
      return cache.Formatted;
    }

    var formatted = new FormattedText(
        text,
        CultureInfo.InvariantCulture,
        FlowDirection.LeftToRight,
        ConsolasTypeface,
        11.0,
        Brushes.White,
        safeDpi);

    cache.Text = text;
    cache.PixelsPerDip = safeDpi;
    cache.Formatted = formatted;
    return formatted;
  }
}
