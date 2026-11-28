using System.IO;
using System.Text.Json.Serialization;

namespace OledHelper.Models;

/// <summary>
/// Represents an isolated dimming profile persisted to %LocalAppData%\OledHelper\{Name}\profile.json,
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
    /// Global baseline dimming intensity in [0.0, 1.0] inherited by layers without <see cref="MaskRegionLayer.OverrideDimming"/>.
    /// </summary>
    public double GlobalDimmingStrength { get; set; } = 0.65;

    /// <summary>
    /// Global baseline outward feather spread in physical pixels [0, 200] inherited by layers without <see cref="MaskRegionLayer.OverrideFeather"/>.
    /// </summary>
    public int GlobalFeatherSizePx { get; set; } = 36;

    /// <summary>
    /// Global baseline outward gradient falloff strength in [0.0, 1.0] inherited by layers without <see cref="MaskRegionLayer.OverrideFeather"/>.
    /// </summary>
    public double GlobalFeatherStrength { get; set; } = 0.60;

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
        GlobalDimmingStrength = GlobalDimmingStrength,
        GlobalFeatherSizePx = GlobalFeatherSizePx,
        GlobalFeatherStrength = GlobalFeatherStrength,
        PreviewBackgroundImagePath = PreviewBackgroundImagePath,
        Layers = Layers.Select(l => l.Clone()).ToList(),
        ProfileHotkey = ProfileHotkey,
        BoundProcessName = BoundProcessName,
        BoundWindowTitlePattern = BoundWindowTitlePattern
    };
}
