using System.Drawing;
using System.IO;
using OledShield.Infrastructure;
using OledShield.Models;
using OledShield.Rendering;
using OledShield.UI;
using Xunit;

namespace OledShield.Tests;

public sealed class GeometricShapeAndResizeTests : IDisposable {
  private readonly string _tempDir = Path.Combine(
      Path.GetTempPath(),
      "OledShieldShapeTests_" + Guid.NewGuid().ToString("N"));

  public void Dispose() {
    if (Directory.Exists(_tempDir)) {
      Directory.Delete(_tempDir, recursive: true);
    }
  }

  [Theory]
  [InlineData(GeometricShapeKind.Rectangle, 320, 180)]
  [InlineData(GeometricShapeKind.RoundedRectangle, 320, 180)]
  [InlineData(GeometricShapeKind.Ellipse, 220, 220)]
  [InlineData(GeometricShapeKind.Triangle, 240, 208)]
  public void EnsureShapeMaskFile_GeneratesValidPngAndNeverOverwrites(
      GeometricShapeKind kind,
      int expectedW,
      int expectedH) {
    string masksDir = Path.Combine(_tempDir, "Masks");
    string relPath = GeometricShapeGenerator.EnsureShapeMaskFile(masksDir, kind, out int w, out int h);

    Assert.Equal(expectedW, w);
    Assert.Equal(expectedH, h);
    Assert.StartsWith("Masks" + Path.DirectorySeparatorChar, relPath);

    string fullPath = Path.Combine(_tempDir, relPath);
    Assert.True(File.Exists(fullPath));

    using (var bmp = new Bitmap(fullPath)) {
      Assert.Equal(expectedW, bmp.Width);
      Assert.Equal(expectedH, bmp.Height);
      Color center = bmp.GetPixel(expectedW / 2, expectedH / 2);
      Assert.True(center.A > 200, "Center of geometric shape mask should be opaque.");
    }

    DateTime firstWrite = File.GetLastWriteTimeUtc(fullPath);
    GeometricShapeGenerator.EnsureShapeMaskFile(masksDir, kind, out _, out _);
    Assert.Equal(firstWrite, File.GetLastWriteTimeUtc(fullPath));
  }

  [Fact]
  public void MaskRegionLayer_ScaleProperties_CloneAndClampSafely() {
    var layer = new MaskRegionLayer {
      Name = "Shape",
      ScaleX = 1.75,
      ScaleY = 0.5,
      IsGeometricShape = true
    };

    MaskRegionLayer clone = layer.Clone();
    Assert.Equal(1.75, clone.ScaleX);
    Assert.Equal(0.5, clone.ScaleY);
    Assert.True(clone.IsGeometricShape);
    Assert.Equal(1.75f, clone.EffectiveScaleX, 3);
    Assert.Equal(0.5f, clone.EffectiveScaleY, 3);

    var legacyZeroScale = new MaskRegionLayer { ScaleX = 0, ScaleY = -2 };
    Assert.Equal(1.0f, legacyZeroScale.EffectiveScaleX);
    Assert.Equal(1.0f, legacyZeroScale.EffectiveScaleY);
  }

  [Fact]
  public void LayerBoundsCalculator_ScalesDimensionsWithoutShiftingOrigin() {
    var profile = new DimmingProfile {
      GlobalDimmingStrength = 0.65,
      GlobalFeatherSizePx = 0,
      GlobalFeatherStrength = 0
    };
    var layer = new MaskRegionLayer {
      PngFilePath = @"Masks\shape_rectangle.png",
      IsEnabled = true,
      OffsetX = 100,
      OffsetY = 200,
      ReferenceMonitorWidth = 1920,
      ReferenceMonitorHeight = 1080,
      ScaleX = 2.0,
      ScaleY = 1.5,
      IsGeometricShape = true
    };

    LayerBoundsCalculator.ScaledLayerMetrics metrics = LayerBoundsCalculator.ComputeMetrics(
        layer, profile, monitorWidth: 1920, monitorHeight: 1080, imageWidth: 320, imageHeight: 180);

    Assert.Equal(100f, metrics.ScaledOffsetX, 2);
    Assert.Equal(200f, metrics.ScaledOffsetY, 2);
    Assert.Equal(640f, metrics.ScaledWidth, 2);
    Assert.Equal(270f, metrics.ScaledHeight, 2);
  }

  [Fact]
  public void LayerItemViewModel_SetBoundsFromResize_UpdatesPositionAndScale() {
    var model = new MaskRegionLayer {
      Name = "Rect",
      CachedImageWidth = 320,
      CachedImageHeight = 180,
      ReferenceMonitorWidth = 1920,
      ReferenceMonitorHeight = 1080,
      OffsetX = 100,
      OffsetY = 100,
      ScaleX = 1.0,
      ScaleY = 1.0,
      IsGeometricShape = true
    };

    var vm = new LayerItemViewModel(
        model,
        () => 0.65,
        () => 36,
        () => 0.60,
        () => (1920, 1080),
        () => { });

    bool changed = vm.SetBoundsFromResize(150, 200, 640, 270, notifyModified: false);

    Assert.True(changed);
    Assert.Equal(150, vm.OffsetX);
    Assert.Equal(200, vm.OffsetY);
    Assert.Equal(640, vm.ScaledImageWidth);
    Assert.Equal(270, vm.ScaledImageHeight);
    Assert.Equal(2.0f, vm.EffectiveScaleX, 2);
    Assert.Equal(1.5f, vm.EffectiveScaleY, 2);
  }
}
