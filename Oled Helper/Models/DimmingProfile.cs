using System.IO;
using System.Text.Json.Serialization;

namespace OledHelper.Models;

/// <summary>
/// Represents a named dimming configuration profile containing global baseline defaults
/// and ordered per-region PNG mask layers.
/// </summary>
public sealed class DimmingProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Default Profile";

    /// <summary>
    /// Win32 monitor device name (e.g., "\\.\DISPLAY1"). Empty string targets the current primary monitor.
    /// </summary>
    public string TargetMonitorDeviceName { get; set; } = string.Empty;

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
    /// Ordered list of independent PNG mask layers composited and baked onto the overlay surface.
    /// </summary>
    public List<MaskRegionLayer> Layers { get; set; } = [];

    // Legacy Phase 1 compatibility fields for seamless config migration
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MaskFilePath { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? MasterDimmingStrength { get; set; }

    // --- Phase 2 & Phase 4 Extension Metadata ---
    public HotkeyBinding? ProfileHotkey { get; set; }
    public string? BoundProcessName { get; set; }
    public string? BoundWindowTitlePattern { get; set; }

    public void MigrateLegacyFieldsIfNeeded()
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
    }

    public DimmingProfile Clone() => new()
    {
        Id = Id,
        Name = Name,
        TargetMonitorDeviceName = TargetMonitorDeviceName,
        GlobalDimmingStrength = GlobalDimmingStrength,
        GlobalFeatherSizePx = GlobalFeatherSizePx,
        GlobalFeatherStrength = GlobalFeatherStrength,
        Layers = Layers.Select(l => l.Clone()).ToList(),
        ProfileHotkey = ProfileHotkey,
        BoundProcessName = BoundProcessName,
        BoundWindowTitlePattern = BoundWindowTitlePattern
    };
}
