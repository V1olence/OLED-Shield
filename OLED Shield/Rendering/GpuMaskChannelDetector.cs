using OledShield.Models;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using AlphaMode = Vortice.DCommon.AlphaMode;

namespace OledShield.Rendering;

/// <summary>
/// GPU-accelerated mask channel auto-detector using Direct2D Histogram &amp; LuminanceToAlpha effects.
/// </summary>
internal static class GpuMaskChannelDetector {
  public static unsafe MaskChannelMode DetectAutoChannelMode(
      ID2D1DeviceContext? d2dContext,
      ID2D1Bitmap1 gpuBitmap,
      bool headerSupportsAlpha) {
    if (d2dContext is null) {
      return headerSupportsAlpha ? MaskChannelMode.AlphaChannel : MaskChannelMode.LuminanceWhiteDims;
    }

    const int bins = 16;
    ID2D1Image? prevTarget = d2dContext.Target;
    try {
      using ID2D1Bitmap1 scratch1x1 = d2dContext.CreateBitmap(
          new SizeI(1, 1),
          nint.Zero,
          0,
          new BitmapProperties1(
              new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
              96f,
              96f,
              BitmapOptions.Target));

      float* alphaHist = stackalloc float[bins];
      using (ID2D1Effect histAlpha = new(d2dContext.CreateEffect(EffectGuids.Histogram))) {
        histAlpha.SetInput(0, gpuBitmap, true);
        SetEffectProp(histAlpha, (uint)HistogramProperties.NumBins, (uint)bins);
        SetEffectProp(histAlpha, (uint)HistogramProperties.ChannelSelect, (uint)ChannelSelector.A);

        d2dContext.Target = scratch1x1;
        d2dContext.BeginDraw();
        using (ID2D1Image histOut = histAlpha.Output) {
          d2dContext.DrawImage(histOut);
        }
        d2dContext.EndDraw().CheckError();

        histAlpha.GetValue((uint)HistogramProperties.HistogramOutput, PropertyType.Blob, alphaHist, (uint)(bins * sizeof(float)));
      }

      float opaqueFraction = alphaHist[bins - 1];
      float totalWeight = 0f;
      for (int i = 0; i < bins; i++) {
        totalWeight += alphaHist[i];
      }

      if (totalWeight > 0.001f && (opaqueFraction / totalWeight) < 0.999f) {
        return MaskChannelMode.AlphaChannel;
      }

      float* lumHist = stackalloc float[bins];
      using (ID2D1Effect lumEffect = new(d2dContext.CreateEffect(EffectGuids.LuminanceToAlpha)))
      using (ID2D1Effect histLum = new(d2dContext.CreateEffect(EffectGuids.Histogram))) {
        lumEffect.SetInput(0, gpuBitmap, true);
        histLum.SetInputEffect(0, lumEffect);
        SetEffectProp(histLum, (uint)HistogramProperties.NumBins, (uint)bins);
        SetEffectProp(histLum, (uint)HistogramProperties.ChannelSelect, (uint)ChannelSelector.A);

        d2dContext.Target = scratch1x1;
        d2dContext.BeginDraw();
        using (ID2D1Image histOut = histLum.Output) {
          d2dContext.DrawImage(histOut);
        }
        d2dContext.EndDraw().CheckError();

        histLum.GetValue((uint)HistogramProperties.HistogramOutput, PropertyType.Blob, lumHist, (uint)(bins * sizeof(float)));
      }

      int minNonEmptyBin = -1;
      int maxNonEmptyBin = -1;
      float weightedSum = 0f;
      float lumTotal = 0f;
      for (int i = 0; i < bins; i++) {
        float binVal = lumHist[i];
        if (binVal > 0.002f) {
          if (minNonEmptyBin < 0) {
            minNonEmptyBin = i;
          }
          maxNonEmptyBin = i;
        }
        float binCenter = (i + 0.5f) / bins;
        weightedSum += binVal * binCenter;
        lumTotal += binVal;
      }

      bool hasLuminanceContrast = minNonEmptyBin >= 0 && (maxNonEmptyBin - minNonEmptyBin) >= 2;
      if (!hasLuminanceContrast) {
        return MaskChannelMode.AlphaChannel;
      }

      if (lumTotal > 0.001f) {
        float meanLuminance = weightedSum / lumTotal;
        return meanLuminance > 0.5f
            ? MaskChannelMode.LuminanceBlackDims
            : MaskChannelMode.LuminanceWhiteDims;
      }

      return headerSupportsAlpha ? MaskChannelMode.AlphaChannel : MaskChannelMode.LuminanceWhiteDims;
    } catch {
      return headerSupportsAlpha ? MaskChannelMode.AlphaChannel : MaskChannelMode.LuminanceWhiteDims;
    } finally {
      d2dContext.Target = prevTarget;
      prevTarget?.Dispose();
    }
  }

  public static unsafe void SetEffectProp<T>(ID2D1Effect effect, uint propIndex, T value) where T : unmanaged {
    effect.SetValue(propIndex, PropertyType.Unknown, &value, (uint)sizeof(T));
  }
}
