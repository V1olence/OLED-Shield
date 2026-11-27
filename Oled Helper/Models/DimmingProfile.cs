namespace OledHelper.Models;

/// <summary>
/// Represents a named dimming configuration profile.
/// Used for the single active configuration in Phase 1 and multi-profile switching/auto-binding in Phases 2 &amp; 4.
/// </summary>
public sealed class DimmingProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Default Profile";
    public string MaskFilePath { get; set; } = string.Empty;

    /// <summary>
    /// Win32 monitor device name (e.g., "\\.\DISPLAY1"). Empty string targets the current primary monitor.
    /// </summary>
    public string TargetMonitorDeviceName { get; set; } = string.Empty;

    /// <summary>
    /// Global dimming multiplier in [0.0, 1.0].
    /// </summary>
    public double MasterDimmingStrength { get; set; } = 0.65;

    public MaskChannelMode ChannelMode { get; set; } = MaskChannelMode.Auto;
    public MaskScaleMode ScaleMode { get; set; } = MaskScaleMode.Stretch;

    // --- Phase 2 & Phase 4 Extension Metadata ---
    public HotkeyBinding? ProfileHotkey { get; set; }
    public string? BoundProcessName { get; set; }
    public string? BoundWindowTitlePattern { get; set; }

    public DimmingProfile Clone() => new()
    {
        Id = Id,
        Name = Name,
        MaskFilePath = MaskFilePath,
        TargetMonitorDeviceName = TargetMonitorDeviceName,
        MasterDimmingStrength = MasterDimmingStrength,
        ChannelMode = ChannelMode,
        ScaleMode = ScaleMode,
        ProfileHotkey = ProfileHotkey,
        BoundProcessName = BoundProcessName,
        BoundWindowTitlePattern = BoundWindowTitlePattern
    };
}
