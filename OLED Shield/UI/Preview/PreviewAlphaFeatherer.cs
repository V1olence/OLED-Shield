namespace OledShield.UI.Preview;

/// <summary>
/// CPU alpha-contour feathering primitives (separable dilation + 3-pass box-blur approximation
/// of Gaussian blur) mirroring <c>D2DLayerEffectRenderer.DrawLayer</c> for the WPF Live Preview.
/// </summary>
internal static class PreviewAlphaFeatherer {
  public static void ApplySeparableDilate(float[] src, float[] tmp, float[] dst, int w, int h, int radius) {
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
          if (v > maxVal) {
            maxVal = v;
          }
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
          if (v > maxVal) {
            maxVal = v;
          }
        }
        dst[dstRow + x] = maxVal;
      }
    }
  }

  public static float[] ApplyGaussianApproxBlur(float[] src, float[] tmp, float[] nextBuf, int w, int h, double sigma) {
    double wIdeal = Math.Sqrt((12.0 * sigma * sigma / 3.0) + 1.0);
    int wl = (int)Math.Floor(wIdeal);
    if ((wl & 1) == 0) {
      wl--;
    }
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
        if (removeIdx >= 0) {
          sum -= src[row + removeIdx];
        }
        if (addIdx < w) {
          sum += src[row + addIdx];
        }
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
        if (removeIdx >= 0) {
          sum -= src[(removeIdx * w) + x];
        }
        if (addIdx < h) {
          sum += src[(addIdx * w) + x];
        }
      }
    }
  }
}
