using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace OledShield.Infrastructure;

public enum GeometricShapeKind {
  Rectangle,
  RoundedRectangle,
  Ellipse,
  Triangle
}

/// <summary>
/// Generates anti-aliased 32-bit ARGB PNG mask assets for built-in geometric shapes
/// stored in a profile's <c>Masks\</c> folder.
/// </summary>
public static class GeometricShapeGenerator {
  public readonly record struct ShapeSpec(
      string FileName,
      string DefaultLayerName,
      int Width,
      int Height);

  public static ShapeSpec GetSpec(GeometricShapeKind kind) => kind switch {
    GeometricShapeKind.Rectangle => new("shape_rectangle.png", "Rectangle", 320, 180),
    GeometricShapeKind.RoundedRectangle => new("shape_rounded.png", "Rounded Rect", 320, 180),
    GeometricShapeKind.Ellipse => new("shape_ellipse.png", "Ellipse", 220, 220),
    GeometricShapeKind.Triangle => new("shape_triangle.png", "Triangle", 240, 208),
    _ => new("shape_rectangle.png", "Rectangle", 320, 180)
  };

  /// <summary>
  /// Ensures the base PNG for <paramref name="kind"/> exists in <paramref name="masksDirectory"/>
  /// and returns its relative path (<c>Masks\...</c>). Never overwrites an existing file.
  /// </summary>
  public static string EnsureShapeMaskFile(string masksDirectory, GeometricShapeKind kind, out int width, out int height) {
    Directory.CreateDirectory(masksDirectory);
    ShapeSpec spec = GetSpec(kind);
    width = spec.Width;
    height = spec.Height;

    string fullPath = Path.Combine(masksDirectory, spec.FileName);
    if (!File.Exists(fullPath)) {
      RenderShapePng(fullPath, kind, spec.Width, spec.Height);
    }

    return Path.Combine("Masks", spec.FileName);
  }

  private static void RenderShapePng(string outputPath, GeometricShapeKind kind, int width, int height) {
    using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
    using Graphics g = Graphics.FromImage(bmp);
    g.Clear(Color.Transparent);
    g.SmoothingMode = SmoothingMode.AntiAlias;
    g.PixelOffsetMode = PixelOffsetMode.HighQuality;

    using var brush = new SolidBrush(Color.White);
    switch (kind) {
      case GeometricShapeKind.Rectangle:
        g.FillRectangle(brush, 0, 0, width, height);
        break;

      case GeometricShapeKind.RoundedRectangle: {
          float radius = MathF.Min(28f, MathF.Min(width, height) * 0.25f);
          using GraphicsPath path = CreateRoundedRectPath(0.5f, 0.5f, width - 1f, height - 1f, radius);
          g.FillPath(brush, path);
          break;
        }

      case GeometricShapeKind.Ellipse:
        g.FillEllipse(brush, 0.5f, 0.5f, width - 1f, height - 1f);
        break;

      case GeometricShapeKind.Triangle: {
          var pts = new PointF[] {
            new(width * 0.5f, 0.5f),
            new(width - 0.5f, height - 0.5f),
            new(0.5f, height - 0.5f)
          };
          g.FillPolygon(brush, pts);
          break;
        }
    }

    bmp.Save(outputPath, ImageFormat.Png);
  }

  private static GraphicsPath CreateRoundedRectPath(float x, float y, float w, float h, float r) {
    float d = r * 2f;
    var path = new GraphicsPath();
    path.AddArc(x, y, d, d, 180, 90);
    path.AddArc(x + w - d, y, d, d, 270, 90);
    path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
    path.AddArc(x, y + h - d, d, d, 90, 90);
    path.CloseFigure();
    return path;
  }
}
