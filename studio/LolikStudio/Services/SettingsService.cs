using System.Globalization;
using System.IO;
using System.Text.Json;
using LolikStudio.Infrastructure;

namespace LolikStudio.Services;

public sealed class AppSettings
{
    public string Language { get; set; } = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? "ru" : "en";
    public string Theme { get; set; } = "dark";
    public string BackendUrl { get; set; } = "http://127.0.0.1:8090";
    public string ModelDir { get; set; } = @"E:\lolik LLM\models";
    public string LlamaPath { get; set; } = @"E:\lolik LLM\core\build\bin\llama-server.exe";
    public int ControlPort { get; set; } = 8090;
    public int ApiPort { get; set; } = 8080;
    public int IdleUnloadMinutes { get; set; } = 15;
    public bool AutoApiKey { get; set; } = true;
    public bool AllowLan { get; set; } = false;
    public bool RedactLogs { get; set; } = true;
    public bool ShareDiagnostics { get; set; } = false;
    public bool SaveReasoning { get; set; } = true;

    // ---- Lolik Context Engine -------------------------------------------------------------
    /// <summary>Structured project memory + retrieval in the working context.</summary>
    public bool ContextEngineEnabled { get; set; } = true;
    /// <summary>Automatic compaction between requests. Off until the user opts in.</summary>
    public bool AutoCompact { get; set; } = false;
    /// <summary>Percent of the effective context at which the UI suggests compacting.</summary>
    public int CompactSuggestPercent { get; set; } = 70;
    /// <summary>Percent at which an enabled auto-compact is applied between requests.</summary>
    public int CompactApplyPercent { get; set; } = 90;
    /// <summary>Let the backend drop DFlash / adjust placement when VRAM is short.</summary>
    public bool AutoAdaptRuntime { get; set; } = false;

    /// <summary>
    /// Full local API key, persisted so the GUI can authenticate its own loopback
    /// `/v1/*` requests after a restart. Never logged or displayed in the UI.
    /// </summary>
    public string LocalApiKey { get; set; } = "";
}

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static SettingsService Instance { get; } = new();

    public AppSettings Current { get; private set; } = new();

    public string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LolikLLM", "studio-settings.json");

    private SettingsService() { }

    public void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var json = File.ReadAllText(FilePath);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json);
            if (loaded != null)
            {
                // Fill any missing/blank critical values with sane defaults.
                if (string.IsNullOrWhiteSpace(loaded.BackendUrl)) loaded.BackendUrl = "http://127.0.0.1:8090";
                if (loaded.ControlPort <= 0) loaded.ControlPort = 8090;
                if (loaded.ApiPort <= 0) loaded.ApiPort = 8080;
                if (string.IsNullOrWhiteSpace(loaded.Language)) loaded.Language = "en";
                if (string.IsNullOrWhiteSpace(loaded.Theme)) loaded.Theme = "dark";
                Current = loaded;
            }
        }
        catch (Exception ex)
        {
            Log.Error("Failed to load settings", ex);
        }
    }

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(dir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Current, JsonOpts));
            if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
            else File.Move(tmp, FilePath);
        }
        catch (Exception ex)
        {
            Log.Error("Failed to save settings", ex);
        }
    }
}
