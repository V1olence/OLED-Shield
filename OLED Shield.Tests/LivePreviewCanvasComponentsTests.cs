using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using OledShield.Models;
using OledShield.Tests.TestHelpers;
using OledShield.UI;
using OledShield.UI.Preview;
using Xunit;
using Point = System.Windows.Point;

namespace OledShield.Tests;

public sealed class LivePreviewCanvasComponentsTests : IDisposable {
  private readonly string _tempDir = Path.Combine(
      Path.GetTempPath(),
      "OledShieldPreviewTests_" + Guid.NewGuid().ToString("N"));

  public void Dispose() {
    if (Directory.Exists(_tempDir)) {
      Directory.Delete(_tempDir, recursive: true);
    }
  }

  [Fact]
  public void ViewportController_ComputeAspectFitRect_CentersAndPreservesAspect() {
    Rect wide = PreviewViewportController.ComputeAspectFitRect(1920, 1080, 1200, 600);
    Assert.Equal(600.0, wide.Height, 3);
    Assert.Equal(1920.0 / 1080.0 * 600.0, wide.Width, 3);
    Assert.True(wide.Left > 0);
    Assert.Equal(0.0, wide.Top, 3);

    Rect tall = PreviewViewportController.ComputeAspectFitRect(1920, 1080, 800, 800);
    Assert.Equal(800.0, tall.Width, 3);
    Assert.Equal(800.0 * 1080.0 / 1920.0, tall.Height, 3);
    Assert.Equal(0.0, tall.Left, 3);
    Assert.True(tall.Top > 0);
  }

  [Fact]
  public void ViewportController_ApplyCursorZoom_PreservesMonitorPointUnderCursorAndClamps() {
    var controller = new PreviewViewportController();
    const int monW = 3840;
    const int monH = 2160;
    const double canvasW = 960;
    const double canvasH = 540;
    var cursor = new Point(320, 180);

    Assert.True(controller.TryMapCanvasToMonitor(cursor, monW, monH, canvasW, canvasH, out Point beforeMon));
    Assert.True(controller.ApplyCursorZoom(cursor, 120, monW, monH, canvasW, canvasH));
    Assert.True(controller.IsZoomed);

    Assert.True(controller.TryMapCanvasToMonitor(cursor, monW, monH, canvasW, canvasH, out Point afterMon));
    Assert.Equal(beforeMon.X, afterMon.X, 1);
    Assert.Equal(beforeMon.Y, afterMon.Y, 1);

    for (int i = 0; i < 30; i++) {
      controller.ApplyCursorZoom(cursor, 120, monW, monH, canvasW, canvasH);
    }
    Assert.Equal(PreviewViewportController.MaxZoom, controller.Zoom, 4);

    for (int i = 0; i < 30; i++) {
      controller.ApplyCursorZoom(cursor, -120, monW, monH, canvasW, canvasH);
    }
    Assert.Equal(PreviewViewportController.MinZoom, controller.Zoom, 4);
    Assert.False(controller.IsZoomed);
  }

  [Fact]
  public void ViewportController_GetScrollState_IsPureAndRoundTripsWithSetScrollOffset() {
    var controller = new PreviewViewportController();
    const int monW = 3840;
    const int monH = 2160;
    const double canvasW = 800;
    const double canvasH = 450;

    controller.ApplyCursorZoom(new Point(400, 225), 240, monW, monH, canvasW, canvasH);
    double zoomBefore = controller.Zoom;
    double panXBefore = controller.PanX;
    double panYBefore = controller.PanY;

    LivePreviewCanvas.PreviewScrollState state = controller.GetScrollState(monW, monH, canvasW, canvasH);
    Assert.Equal(zoomBefore, controller.Zoom);
    Assert.Equal(panXBefore, controller.PanX);
    Assert.Equal(panYBefore, controller.PanY);
    Assert.True(state.IsZoomed);
    Assert.True(state.MaxScrollX > 0);
    Assert.True(state.MaxScrollY > 0);

    double targetX = state.MaxScrollX * 0.4;
    double targetY = state.MaxScrollY * 0.7;
    Assert.True(controller.SetScrollOffset(targetX, targetY, monW, monH, canvasW, canvasH));

    LivePreviewCanvas.PreviewScrollState updated = controller.GetScrollState(monW, monH, canvasW, canvasH);
    Assert.Equal(targetX, updated.ScrollOffsetX, 2);
    Assert.Equal(targetY, updated.ScrollOffsetY, 2);
  }

  [Fact]
  public void ViewportController_TryMapCanvasToMonitor_RejectsLetterboxMargins() {
    var controller = new PreviewViewportController();
    Assert.False(controller.TryMapCanvasToMonitor(new Point(5, 5), 1920, 1080, 1200, 600, out _));
    Assert.True(controller.TryMapCanvasToMonitor(new Point(600, 300), 1920, 1080, 1200, 600, out Point center));
    Assert.Equal(960, center.X, 1);
    Assert.Equal(540, center.Y, 1);
  }

  [Fact]
  public void ResizeGeometry_HitTestHandle_RespectsIncludeEdgesFlag() {
    var frame = new Rect(100, 100, 200, 100);

    Assert.Equal(PreviewResizeHandle.TopLeft, PreviewResizeGeometry.HitTestHandle(frame, new Point(102, 102), includeEdges: false));
    Assert.Equal(PreviewResizeHandle.None, PreviewResizeGeometry.HitTestHandle(frame, new Point(200, 100), includeEdges: false));

    Assert.Equal(PreviewResizeHandle.Top, PreviewResizeGeometry.HitTestHandle(frame, new Point(200, 100), includeEdges: true));
    Assert.Equal(PreviewResizeHandle.Right, PreviewResizeGeometry.HitTestHandle(frame, new Point(300, 150), includeEdges: true));
    Assert.Equal(PreviewResizeHandle.Bottom, PreviewResizeGeometry.HitTestHandle(frame, new Point(200, 200), includeEdges: true));
    Assert.Equal(PreviewResizeHandle.Left, PreviewResizeGeometry.HitTestHandle(frame, new Point(100, 150), includeEdges: true));
  }

  [Fact]
  public void ResizeGeometry_ProportionalClampedResize_NeverExceedsMonitorBounds() {
    PreviewResizeGeometry.ComputeResizedBounds(
        PreviewResizeHandle.BottomRight,
        startMouseMonitorPx: new Point(300, 300),
        currentMouseMonitorPx: new Point(5000, 5000),
        origX: 100,
        origY: 100,
        origW: 300,
        origH: 173,
        monitorW: 1920,
        monitorH: 1080,
        isGeometricShape: false,
        clampToBounds: true,
        minWidthPx: 16,
        minHeightPx: 16,
        out int outX,
        out int outY,
        out int outW,
        out int outH);

    Assert.True(outX >= 0 && outY >= 0);
    Assert.True(outX + outW <= 1920, $"Right edge {outX + outW} exceeded 1920");
    Assert.True(outY + outH <= 1080, $"Bottom edge {outY + outH} exceeded 1080");
  }

  [Fact]
  public void ResizeGeometry_RespectsCustomMinimumSizeForLargeMasks() {
    PreviewResizeGeometry.ComputeResizedBounds(
        PreviewResizeHandle.TopLeft,
        startMouseMonitorPx: new Point(0, 0),
        currentMouseMonitorPx: new Point(3990, 1990),
        origX: 0,
        origY: 0,
        origW: 4000,
        origH: 2000,
        monitorW: 4000,
        monitorH: 2000,
        isGeometricShape: false,
        clampToBounds: true,
        minWidthPx: 40,
        minHeightPx: 20,
        out int outX,
        out int outY,
        out int outW,
        out int outH);

    Assert.Equal(40, outW);
    Assert.Equal(20, outH);
    Assert.Equal(3960, outX);
    Assert.Equal(1980, outY);
  }

  [Fact]
  public void AlphaFeatherer_DilateAndBlur_ExpandCenterPixelAndPreserveZeroInput() {
    const int w = 15;
    const int h = 15;
    float[] src = new float[w * h];
    float[] tmp = new float[w * h];
    float[] dst = new float[w * h];
    float[] blurAlt = new float[w * h];

    // Zero input stays zero
    PreviewAlphaFeatherer.ApplySeparableDilate(src, tmp, dst, w, h, 2);
    float[] zeroBlurred = PreviewAlphaFeatherer.ApplyGaussianApproxBlur(dst, tmp, blurAlt, w, h, 1.5);
    Assert.All(zeroBlurred, v => Assert.Equal(0f, v));

    // Single center pixel expands to radius 2 square
    src[(7 * w) + 7] = 1.0f;
    PreviewAlphaFeatherer.ApplySeparableDilate(src, tmp, dst, w, h, 2);
    Assert.Equal(1.0f, dst[(5 * w) + 5]);
    Assert.Equal(1.0f, dst[(9 * w) + 9]);
    Assert.Equal(0.0f, dst[(4 * w) + 7]);

    float[] blurred = PreviewAlphaFeatherer.ApplyGaussianApproxBlur(dst, tmp, blurAlt, w, h, 1.5);
    Assert.True(blurred[(7 * w) + 7] > blurred[(4 * w) + 7]);
    Assert.True(blurred[(4 * w) + 7] > 0f);
  }

  [Fact]
  public void AssetCache_InvalidatesModifiedPngAndCapsUnknownDimensionDecode() {
    Directory.CreateDirectory(_tempDir);
    string pngPath = Path.Combine(_tempDir, "mask.png");
    CreateSolidPng(pngPath, 800, 800, Color.FromArgb(255, 255, 255, 255));
    DateTime t1 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    File.SetLastWriteTimeUtc(pngPath, t1);

    StaTestRunner.Run(() => {
      using var cache = new PreviewAssetCache();
      var model = new MaskRegionLayer {
        PngFilePath = pngPath,
        CachedImageWidth = 0,
        CachedImageHeight = 0
      };
      var layerVm = new LayerItemViewModel(
          model,
          () => 0.65,
          () => 24,
          () => 0.7,
          () => (1920, 1080),
          () => { });

      (_, _, BitmapSource? firstThumb, _, DateTime firstTime) =
          cache.ResolveLayerProxy(layerVm, p => p, verifyTimestamp: true);
      Assert.NotNull(firstThumb);
      Assert.Equal(t1, firstTime);
      Assert.True(firstThumb!.PixelWidth <= 512);
      Assert.True(firstThumb.PixelHeight <= 512);

      // Overwrite PNG with a newer timestamp and verify stale detection returns updated timestamp
      CreateSolidPng(pngPath, 640, 640, Color.FromArgb(255, 0, 0, 0));
      DateTime t2 = t1.AddMinutes(5);
      File.SetLastWriteTimeUtc(pngPath, t2);

      cache.InvalidateStaleProxies([layerVm], p => p);
      (_, _, BitmapSource? secondThumb, _, DateTime secondTime) =
          cache.ResolveLayerProxy(layerVm, p => p);
      Assert.NotNull(secondThumb);
      Assert.Equal(t2, secondTime);
      Assert.NotSame(firstThumb, secondThumb);

      // Verify cropped feather proxy succeeds in-place without throwing
      FeatheredProxyEntry feathered = cache.ResolveFeatheredMaskProxy(
          pngPath,
          t2,
          secondThumb!,
          640,
          640,
          featherSizePx: 16,
          featherStrength: 0.7);
      Assert.True(feathered.HasVisiblePixels);
      Assert.True(feathered.Bitmap.PixelWidth > 0);
    }, initializeWpfApplication: false);
  }

  [Fact]
  public void LivePreviewCanvas_Dispose_CleansUpSafely() {
    StaTestRunner.Run(() => {
      using var canvas = new LivePreviewCanvas();
      canvas.Width = 400;
      canvas.Height = 300;
      canvas.Measure(new System.Windows.Size(400, 300));
      canvas.Arrange(new Rect(0, 0, 400, 300));
      canvas.RefreshPreview();
      canvas.Dispose();
      Assert.False(canvas.HasLoadedBackgroundInMemory);
      Assert.False(canvas.IsDraggingLayer);
    }, initializeWpfApplication: false);
  }

  private static void CreateSolidPng(string path, int width, int height, Color color) {
    using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
    using (Graphics g = Graphics.FromImage(bmp)) {
      g.Clear(color);
    }
    bmp.Save(path, ImageFormat.Png);
  }
}
