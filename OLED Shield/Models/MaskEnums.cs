namespace OledShield.Models;

/// <summary>
/// Controls how source image channels are converted into pure-black dimming alpha values.
/// </summary>
public enum MaskChannelMode {
  /// <summary>
  /// Uses the PNG alpha channel if transparency is present; otherwise interprets Rec.709 luminance (white = dim, black = untouched).
  /// </summary>
  Auto = 0,

  /// <summary>
  /// Strictly uses the image's alpha channel (A = 0 untouched, A = 255 maximum dim).
  /// </summary>
  AlphaChannel = 1,

  /// <summary>
  /// Interprets grayscale/RGB luminance where white (#FFFFFF) = 100% dim and black (#000000) = untouched.
  /// </summary>
  LuminanceWhiteDims = 2,

  /// <summary>
  /// Interprets grayscale/RGB luminance where black (#000000) = 100% dim and white (#FFFFFF) = untouched.
  /// </summary>
  LuminanceBlackDims = 3
}
