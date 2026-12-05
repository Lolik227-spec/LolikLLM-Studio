using LolikBackend.Contracts;
using LolikBackend.Modes;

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

        // Silent migration: older settings documents get the main-mode selection and the
        // per-mode generation defaults without losing any existing field.
        if (Normalize(_settings)) JsonIo.Save(AppPaths.SettingsFile, _settings);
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
            Normalize(_settings);
            JsonIo.Save(AppPaths.SettingsFile, _settings);
            return JsonSerializerClone.Clone(_settings);
        }
    }

    public void Save()
    {
        lock (_lock) JsonIo.Save(AppPaths.SettingsFile, _settings);
    }

    /// <summary>
    /// Fills new nullable fields with defaults. Returns true when the persisted document needs
    /// to be rewritten.
    /// </summary>
    internal static bool Normalize(AppSettings settings)
    {
        var changed = false;

        settings.Privacy ??= new PrivacySettings();
        settings.DefaultPorts ??= new DefaultPorts();
        if (settings.Runtime is null)
        {
            settings.Runtime = new RuntimeSettings();
            changed = true;
        }

        var mode = ModeCatalog.Find(settings.ActiveMode);
        if (mode is null)
        {
            settings.ActiveMode = ModeCatalog.DefaultModeId;
            changed = true;
        }
        else if (!string.Equals(settings.ActiveMode, mode.Id, StringComparison.Ordinal))
        {
            settings.ActiveMode = mode.Id;
            changed = true;
        }

        var existing = settings.ModeGeneration ?? new Dictionary<string, ModeGenerationSettings>();
        var normalized = new Dictionary<string, ModeGenerationSettings>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in existing)
        {
            var definition = ModeCatalog.Find(key);
            if (definition is null) continue; // ignore stale/unknown mode keys
            normalized[definition.Id] = ModeCatalog.NormalizeGeneration(definition.Id, value);
        }

        foreach (var definition in ModeCatalog.All)
        {
            if (normalized.ContainsKey(definition.Id)) continue;
            normalized[definition.Id] = ModeCatalog.NormalizeGeneration(definition.Id, definition.Generation);
            changed = true;
        }

        if (existing.Count != normalized.Count) changed = true;
        settings.ModeGeneration = normalized;

        var enabled = settings.ModeEnabled ?? new Dictionary<string, bool>();
        var normalizedEnabled = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in enabled)
        {
            var definition = ModeCatalog.Find(key);
            if (definition is null) continue;
            normalizedEnabled[definition.Id] = value;
        }
        if (enabled.Count != normalizedEnabled.Count) changed = true;
        settings.ModeEnabled = normalizedEnabled;

        return changed;
    }
}

internal static class JsonSerializerClone
{
    public static T Clone<T>(T value) =>
        System.Text.Json.JsonSerializer.Deserialize<T>(
            System.Text.Json.JsonSerializer.Serialize(value, JsonIo.Options), JsonIo.Options)!;
}
