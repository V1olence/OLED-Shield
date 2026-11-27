namespace OledHelper.Models;

/// <summary>
/// Root JSON configuration document persisted to local application data.
/// </summary>
public sealed class AppConfig
{
    public int SchemaVersion { get; set; } = 1;
    public bool IsOverlayEnabled { get; set; } = true;
    public bool WatchMaskFileChanges { get; set; } = true;
    public HotkeyBinding ToggleOverlayHotkey { get; set; } = HotkeyBinding.DefaultToggle;
    public Guid ActiveProfileId { get; set; }
    public List<DimmingProfile> Profiles { get; set; } = [];

    public DimmingProfile GetOrCreateActiveProfile()
    {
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
