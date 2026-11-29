using System.Text.Json.Serialization;

namespace OledShield.Models;

/// <summary>
/// Root application settings persisted to %LocalAppData%\OLED Shield\config.json.
/// Stores ONLY global Application Settings — never profile-specific layers or dimming parameters.
/// </summary>
public sealed class AppConfig
{
    public int SchemaVersion { get; set; } = 4;
    public bool IsOverlayEnabled { get; set; } = true;

    /// <summary>
    /// When true, launching the app initializes the tray icon and activates the baked overlay silently.
    /// When false, launching the app immediately opens the Settings window.
    /// </summary>
    public bool StartMinimizedToTray { get; set; } = true;

    /// <summary>
    /// When true, closing the main Settings window (X button) minimizes/hides it to the system tray.
    /// When false, closing the main Settings window exits the application completely.
    /// </summary>
    public bool MinimizeToTrayOnClose { get; set; } = true;

    /// <summary>
    /// When true (default), excludes the overlay window from screenshots and screen capture via
    /// Win32 SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) while keeping it visible on the monitor.
    /// When false, the overlay is included in screenshots and screen recordings (WDA_NONE).
    /// </summary>
    public bool ExcludeOverlayFromCapture { get; set; } = true;

    /// <summary>
    /// When true, all layer cards in Live Layer Preview open expanded by default.
    /// When false (default), layer cards start collapsed when opening Live Layer Preview.
    /// </summary>
    public bool ExpandLayerCardsOnPreviewOpen { get; set; }

    /// <summary>
    /// When true (default), saving after removing a layer also deletes its PNG file from the profile's Masks\
    /// folder if no remaining layer in that profile references it.
    /// </summary>
    public bool DeleteUnusedMaskFilesOnLayerRemove { get; set; } = true;

    /// <summary>
    /// When true (default), prevents moving or dragging masks outside the preview monitor bounds [0..width, 0..height].
    /// </summary>
    public bool ConstrainMasksToPreviewBounds { get; set; } = true;

    /// <summary>
    /// Win32 monitor device name (e.g., "\\.\DISPLAY1"). Empty string targets the current primary monitor.
    /// Stored strictly in Application Settings so switching profiles never alters the target monitor.
    /// </summary>
    public string TargetMonitorDeviceName { get; set; } = string.Empty;

    public HotkeyBinding ToggleOverlayHotkey { get; set; } = HotkeyBinding.DefaultToggle;

    /// <summary>
    /// Folder/display name of the currently active profile under %LocalAppData%\OLED Shield\{ActiveProfileName}\.
    /// </summary>
    public string ActiveProfileName { get; set; } = "Default";

    // --- Legacy v1–v3 migration-only properties (cleared to null upon migration to per-folder profiles) ---
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviewBackgroundImagePath { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ActiveProfileId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DimmingProfile>? Profiles { get; set; }
}
