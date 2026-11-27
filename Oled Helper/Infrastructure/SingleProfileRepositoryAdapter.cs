using OledHelper.Abstractions;
using OledHelper.Models;

namespace OledHelper.Infrastructure;

/// <summary>
/// Phase 1 implementation of <see cref="IProfileRepository"/> backed by <see cref="IConfigStore"/>.
/// Allows <see cref="Rendering.OverlayEngine"/> to operate against multi-profile contracts today
/// without rewriting engine logic when Phase 2 adds multi-profile UI management.
/// </summary>
public sealed class SingleProfileRepositoryAdapter : IProfileRepository
{
    private readonly IConfigStore _configStore;
    private AppConfig _config;

    public SingleProfileRepositoryAdapter(IConfigStore configStore, AppConfig initialConfig)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _config = initialConfig ?? throw new ArgumentNullException(nameof(initialConfig));
        _config.GetOrCreateActiveProfile();
    }

    public event EventHandler<DimmingProfile>? ActiveProfileChanged;

    public AppConfig CurrentConfig => _config;

    public IReadOnlyList<DimmingProfile> GetAll() => _config.Profiles.AsReadOnly();

    public DimmingProfile GetActive() => _config.GetOrCreateActiveProfile();

    public void SaveProfile(DimmingProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        int existingIndex = _config.Profiles.FindIndex(p => p.Id == profile.Id);
        DimmingProfile copy = profile.Clone();
        if (existingIndex >= 0)
        {
            _config.Profiles[existingIndex] = copy;
        }
        else
        {
            _config.Profiles.Add(copy);
        }

        if (_config.ActiveProfileId == copy.Id)
        {
            _configStore.Save(_config);
            ActiveProfileChanged?.Invoke(this, copy);
        }
        else
        {
            _configStore.Save(_config);
        }
    }

    public bool DeleteProfile(Guid profileId)
    {
        if (_config.Profiles.Count <= 1)
        {
            return false;
        }

        int removed = _config.Profiles.RemoveAll(p => p.Id == profileId);
        if (removed <= 0)
        {
            return false;
        }

        DimmingProfile active = _config.GetOrCreateActiveProfile();
        _configStore.Save(_config);
        ActiveProfileChanged?.Invoke(this, active);
        return true;
    }

    public bool SetActiveProfile(Guid profileId)
    {
        DimmingProfile? target = _config.Profiles.FirstOrDefault(p => p.Id == profileId);
        if (target is null)
        {
            return false;
        }

        _config.ActiveProfileId = target.Id;
        _configStore.Save(_config);
        ActiveProfileChanged?.Invoke(this, target);
        return true;
    }

    public void SaveConfigState()
    {
        _configStore.Save(_config);
    }
}
