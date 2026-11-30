using System.Windows;
using System.Windows.Input;

namespace OledShield.UI.Preview;

internal enum PreviewResizeHandle {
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

/// <summary>
/// Shared resize-handle geometry, hit-testing, cursor mapping, and bounds calculation
/// for <see cref="LivePreviewCanvas"/>.
/// </summary>
internal static class PreviewResizeGeometry {
  public const double HandleHalfSize = 4.0;
  public const double DefaultHitRadius = 7.0;
  public const int MinLayerSizePx = 16;

  public static Point GetHandlePoint(Rect frame, PreviewResizeHandle handle) {
    double cx = frame.Left + (frame.Width * 0.5);
    double cy = frame.Top + (frame.Height * 0.5);

    return handle switch {
      PreviewResizeHandle.TopLeft => new Point(frame.Left, frame.Top),
      PreviewResizeHandle.Top => new Point(cx, frame.Top),
      PreviewResizeHandle.TopRight => new Point(frame.Right, frame.Top),
      PreviewResizeHandle.Right => new Point(frame.Right, cy),
      PreviewResizeHandle.BottomRight => new Point(frame.Right, frame.Bottom),
      PreviewResizeHandle.Bottom => new Point(cx, frame.Bottom),
      PreviewResizeHandle.BottomLeft => new Point(frame.Left, frame.Bottom),
      PreviewResizeHandle.Left => new Point(frame.Left, cy),
      _ => default
    };
  }

  public static int GetHandlePositions(
      Rect frame,
      bool includeEdges,
      Span<(PreviewResizeHandle Handle, Point Position)> destination) {
    destination[0] = (PreviewResizeHandle.TopLeft, new Point(frame.Left, frame.Top));
    destination[1] = (PreviewResizeHandle.TopRight, new Point(frame.Right, frame.Top));
    destination[2] = (PreviewResizeHandle.BottomRight, new Point(frame.Right, frame.Bottom));
    destination[3] = (PreviewResizeHandle.BottomLeft, new Point(frame.Left, frame.Bottom));

    if (!includeEdges) {
      return 4;
    }

    double cx = frame.Left + (frame.Width * 0.5);
    double cy = frame.Top + (frame.Height * 0.5);
    destination[4] = (PreviewResizeHandle.Top, new Point(cx, frame.Top));
    destination[5] = (PreviewResizeHandle.Right, new Point(frame.Right, cy));
    destination[6] = (PreviewResizeHandle.Bottom, new Point(cx, frame.Bottom));
    destination[7] = (PreviewResizeHandle.Left, new Point(frame.Left, cy));
    return 8;
  }

  public static PreviewResizeHandle HitTestHandle(
      Rect frame,
      Point canvasPos,
      bool includeEdges,
      double hitRadius = DefaultHitRadius) {
    Span<(PreviewResizeHandle Handle, Point Position)> handles = stackalloc (PreviewResizeHandle, Point)[8];
    int count = GetHandlePositions(frame, includeEdges, handles);
    for (int i = 0; i < count; i++) {
      Point hp = handles[i].Position;
      if (Math.Abs(canvasPos.X - hp.X) <= hitRadius && Math.Abs(canvasPos.Y - hp.Y) <= hitRadius) {
        return handles[i].Handle;
      }
    }

    return PreviewResizeHandle.None;
  }

  public static Cursor GetCursorForHandle(PreviewResizeHandle handle) => handle switch {
    PreviewResizeHandle.TopLeft or PreviewResizeHandle.BottomRight => Cursors.SizeNWSE,
    PreviewResizeHandle.TopRight or PreviewResizeHandle.BottomLeft => Cursors.SizeNESW,
    PreviewResizeHandle.Top or PreviewResizeHandle.Bottom => Cursors.SizeNS,
    PreviewResizeHandle.Left or PreviewResizeHandle.Right => Cursors.SizeWE,
    _ => Cursors.Hand
  };

  public static void ComputeResizedBounds(
      PreviewResizeHandle handle,
      Point startMouseMonitorPx,
      Point currentMouseMonitorPx,
      int origX,
      int origY,
      int origW,
      int origH,
      int monitorW,
      int monitorH,
      bool isGeometricShape,
      bool clampToBounds,
      int minWidthPx,
      int minHeightPx,
      out int outX,
      out int outY,
      out int outW,
      out int outH) {
    int minW = Math.Max(MinLayerSizePx, minWidthPx);
    int minH = Math.Max(MinLayerSizePx, minHeightPx);
    int safeOrigW = Math.Max(1, origW);
    int safeOrigH = Math.Max(1, origH);
    int safeMonW = Math.Max(1, monitorW);
    int safeMonH = Math.Max(1, monitorH);

    int dx = (int)Math.Round(currentMouseMonitorPx.X - startMouseMonitorPx.X);
    int dy = (int)Math.Round(currentMouseMonitorPx.Y - startMouseMonitorPx.Y);

    bool moveLeft = handle is PreviewResizeHandle.TopLeft or PreviewResizeHandle.Left or PreviewResizeHandle.BottomLeft;
    bool moveRight = handle is PreviewResizeHandle.TopRight or PreviewResizeHandle.Right or PreviewResizeHandle.BottomRight;
    bool moveTop = handle is PreviewResizeHandle.TopLeft or PreviewResizeHandle.Top or PreviewResizeHandle.TopRight;
    bool moveBottom = handle is PreviewResizeHandle.BottomLeft or PreviewResizeHandle.Bottom or PreviewResizeHandle.BottomRight;

    int origRight = origX + safeOrigW;
    int origBottom = origY + safeOrigH;

    if (!isGeometricShape) {
      double aspect = safeOrigW / (double)safeOrigH;
      int rawW = moveRight ? safeOrigW + dx : safeOrigW - dx;
      int rawH = moveBottom ? safeOrigH + dy : safeOrigH - dy;

      double scaleW = rawW / (double)safeOrigW;
      double scaleH = rawH / (double)safeOrigH;
      double scale = Math.Abs(dx) >= Math.Abs(dy) ? scaleW : scaleH;

      double minScale = Math.Max(minW / (double)safeOrigW, minH / (double)safeOrigH);
      scale = Math.Max(minScale, scale);

      int availW = int.MaxValue;
      int availH = int.MaxValue;
      if (clampToBounds) {
        availW = moveLeft ? Math.Max(minW, origRight) : Math.Max(minW, safeMonW - origX);
        availH = moveTop ? Math.Max(minH, origBottom) : Math.Max(minH, safeMonH - origY);
        double maxScale = Math.Min(availW / (double)safeOrigW, availH / (double)safeOrigH);
        scale = Math.Clamp(scale, minScale, Math.Max(minScale, maxScale));
      }

      outW = Math.Max(minW, (int)Math.Round(safeOrigW * scale));
      outH = Math.Max(minH, (int)Math.Round(outW / aspect));

      if (clampToBounds) {
        if (outW > availW) {
          outW = availW;
          outH = Math.Max(minH, (int)Math.Floor(outW / aspect));
        }
        if (outH > availH) {
          outH = availH;
          outW = Math.Clamp((int)Math.Floor(outH * aspect), minW, availW);
        }
      }

      outX = moveLeft ? origRight - outW : origX;
      outY = moveTop ? origBottom - outH : origY;
      if (clampToBounds) {
        outX = Math.Clamp(outX, 0, Math.Max(0, safeMonW - outW));
        outY = Math.Clamp(outY, 0, Math.Max(0, safeMonH - outH));
      }
      return;
    }

    int nx = origX;
    int ny = origY;
    int nw = safeOrigW;
    int nh = safeOrigH;

    if (moveRight) {
      nw = Math.Max(minW, safeOrigW + dx);
      if (clampToBounds) {
        nw = Math.Min(nw, Math.Max(minW, safeMonW - origX));
      }
    } else if (moveLeft) {
      nx = Math.Min(origX + dx, origRight - minW);
      if (clampToBounds) {
        nx = Math.Max(0, nx);
      }
      nw = origRight - nx;
    }

    if (moveBottom) {
      nh = Math.Max(minH, safeOrigH + dy);
      if (clampToBounds) {
        nh = Math.Min(nh, Math.Max(minH, safeMonH - origY));
      }
    } else if (moveTop) {
      ny = Math.Min(origY + dy, origBottom - minH);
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
}
