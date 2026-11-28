namespace OledHelper.Models;

/// <summary>
/// Root JSON configuration document persisted to local application data.
/// </summary>
public sealed class AppConfig
{
    public int SchemaVersion { get; set; } = 3;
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
    /// Optional path to a custom reference image (e.g., in-game HUD screenshot) displayed behind layers
    /// inside the Live Layer Preview window. Only decoded while the preview window is open.
    /// </summary>
    public string? PreviewBackgroundImagePath { get; set; }

    public HotkeyBinding ToggleOverlayHotkey { get; set; } = HotkeyBinding.DefaultToggle;
    public Guid ActiveProfileId { get; set; }
    public List<DimmingProfile> Profiles { get; set; } = [];

    public DimmingProfile GetOrCreateActiveProfile()
    {
        foreach (DimmingProfile p in Profiles)
        {
            p.MigrateLegacyFieldsIfNeeded();
        }

        DimmingProfile? active = Profiles.FirstOrDefault(p => p.Id == ActiveProfileId)
            ?? Profiles.FirstOrDefault();

        if (active is null)
        {
            active = new DimmingProfile
            {
                Id = Guid.NewGuid(),
                Name = "Default Profile"
            };
            Profiles.Add(active);
        }

        ActiveProfileId = active.Id;
        return active;
    }
}
