namespace LolikBackend.Storage;

/// <summary>
/// Canonical locations for all persisted state. Everything lives under
/// %LOCALAPPDATA%\LolikLLM\ as required by the architecture docs.
/// </summary>
public static class AppPaths
{
    public const string DefaultModelDir = @"E:\lolik LLM\models";
    public const string DefaultLlamaPath = @"E:\lolik LLM\core\build\bin\llama-server.exe";

    public static string Root { get; } = ResolveRoot();

    private static string ResolveRoot()
    {
        // Tests point this at a disposable directory so they never touch the real API key.
        var overridden = Environment.GetEnvironmentVariable("LOLIK_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            try { return Path.GetFullPath(overridden.Trim()); }
            catch (Exception) { /* fall back to the default location */ }
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LolikLLM");
    }

    public static string SettingsFile => Path.Combine(Root, "settings.json");
    public static string ProfilesFile => Path.Combine(Root, "profiles.json");
    public static string ModelsFile => Path.Combine(Root, "models.json");
    public static string ApiKeyFile => Path.Combine(Root, "apikey.txt");
    public static string BenchDir => Path.Combine(Root, "bench");
    public static string DownloadsFile => Path.Combine(Root, "downloads.json");
    public static string LogsDir => Path.Combine(Root, "logs");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(BenchDir);
        Directory.CreateDirectory(LogsDir);
    }
}
