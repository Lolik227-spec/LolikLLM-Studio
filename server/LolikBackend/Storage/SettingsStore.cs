using LolikBackend.Contracts;

namespace LolikBackend.Storage;

public sealed class SettingsStore
{
    private readonly object _lock = new();
    private AppSettings _settings;

    public SettingsStore()
    {
        AppPaths.EnsureCreated();
        _settings = JsonIo.Load(AppPaths.SettingsFile, () => new AppSettings());
        if (string.IsNullOrWhiteSpace(_settings.ModelDir)) _settings.ModelDir = AppPaths.DefaultModelDir;
        if (string.IsNullOrWhiteSpace(_settings.LlamaPath)) _settings.LlamaPath = AppPaths.DefaultLlamaPath;
    }

    public AppSettings Snapshot()
    {
        lock (_lock)
        {
            return JsonSerializerClone.Clone(_settings);
        }
    }

    public AppSettings Current
    {
        get { lock (_lock) return _settings; }
    }

    public AppSettings Update(Action<AppSettings> mutate)
    {
        lock (_lock)
        {
            mutate(_settings);
            JsonIo.Save(AppPaths.SettingsFile, _settings);
            return JsonSerializerClone.Clone(_settings);
        }
    }

    public void Save()
    {
        lock (_lock) JsonIo.Save(AppPaths.SettingsFile, _settings);
    }
}

internal static class JsonSerializerClone
{
    public static T Clone<T>(T value) =>
        System.Text.Json.JsonSerializer.Deserialize<T>(
            System.Text.Json.JsonSerializer.Serialize(value, JsonIo.Options), JsonIo.Options)!;
}
