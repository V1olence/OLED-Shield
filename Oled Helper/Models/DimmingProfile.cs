using System.IO;
using System.Text.Json.Serialization;

namespace OledShield.Models;

/// <summary>
/// Represents an isolated dimming profile persisted to %LocalAppData%\OLED Shield\{Name}\profile.json,
/// alongside its flattened GPU overlay image (baked_overlay.png) and Masks\ directory.
/// Contains ZERO Application Settings (monitor, global hotkey, startup/close tray preferences).
/// </summary>
public sealed class DimmingProfile
{
    public string Name { get; set; } = "Default";

    /// <summary>
    /// Physical width in pixels at which <c>baked_overlay.png</c> was last rendered (0 = not baked on disk).
    /// </summary>
    public int BakedWidth { get; set; }

    /// <summary>
    /// Physical height in pixels at which <c>baked_overlay.png</c> was last rendered (0 = not baked on disk).
    /// </summary>
    public int BakedHeight { get; set; }

    /// <summary>
    /// Monitor-local X offset of the cropped non-empty <c>baked_overlay.png</c> region.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int BakedRegionX { get; set; }

    /// <summary>
    /// Monitor-local Y offset of the cropped non-empty <c>baked_overlay.png</c> region.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int BakedRegionY { get; set; }

    /// <summary>
    /// Width in pixels of the cropped non-empty <c>baked_overlay.png</c> region (0 = legacy full-monitor bake).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int BakedRegionWidth { get; set; }

    /// <summary>
    /// Height in pixels of the cropped non-empty <c>baked_overlay.png</c> region (0 = legacy full-monitor bake).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int BakedRegionHeight { get; set; }

    /// <summary>
    /// Global baseline dimming intensity in [0.0, 1.0] inherited by layers without <see cref="MaskRegionLayer.OverrideDimming"/>.
    /// </summary>
    public double GlobalDimmingStrength { get; set; } = 0.65;

    /// <summary>
    /// Global baseline outward feather spread in physical pixels [0, 200] inherited by layers without <see cref="MaskRegionLayer.OverrideFeather"/>.
    /// </summary>
    public int GlobalFeatherSizePx { get; set; } = 36;

    /// <summary>
    /// Global baseline outward gradient falloff strength in [0.0, 1.0] inherited by layers without <see cref="MaskRegionLayer.OverrideFeatherStrength"/>.
    /// </summary>
    public double GlobalFeatherStrength { get; set; } = 0.60;

    /// <summary>
    /// When true, layers are NOT flattened into baked_overlay.png; each enabled layer is rendered into its own
    /// DirectComposition visual with hardware GPU opacity animation on cursor hover (VRR/OLED flicker-free).
    /// Disabled by default.
    /// </summary>
    public bool UseIndependentLayers { get; set; }

    /// <summary>
    /// Delay in milliseconds before a hovered layer begins fading out [0, 5000].
    /// </summary>
    public int HoverFadeOutDelayMs { get; set; } = 150;

    /// <summary>
    /// Delay in milliseconds after the cursor leaves before the layer begins fading back in [0, 5000].
    /// </summary>
    public int HoverFadeInDelayMs { get; set; } = 150;

    /// <summary>
    /// When true (default), <see cref="HoverFadeOutDelayMs"/> and <see cref="HoverFadeInDelayMs"/> stay linked.
    /// </summary>
    public bool LinkHoverDelays { get; set; } = true;

    /// <summary>
    /// Duration in milliseconds for a full smooth fade between dimmed and fully transparent [50, 3000].
    /// </summary>
    public int HoverFadeDurationMs { get; set; } = 250;

    /// <summary>
    /// Optional path to a custom reference image (e.g., in-game HUD screenshot) displayed behind layers
    /// inside the Live Layer Preview window for this profile.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviewBackgroundImagePath { get; set; }

    /// <summary>
    /// Ordered list of independent PNG mask layers composited and baked onto the overlay surface.
    /// </summary>
    public List<MaskRegionLayer> Layers { get; set; } = [];

    // --- Legacy migration-only compatibility fields (cleared to null before writing profile.json) ---
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? Id { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetMonitorDeviceName { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MaskFilePath { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? MasterDimmingStrength { get; set; }

    // --- Optional Phase 4 Extension Metadata ---
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HotkeyBinding? ProfileHotkey { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BoundProcessName { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BoundWindowTitlePattern { get; set; }

    public void SanitizeForProfileSave()
    {
        if (MasterDimmingStrength is { } legacyStrength)
        {
            GlobalDimmingStrength = Math.Clamp(legacyStrength, 0.0, 1.0);
            MasterDimmingStrength = null;
        }

        if (!string.IsNullOrWhiteSpace(MaskFilePath))
        {
            if (Layers.Count == 0)
            {
                Layers.Add(new MaskRegionLayer
                {
                    Id = Guid.NewGuid(),
                    Name = Path.GetFileNameWithoutExtension(MaskFilePath),
                    PngFilePath = MaskFilePath,
                    IsEnabled = true,
                    OffsetX = 0,
                    OffsetY = 0
                });
            }
            MaskFilePath = null;
        }

        // Strip legacy fields so profile.json strictly never stores Application Settings or legacy IDs.
        Id = null;
        TargetMonitorDeviceName = null;
    }

    public DimmingProfile Clone() => new()
    {
        Name = Name,
        BakedWidth = BakedWidth,
        BakedHeight = BakedHeight,
        BakedRegionX = BakedRegionX,
        BakedRegionY = BakedRegionY,
        BakedRegionWidth = BakedRegionWidth,
        BakedRegionHeight = BakedRegionHeight,
        GlobalDimmingStrength = GlobalDimmingStrength,
        GlobalFeatherSizePx = GlobalFeatherSizePx,
        GlobalFeatherStrength = GlobalFeatherStrength,
        UseIndependentLayers = UseIndependentLayers,
        HoverFadeOutDelayMs = HoverFadeOutDelayMs,
        HoverFadeInDelayMs = HoverFadeInDelayMs,
        LinkHoverDelays = LinkHoverDelays,
        HoverFadeDurationMs = HoverFadeDurationMs,
        PreviewBackgroundImagePath = PreviewBackgroundImagePath,
        Layers = Layers.Select(l => l.Clone()).ToList(),
        ProfileHotkey = ProfileHotkey,
        BoundProcessName = BoundProcessName,
        BoundWindowTitlePattern = BoundWindowTitlePattern
    };
}
