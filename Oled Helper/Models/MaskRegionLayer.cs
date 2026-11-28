namespace OledHelper.Models;

/// <summary>
/// Defines an independent PNG mask region layer with exact physical pixel positioning,
/// authored reference monitor resolution for proportional cross-monitor scaling,
/// hierarchical dimming override, and outward GPU edge feathering parameters.
/// </summary>
public sealed class MaskRegionLayer
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Mask Layer";
    public string PngFilePath { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public bool IsLocked { get; set; }

    /// <summary>
    /// When true in Independent Layers Mode, this layer ignores cursor hover and never fades out.
    /// </summary>
    public bool IgnoreHover { get; set; }

    /// <summary>
    /// Horizontal pixel offset in the layer's authored reference monitor coordinate space.
    /// </summary>
    public int OffsetX { get; set; }

    /// <summary>
    /// Vertical pixel offset in the layer's authored reference monitor coordinate space.
    /// </summary>
    public int OffsetY { get; set; }

    /// <summary>
    /// Physical width of the monitor on which this layer's coordinates/PNG were authored (0 = use active monitor).
    /// Enables lossless proportional scaling across 4K, 1440p, and 1080p monitors.
    /// </summary>
    public int ReferenceMonitorWidth { get; set; }

    /// <summary>
    /// Physical height of the monitor on which this layer's coordinates/PNG were authored (0 = use active monitor).
    /// </summary>
    public int ReferenceMonitorHeight { get; set; }

    /// <summary>
    /// Cached native PNG pixel width so Baked Runtime View can display dimensions without keeping bitmaps in RAM.
    /// </summary>
    public int CachedImageWidth { get; set; }

    /// <summary>
    /// Cached native PNG pixel height so Baked Runtime View can display dimensions without keeping bitmaps in RAM.
    /// </summary>
    public int CachedImageHeight { get; set; }

    public MaskChannelMode ChannelMode { get; set; } = MaskChannelMode.AlphaChannel;

    /// <summary>
    /// When true, <see cref="DimmingStrength"/> strictly overrides <see cref="DimmingProfile.GlobalDimmingStrength"/>.
    /// </summary>
    public bool OverrideDimming { get; set; }
    public double DimmingStrength { get; set; } = 0.65;

    /// <summary>
    /// When true, <see cref="FeatherSizePx"/> strictly overrides <see cref="DimmingProfile.GlobalFeatherSizePx"/>.
    /// </summary>
    public bool OverrideFeatherSize { get; set; }

    /// <summary>
    /// When true, <see cref="FeatherStrength"/> strictly overrides <see cref="DimmingProfile.GlobalFeatherStrength"/>.
    /// </summary>
    public bool OverrideFeatherStrength { get; set; }

    /// <summary>
    /// Legacy migration-only compatibility property so older profile.json files with "OverrideFeather": true
    /// enable both <see cref="OverrideFeatherSize"/> and <see cref="OverrideFeatherStrength"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? OverrideFeather
    {
        get => null;
        set
        {
            if (value == true)
            {
                OverrideFeatherSize = true;
                OverrideFeatherStrength = true;
            }
        }
    }

    public int FeatherSizePx { get; set; } = 36;
    public double FeatherStrength { get; set; } = 0.60;

    public (float ScaleX, float ScaleY, float UniformScale) ComputeScaleForMonitor(int targetMonitorWidth, int targetMonitorHeight)
    {
        int targetW = Math.Max(1, targetMonitorWidth);
        int targetH = Math.Max(1, targetMonitorHeight);
        int refW = ReferenceMonitorWidth > 0 ? ReferenceMonitorWidth : targetW;
        int refH = ReferenceMonitorHeight > 0 ? ReferenceMonitorHeight : targetH;

        float sx = targetW / (float)refW;
        float sy = targetH / (float)refH;
        float su = MathF.Min(sx, sy);
        return (sx, sy, su);
    }

    public double ResolveEffectiveDimming(double globalDimming) =>
        Math.Clamp(OverrideDimming ? DimmingStrength : globalDimming, 0.0, 1.0);

    public int ResolveEffectiveFeatherSize(int globalFeatherSizePx) =>
        Math.Clamp(OverrideFeatherSize ? FeatherSizePx : globalFeatherSizePx, 0, 300);

    public double ResolveEffectiveFeatherStrength(double globalFeatherStrength) =>
        Math.Clamp(OverrideFeatherStrength ? FeatherStrength : globalFeatherStrength, 0.0, 1.0);

    public MaskRegionLayer Clone() => new()
    {
        Id = Id,
        Name = Name,
        PngFilePath = PngFilePath,
        IsEnabled = IsEnabled,
        IsLocked = IsLocked,
        IgnoreHover = IgnoreHover,
        OffsetX = OffsetX,
        OffsetY = OffsetY,
        ReferenceMonitorWidth = ReferenceMonitorWidth,
        ReferenceMonitorHeight = ReferenceMonitorHeight,
        CachedImageWidth = CachedImageWidth,
        CachedImageHeight = CachedImageHeight,
        ChannelMode = MaskChannelMode.AlphaChannel,
        OverrideDimming = OverrideDimming,
        DimmingStrength = DimmingStrength,
        OverrideFeatherSize = OverrideFeatherSize,
        OverrideFeatherStrength = OverrideFeatherStrength,
        FeatherSizePx = FeatherSizePx,
        FeatherStrength = FeatherStrength
    };
}
