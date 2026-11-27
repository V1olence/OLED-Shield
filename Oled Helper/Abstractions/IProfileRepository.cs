using OledHelper.Models;

namespace OledHelper.Abstractions;

/// <summary>
/// Phase 2 Extension Point: Repository abstraction for managing and switching multiple named dimming profiles.
/// In Phase 1, backed by <see cref="Infrastructure.SingleProfileRepositoryAdapter"/> over <see cref="AppConfig"/>.
/// </summary>
public interface IProfileRepository
{
    event EventHandler<DimmingProfile>? ActiveProfileChanged;

    IReadOnlyList<DimmingProfile> GetAll();
    DimmingProfile GetActive();
    void SaveProfile(DimmingProfile profile);
    bool DeleteProfile(Guid profileId);
    bool SetActiveProfile(Guid profileId);
}
