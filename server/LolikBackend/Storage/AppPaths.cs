namespace LolikBackend.Storage;

/// <summary>
/// Canonical locations for all persisted state. Everything lives under
/// %LOCALAPPDATA%\LolikLLM\ as required by the architecture docs.
/// </summary>
public static class AppPaths
{
    /// <summary>
    /// Defaults follow the layout of the folder the backend was started from, so the portable
    /// bundle (<c>backend\LolikBackend.exe</c>, <c>engine\llama-server.exe</c>, <c>models\</c>)
    /// works when copied to another drive. The development tree is used as a fallback.
    /// </summary>
    public static string DefaultModelDir { get; } = ResolveDefaultModelDir();

    public static string DefaultLlamaPath { get; } = ResolveDefaultLlamaPath();

    private static string ResolveDefaultModelDir()
    {
        try
        {
            var beside = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "models"));
            if (Directory.Exists(beside)) return beside;
        }
        catch { /* fall through */ }

        return @"E:\lolik LLM\models";
    }

    private static string ResolveDefaultLlamaPath()
    {
        try
        {
            var beside = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "engine", "llama-server.exe"));
            if (File.Exists(beside)) return beside;
        }
        catch { /* fall through */ }

        return @"E:\lolik LLM\core\build\bin\llama-server.exe";
    }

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

    /// <summary>llama-server slot save/restore directory (<c>--slot-save-path</c>).</summary>
    public static string SlotsDir => Path.Combine(Root, "slots");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(BenchDir);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(SlotsDir);
    }
}
