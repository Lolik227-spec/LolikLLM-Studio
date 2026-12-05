using LolikBackend.Contracts;

namespace LolikBackend.Storage;

public sealed class ProfileStore
{
    private readonly object _lock = new();
    private readonly List<Profile> _profiles;

    public ProfileStore()
    {
        AppPaths.EnsureCreated();
        _profiles = JsonIo.Load(AppPaths.ProfilesFile, () => new List<Profile>());
    }

    public IReadOnlyList<Profile> List()
    {
        lock (_lock) return _profiles.Select(JsonSerializerClone.Clone).ToList();
    }

    public Profile? Get(string id)
    {
        lock (_lock)
        {
            var found = _profiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
            return found is null ? null : JsonSerializerClone.Clone(found);
        }
    }

    public Profile Upsert(Profile profile)
    {
        lock (_lock)
        {
            var index = _profiles.FindIndex(p => string.Equals(p.Id, profile.Id, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(profile.Id))
                profile.Id = Slug.From($"{profile.ModelId}-{profile.Name}");

            // Keep ids unique when a caller supplies a colliding id.
            if (index < 0 && _profiles.Any(p => p.Id == profile.Id))
                profile.Id = UniqueId(profile.Id);

            profile.UpdatedAt = DateTimeOffset.UtcNow.ToString("O");
            if (string.IsNullOrWhiteSpace(profile.CreatedAt)) profile.CreatedAt = profile.UpdatedAt!;

            if (index >= 0) _profiles[index] = profile;
            else _profiles.Add(profile);

            JsonIo.Save(AppPaths.ProfilesFile, _profiles);
            return JsonSerializerClone.Clone(profile);
        }
    }

    public bool Delete(string id)
    {
        lock (_lock)
        {
            var removed = _profiles.RemoveAll(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
            if (removed > 0) JsonIo.Save(AppPaths.ProfilesFile, _profiles);
            return removed > 0;
        }
    }

    public Profile? FindByName(string modelId, string mode)
    {
        lock (_lock)
        {
            var found = _profiles.FirstOrDefault(p =>
                string.Equals(p.ModelId, modelId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(p.Mode, mode, StringComparison.OrdinalIgnoreCase));
            return found is null ? null : JsonSerializerClone.Clone(found);
        }
    }

    private string UniqueId(string baseId)
    {
        var i = 2;
        while (_profiles.Any(p => p.Id == $"{baseId}-{i}")) i++;
        return $"{baseId}-{i}";
    }
}
