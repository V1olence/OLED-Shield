using System.Numerics;
using System.Runtime.InteropServices;
using OledShield.Models;
using Vortice.Direct2D1;
using BorderMode = Vortice.Direct2D1.BorderMode;
using CompositeMode = Vortice.Direct2D1.CompositeMode;
using InterpolationMode = Vortice.Direct2D1.InterpolationMode;

namespace OledShield.Rendering;

/// <summary>
/// Reusable per-layer Direct2D effect chain and outward edge-feathering graph builder.
/// </summary>
internal sealed class LayerEffectChain : IDisposable {
  private readonly ID2D1DeviceContext _context;

  public ID2D1Effect? Normalize;
  public ID2D1Effect? Translate;
  public ID2D1Effect? CoreStencil;
  public ID2D1Effect? Dilate;
  public ID2D1Effect? Blur;
  public ID2D1Effect? Curve;
  public ID2D1Effect? ValueComposite;
  public ID2D1Effect? EraseComposite;
  public ID2D1Effect? DimScale;

  public LayerEffectChain(ID2D1DeviceContext context) {
    _context = context;
  }

  public ID2D1Effect Ensure(ref ID2D1Effect? slot, Guid effectGuid) =>
      slot ??= new ID2D1Effect(_context.CreateEffect(effectGuid));

  public void ClearBitmapBinding() {
    Normalize?.SetInput(0, null, true);
  }

  public void Dispose() {
    ClearSingleInput(ref DimScale);
    ClearDualInput(ref EraseComposite);
    ClearDualInput(ref ValueComposite);
    ClearSingleInput(ref Curve);
    ClearSingleInput(ref Blur);
    ClearSingleInput(ref Dilate);
    ClearSingleInput(ref CoreStencil);
    ClearSingleInput(ref Translate);
    ClearSingleInput(ref Normalize);
  }

  private static void ClearSingleInput(ref ID2D1Effect? effect) {
    if (effect is null) {
      return;
    }
    try { effect.SetInput(0, null, true); } catch { /* Best effort */ }
    effect.Dispose();
    effect = null;
  }

  private static void ClearDualInput(ref ID2D1Effect? effect) {
    if (effect is null) {
      return;
    }
    try {
      effect.SetInput(0, null, true);
      effect.SetInput(1, null, true);
    } catch {
      // Best effort
    }
    effect.Dispose();
    effect = null;
  }
}

internal static class D2DLayerEffectRenderer {
  [StructLayout(LayoutKind.Sequential)]
  private struct D2DMatrix5x4 {
    public float M11, M12, M13, M14;
    public float M21, M22, M23, M24;
    public float M31, M32, M33, M34;
    public float M41, M42, M43, M44;
    public float M51, M52, M53, M54;
  }

  public static void DrawLayer(
      ID2D1DeviceContext d2dContext,
      LayerEffectChain chain,
      ID2D1Bitmap1 sourceBitmap,
      float scaleX,
      float scaleY,
      float scaledOffsetX,
      float scaledOffsetY,
      MaskChannelMode channelMode,
      float effectiveDimming,
      int featherSizePx,
      float featherStrength,
      bool overwriteLowerLayers) {
    bool useFeather = featherSizePx > 0 && featherStrength > 0.005f;
    bool isScaled = MathF.Abs(scaleX - 1f) > 0.001f || MathF.Abs(scaleY - 1f) > 0.001f;
    float clampedDimming = Math.Clamp(effectiveDimming, 0f, 1f);

    D2DMatrix5x4 normMatrix = BuildPureBlackAlphaMatrix(channelMode, gain: 1f);

    ID2D1Effect normalizeEffect = chain.Ensure(ref chain.Normalize, EffectGuids.ColorMatrix);
    normalizeEffect.SetInput(0, sourceBitmap, true);
    GpuMaskChannelDetector.SetEffectProp(normalizeEffect, (uint)ColorMatrixProperties.ColorMatrix, normMatrix);
    GpuMaskChannelDetector.SetEffectProp(normalizeEffect, (uint)ColorMatrixProperties.AlphaMode, (uint)ColorMatrixAlphaMode.Premultiplied);
    GpuMaskChannelDetector.SetEffectProp(normalizeEffect, (uint)ColorMatrixProperties.ClampOutput, 1);

    Matrix3x2 layerTransform = Matrix3x2.CreateScale(scaleX, scaleY) * Matrix3x2.CreateTranslation(scaledOffsetX, scaledOffsetY);
    AffineTransform2DInterpolationMode transformInterp = isScaled
        ? AffineTransform2DInterpolationMode.HighQualityCubic
        : AffineTransform2DInterpolationMode.Linear;

    ID2D1Effect translateEffect = chain.Ensure(ref chain.Translate, EffectGuids.AffineTransform2D);
    translateEffect.SetInputEffect(0, normalizeEffect);
    GpuMaskChannelDetector.SetEffectProp(translateEffect, (uint)AffineTransform2DProperties.TransformMatrix, layerTransform);
    GpuMaskChannelDetector.SetEffectProp(translateEffect, (uint)AffineTransform2DProperties.BorderMode, (uint)BorderMode.Soft);
    GpuMaskChannelDetector.SetEffectProp(translateEffect, (uint)AffineTransform2DProperties.InterpolationMode, (uint)transformInterp);

    ID2D1Effect? coreStencilEffect = null;
    if (overwriteLowerLayers) {
      coreStencilEffect = chain.Ensure(ref chain.CoreStencil, EffectGuids.LinearTransfer);
      coreStencilEffect.SetInputEffect(0, translateEffect);
      GpuMaskChannelDetector.SetEffectProp(coreStencilEffect, (uint)LinearTransferProperties.RedDisable, 1);
      GpuMaskChannelDetector.SetEffectProp(coreStencilEffect, (uint)LinearTransferProperties.GreenDisable, 1);
      GpuMaskChannelDetector.SetEffectProp(coreStencilEffect, (uint)LinearTransferProperties.BlueDisable, 1);
      GpuMaskChannelDetector.SetEffectProp(coreStencilEffect, (uint)LinearTransferProperties.AlphaYIntercept, 0f);
      GpuMaskChannelDetector.SetEffectProp(coreStencilEffect, (uint)LinearTransferProperties.AlphaSlope, 20f);
      GpuMaskChannelDetector.SetEffectProp(coreStencilEffect, (uint)LinearTransferProperties.ClampOutput, 1);
    }

    ID2D1Effect unscaledLayerValueNode = translateEffect;
    ID2D1Effect? eraseMaskNode = coreStencilEffect;

    if (useFeather) {
      int dilateRadius = Math.Clamp((int)MathF.Round(featherSizePx * (0.12f + 0.30f * featherStrength)), 1, 48);
      uint kernelDim = (uint)((dilateRadius * 2) + 1);

      ID2D1Effect dilateEffect = chain.Ensure(ref chain.Dilate, EffectGuids.Morphology);
      dilateEffect.SetInputEffect(0, translateEffect);
      GpuMaskChannelDetector.SetEffectProp(dilateEffect, (uint)MorphologyProperties.Mode, (uint)MorphologyMode.Dilate);
      GpuMaskChannelDetector.SetEffectProp(dilateEffect, (uint)MorphologyProperties.Width, kernelDim);
      GpuMaskChannelDetector.SetEffectProp(dilateEffect, (uint)MorphologyProperties.Height, kernelDim);

      float sigma = MathF.Max(0.6f, featherSizePx / 2.5f);
      ID2D1Effect blurEffect = chain.Ensure(ref chain.Blur, EffectGuids.GaussianBlur);
      blurEffect.SetInputEffect(0, dilateEffect);
      GpuMaskChannelDetector.SetEffectProp(blurEffect, (uint)GaussianBlurProperties.StandardDeviation, sigma);
      GpuMaskChannelDetector.SetEffectProp(blurEffect, (uint)GaussianBlurProperties.BorderMode, (uint)BorderMode.Soft);
      GpuMaskChannelDetector.SetEffectProp(blurEffect, (uint)GaussianBlurProperties.Optimization, (uint)GaussianBlurOptimization.Balanced);

      float alphaAmplitude = 0.20f + (1.40f * featherStrength);
      float alphaExponent = Math.Clamp(1.85f - (1.30f * featherStrength), 0.35f, 2.20f);

      ID2D1Effect curveEffect = chain.Ensure(ref chain.Curve, EffectGuids.GammaTransfer);
      curveEffect.SetInputEffect(0, blurEffect);
      GpuMaskChannelDetector.SetEffectProp(curveEffect, (uint)GammaTransferProperties.RedDisable, 1);
      GpuMaskChannelDetector.SetEffectProp(curveEffect, (uint)GammaTransferProperties.GreenDisable, 1);
      GpuMaskChannelDetector.SetEffectProp(curveEffect, (uint)GammaTransferProperties.BlueDisable, 1);
      GpuMaskChannelDetector.SetEffectProp(curveEffect, (uint)GammaTransferProperties.AlphaAmplitude, alphaAmplitude);
      GpuMaskChannelDetector.SetEffectProp(curveEffect, (uint)GammaTransferProperties.AlphaExponent, alphaExponent);
      GpuMaskChannelDetector.SetEffectProp(curveEffect, (uint)GammaTransferProperties.AlphaOffset, 0f);
      GpuMaskChannelDetector.SetEffectProp(curveEffect, (uint)GammaTransferProperties.ClampOutput, 1);

      ID2D1Effect valueCompositeEffect = chain.Ensure(ref chain.ValueComposite, EffectGuids.Composite);
      valueCompositeEffect.SetInputEffect(0, curveEffect);
      valueCompositeEffect.SetInputEffect(1, translateEffect);
      GpuMaskChannelDetector.SetEffectProp(valueCompositeEffect, (uint)CompositeProperties.Mode, (uint)CompositeMode.SourceOver);
      unscaledLayerValueNode = valueCompositeEffect;

      if (overwriteLowerLayers && coreStencilEffect is not null) {
        ID2D1Effect eraseCompositeEffect = chain.Ensure(ref chain.EraseComposite, EffectGuids.Composite);
        eraseCompositeEffect.SetInputEffect(0, curveEffect);
        eraseCompositeEffect.SetInputEffect(1, coreStencilEffect);
        GpuMaskChannelDetector.SetEffectProp(eraseCompositeEffect, (uint)CompositeProperties.Mode, (uint)CompositeMode.SourceOver);
        eraseMaskNode = eraseCompositeEffect;
      }
    }

    if (overwriteLowerLayers && eraseMaskNode is not null) {
      using ID2D1Image eraseImage = eraseMaskNode.Output;
      d2dContext.DrawImage(eraseImage, null, null, InterpolationMode.Linear, CompositeMode.DestinationOut);
    }

    if (clampedDimming > 0.0001f) {
      D2DMatrix5x4 dimMatrix = default;
      dimMatrix.M44 = clampedDimming;

      ID2D1Effect dimScaleEffect = chain.Ensure(ref chain.DimScale, EffectGuids.ColorMatrix);
      dimScaleEffect.SetInputEffect(0, unscaledLayerValueNode);
      GpuMaskChannelDetector.SetEffectProp(dimScaleEffect, (uint)ColorMatrixProperties.ColorMatrix, dimMatrix);
      GpuMaskChannelDetector.SetEffectProp(dimScaleEffect, (uint)ColorMatrixProperties.AlphaMode, (uint)ColorMatrixAlphaMode.Premultiplied);
      GpuMaskChannelDetector.SetEffectProp(dimScaleEffect, (uint)ColorMatrixProperties.ClampOutput, 1);

      using ID2D1Image dimmedImage = dimScaleEffect.Output;
      CompositeMode writeMode = overwriteLowerLayers ? CompositeMode.Plus : CompositeMode.SourceOver;
      d2dContext.DrawImage(dimmedImage, null, null, InterpolationMode.Linear, writeMode);
    }
  }

  private static D2DMatrix5x4 BuildPureBlackAlphaMatrix(MaskChannelMode mode, float gain) {
    float g = Math.Clamp(gain, 0f, 1f);
    D2DMatrix5x4 m = default;

    switch (mode) {
      case MaskChannelMode.LuminanceWhiteDims:
        m.M14 = 0.2126f * g;
        m.M24 = 0.7152f * g;
        m.M34 = 0.0722f * g;
        break;

      case MaskChannelMode.LuminanceBlackDims:
        m.M14 = -0.2126f * g;
        m.M24 = -0.7152f * g;
        m.M34 = -0.0722f * g;
        m.M44 = 1.0f * g;
        break;

      default:
        m.M44 = g;
        break;
    }

    return m;
  }
}
