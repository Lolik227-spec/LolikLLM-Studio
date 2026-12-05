using System.Text.Json;
using System.Text.Json.Serialization;

namespace LolikBackend.Storage;

public static class JsonIo
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNameCaseInsensitive = true,
    };

    public static T Load<T>(string path, Func<T> fallback)
    {
        try
        {
            if (!File.Exists(path)) return fallback();
            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json)) return fallback();
            var loaded = JsonSerializer.Deserialize<T>(json, Options);
            if (loaded is null)
            {
                Quarantine(path);
                return fallback();
            }
            return loaded;
        }
        catch
        {
            Quarantine(path);
            return fallback();
        }
    }

    /// <summary>
    /// Moves an unreadable document aside before the caller writes defaults, so a corrupt file is
    /// never silently replaced and the user's data stays recoverable.
    /// </summary>
    private static void Quarantine(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
            var target = $"{path}.corrupt-{stamp}";
            var suffix = 1;
            while (File.Exists(target)) target = $"{path}.corrupt-{stamp}-{suffix++}";
            File.Move(path, target);
        }
        catch
        {
            // Best effort: a locked file must not prevent the backend from starting.
        }
    }

    public static void Save<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        File.Move(tmp, path, overwrite: true);
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
}

public static class Slug
{
    public static string From(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        var lastDash = false;
        foreach (var ch in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) && ch < 128)
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash && sb.Length > 0)
            {
                sb.Append('-');
                lastDash = true;
            }
        }

        var result = sb.ToString().Trim('-');
        return result.Length == 0 ? "model" : result;
    }
}
