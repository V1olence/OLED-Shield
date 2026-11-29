namespace OledShield.Models;

/// <summary>
/// Controls how source image channels are converted into pure-black dimming alpha values.
/// </summary>
public enum MaskChannelMode
{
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

/// <summary>
/// Controls how a loaded mask bitmap is mapped onto the target monitor's physical pixel bounds.
/// </summary>
public enum MaskScaleMode
{
    /// <summary>
    /// Stretches the mask to fill the monitor's exact physical pixel dimensions.
    /// </summary>
    Stretch = 0,

    /// <summary>
    /// Scales uniformly to fit inside the monitor while preserving aspect ratio (unmapped bars remain 0.0 alpha).
    /// </summary>
    FitUniform = 1,

    /// <summary>
    /// Maps 1:1 physical pixels centered on the target monitor without scaling.
    /// </summary>
    CenterUnscaled = 2
}
