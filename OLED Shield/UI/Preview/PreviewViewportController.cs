using System.Windows;

namespace OledShield.UI.Preview;

/// <summary>
/// Pure viewport, zoom, pan, scrollbar, and coordinate-mapping state for <see cref="LivePreviewCanvas"/>.
/// </summary>
internal sealed class PreviewViewportController {
  public const double MinZoom = 1.0;
  public const double MaxZoom = 12.0;
  public const double ZoomActiveThreshold = 1.01;
  public const double ZoomSnapToOneThreshold = 1.02;
  public const double ZoomResetEpsilon = 1.0001;
  public const double MinCanvasDimension = 8.0;
  public const int DefaultMonitorWidth = 3840;
  public const int DefaultMonitorHeight = 2160;

  public double Zoom { get; private set; } = MinZoom;
  public double PanX { get; private set; }
  public double PanY { get; private set; }
  public bool IsZoomed => Zoom > ZoomActiveThreshold;

  public static (int Width, int Height) NormalizeMonitorSize(int? width, int? height) =>
      (Math.Max(1, width ?? DefaultMonitorWidth), Math.Max(1, height ?? DefaultMonitorHeight));

  public static Rect ComputeAspectFitRect(int monitorW, int monitorH, double canvasW, double canvasH) {
    int safeMonW = Math.Max(1, monitorW);
    int safeMonH = Math.Max(1, monitorH);
    double scale = Math.Min(canvasW / safeMonW, canvasH / safeMonH);
    double w = safeMonW * scale;
    double h = safeMonH * scale;
    return new Rect((canvasW - w) * 0.5, (canvasH - h) * 0.5, w, h);
  }

  /// <summary>
  /// Computes the clamped viewport rectangle without mutating controller state.
  /// </summary>
  public Rect ComputeViewport(int monitorW, int monitorH, double canvasW, double canvasH) {
    Rect baseVp = ComputeAspectFitRect(monitorW, monitorH, canvasW, canvasH);
    if (Zoom <= ZoomResetEpsilon) {
      return baseVp;
    }

    double w = baseVp.Width * Zoom;
    double h = baseVp.Height * Zoom;
    double left = baseVp.Left + PanX;
    double top = baseVp.Top + PanY;

    left = w <= canvasW
        ? (canvasW - w) * 0.5
        : Math.Clamp(left, canvasW - w, 0.0);

    top = h <= canvasH
        ? (canvasH - h) * 0.5
        : Math.Clamp(top, canvasH - h, 0.0);

    return new Rect(left, top, w, h);
  }

  /// <summary>
  /// Explicitly normalizes and clamps <see cref="Zoom"/>, <see cref="PanX"/>, and <see cref="PanY"/>
  /// for the given monitor and canvas dimensions.
  /// </summary>
  public void ClampState(int monitorW, int monitorH, double canvasW, double canvasH) {
    if (Zoom <= ZoomResetEpsilon) {
      Zoom = MinZoom;
      PanX = 0;
      PanY = 0;
      return;
    }

    Rect baseVp = ComputeAspectFitRect(monitorW, monitorH, canvasW, canvasH);
    Rect clampedVp = ComputeViewport(monitorW, monitorH, canvasW, canvasH);
    PanX = clampedVp.Left - baseVp.Left;
    PanY = clampedVp.Top - baseVp.Top;
  }

  public LivePreviewCanvas.PreviewScrollState GetScrollState(
      int monitorW,
      int monitorH,
      double canvasW,
      double canvasH) {
    if (canvasW < MinCanvasDimension || canvasH < MinCanvasDimension || !IsZoomed) {
      return new LivePreviewCanvas.PreviewScrollState(
          false,
          0,
          0,
          Math.Max(1, canvasW),
          0,
          0,
          Math.Max(1, canvasH));
    }

    Rect vp = ComputeViewport(monitorW, monitorH, canvasW, canvasH);
    double maxX = Math.Max(0.0, vp.Width - canvasW);
    double maxY = Math.Max(0.0, vp.Height - canvasH);
    double offsetX = maxX > 0.0 ? Math.Clamp(-vp.Left, 0.0, maxX) : 0.0;
    double offsetY = maxY > 0.0 ? Math.Clamp(-vp.Top, 0.0, maxY) : 0.0;

    return new LivePreviewCanvas.PreviewScrollState(true, offsetX, maxX, canvasW, offsetY, maxY, canvasH);
  }

  public bool SetScrollOffset(
      double? scrollOffsetX,
      double? scrollOffsetY,
      int monitorW,
      int monitorH,
      double canvasW,
      double canvasH) {
    if (canvasW < MinCanvasDimension || canvasH < MinCanvasDimension || !IsZoomed) {
      return false;
    }

    Rect baseVp = ComputeAspectFitRect(monitorW, monitorH, canvasW, canvasH);
    if (scrollOffsetX.HasValue) {
      PanX = (-scrollOffsetX.Value) - baseVp.Left;
    }
    if (scrollOffsetY.HasValue) {
      PanY = (-scrollOffsetY.Value) - baseVp.Top;
    }

    ClampState(monitorW, monitorH, canvasW, canvasH);
    return true;
  }

  public bool ApplyCursorZoom(
      Point canvasPos,
      int wheelDelta,
      int monitorW,
      int monitorH,
      double canvasW,
      double canvasH) {
    if (canvasW < MinCanvasDimension || canvasH < MinCanvasDimension || wheelDelta == 0) {
      return false;
    }

    int safeMonW = Math.Max(1, monitorW);
    int safeMonH = Math.Max(1, monitorH);
    Rect oldVp = ComputeViewport(safeMonW, safeMonH, canvasW, canvasH);
    double oldScale = Math.Max(0.0001, oldVp.Width / safeMonW);
    double monX = (canvasPos.X - oldVp.Left) / oldScale;
    double monY = (canvasPos.Y - oldVp.Top) / oldScale;

    double factor = wheelDelta > 0 ? 1.20 : (1.0 / 1.20);
    double newZoom = Math.Clamp(Zoom * factor, MinZoom, MaxZoom);
    if (newZoom < ZoomSnapToOneThreshold) {
      newZoom = MinZoom;
    }

    Rect baseVp = ComputeAspectFitRect(safeMonW, safeMonH, canvasW, canvasH);
    double newScale = (baseVp.Width * newZoom) / safeMonW;
    double newLeft = canvasPos.X - (monX * newScale);
    double newTop = canvasPos.Y - (monY * newScale);

    Zoom = newZoom;
    PanX = newLeft - baseVp.Left;
    PanY = newTop - baseVp.Top;
    ClampState(safeMonW, safeMonH, canvasW, canvasH);
    return true;
  }

  public bool ApplyWheelScroll(
      bool horizontal,
      int wheelDelta,
      int monitorW,
      int monitorH,
      double canvasW,
      double canvasH) {
    if (!IsZoomed || canvasW < MinCanvasDimension || canvasH < MinCanvasDimension || wheelDelta == 0) {
      return false;
    }

    double notches = wheelDelta / 120.0;
    if (horizontal) {
      PanX += Math.Max(40.0, canvasW * 0.14) * notches;
    } else {
      PanY += Math.Max(40.0, canvasH * 0.14) * notches;
    }

    ClampState(monitorW, monitorH, canvasW, canvasH);
    return true;
  }

  public void SetPan(double panX, double panY, int monitorW, int monitorH, double canvasW, double canvasH) {
    PanX = panX;
    PanY = panY;
    ClampState(monitorW, monitorH, canvasW, canvasH);
  }

  public bool ResetZoom() {
    if (Zoom <= ZoomResetEpsilon && Math.Abs(PanX) < 0.001 && Math.Abs(PanY) < 0.001) {
      return false;
    }

    Zoom = MinZoom;
    PanX = 0;
    PanY = 0;
    return true;
  }

  public bool TryMapCanvasToMonitor(
      Point canvasPoint,
      int monitorW,
      int monitorH,
      double canvasW,
      double canvasH,
      out Point monitorPx) {
    if (canvasW < MinCanvasDimension || canvasH < MinCanvasDimension) {
      monitorPx = default;
      return false;
    }

    int safeMonW = Math.Max(1, monitorW);
    Rect vp = ComputeViewport(safeMonW, monitorH, canvasW, canvasH);
    Rect visibleVp = Rect.Intersect(vp, new Rect(0, 0, canvasW, canvasH));
    if (visibleVp.IsEmpty || !visibleVp.Contains(canvasPoint)) {
      monitorPx = default;
      return false;
    }

    double scale = Math.Max(0.0001, vp.Width / safeMonW);
    monitorPx = new Point((canvasPoint.X - vp.Left) / scale, (canvasPoint.Y - vp.Top) / scale);
    return true;
  }

  public Point MapCanvasToMonitorUnclamped(
      Point canvasPoint,
      int monitorW,
      int monitorH,
      double canvasW,
      double canvasH) {
    int safeMonW = Math.Max(1, monitorW);
    Rect vp = ComputeViewport(safeMonW, monitorH, canvasW, canvasH);
    double scale = Math.Max(0.0001, vp.Width / safeMonW);
    return new Point((canvasPoint.X - vp.Left) / scale, (canvasPoint.Y - vp.Top) / scale);
  }
}
