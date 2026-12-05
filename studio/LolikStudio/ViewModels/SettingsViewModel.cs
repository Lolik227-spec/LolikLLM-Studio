using System.Diagnostics;
using System.IO;
using System.Windows;
using LolikStudio.Infrastructure;
using LolikStudio.Services;
using Microsoft.Win32;

namespace LolikStudio.ViewModels;

public sealed class LanguageOption
{
    public string Code { get; init; } = "ru";
    public string Label { get; init; } = "Русский";
    public override string ToString() => Label;
}

public sealed class ThemeOption : ObservableObject
{
    private string _label = "";
    public string Id { get; init; } = "dark";
    public string Label { get => _label; set => Set(ref _label, value); }
    public override string ToString() => Label;
}

public sealed class SettingsViewModel : ObservableObject, ILocalizablePage
{
    private readonly AppContext _ctx;
    private readonly ControlApi _api;

    private string _backendUrl = "";
    private string _modelDir = "";
    private string _llamaPath = "";
    private string _controlPort = "";
    private string _apiPort = "";
    private string _idleUnload = "";
    private bool _autoApiKey;
    private bool _redactLogs;
    private bool _shareDiagnostics;
    private bool _saveReasoning;
    private bool _allowLan;
    private bool _contextEngine;
    private bool _autoCompact;
    private string _compactSuggest = "70";
    private string _compactApply = "90";
    private string? _status;
    private bool _isBusy;
    private LanguageOption? _selectedLanguage;
    private ThemeOption? _selectedTheme;

    public SettingsViewModel(AppContext ctx)
    {
        _ctx = ctx;
        _api = ctx.Api;

        Languages = new[] { new LanguageOption { Code = "ru", Label = "Русский" }, new LanguageOption { Code = "en", Label = "English" } };
        Themes = new[]
        {
            new ThemeOption { Id = "dark", Label = L.T("theme_dark") },
            new ThemeOption { Id = "graphite", Label = L.T("theme_graphite") }
        };

        SaveCommand = new AsyncRelayCommand(SaveAsync, () => !IsBusy);
        TestConnectionCommand = new AsyncRelayCommand(TestConnectionAsync, () => !IsBusy);
        BrowseModelDirCommand = new RelayCommand(BrowseModelDir);
        BrowseLlamaPathCommand = new RelayCommand(BrowseLlamaPath);
        OpenDataFolderCommand = new RelayCommand(OpenDataFolder);

        LoadFromSettings();
    }

    public LanguageOption[] Languages { get; }
    public ThemeOption[] Themes { get; }

    /// <summary>Same version string shown in the title bar (single source in MainViewModel).</summary>
    public string AppVersion => MainViewModel.AppVersionValue;

    public LanguageOption? SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            if (!Set(ref _selectedLanguage, value) || value == null) return;
            LocalizationService.Instance.SetLanguage(value.Code);
            _ctx.Settings.Current.Language = value.Code;
            _ctx.Settings.Save();
        }
    }

    public ThemeOption? SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            if (!Set(ref _selectedTheme, value) || value == null) return;
            ThemeService.Apply(value.Id);
            _ctx.Settings.Current.Theme = value.Id;
            _ctx.Settings.Save();
        }
    }

    public string BackendUrl { get => _backendUrl; set => Set(ref _backendUrl, value); }
    public string ModelDir { get => _modelDir; set => Set(ref _modelDir, value); }
    public string LlamaPath { get => _llamaPath; set => Set(ref _llamaPath, value); }
    public string ControlPort { get => _controlPort; set => Set(ref _controlPort, value); }
    public string ApiPort { get => _apiPort; set => Set(ref _apiPort, value); }
    public string IdleUnload { get => _idleUnload; set => Set(ref _idleUnload, value); }
    public bool AutoApiKey { get => _autoApiKey; set => Set(ref _autoApiKey, value); }
    public bool RedactLogs { get => _redactLogs; set => Set(ref _redactLogs, value); }
    public bool ShareDiagnostics { get => _shareDiagnostics; set => Set(ref _shareDiagnostics, value); }
    public bool SaveReasoning { get => _saveReasoning; set => Set(ref _saveReasoning, value); }
    public bool AllowLan { get => _allowLan; set => Set(ref _allowLan, value); }
    public bool ContextEngine { get => _contextEngine; set => Set(ref _contextEngine, value); }
    public bool AutoCompact { get => _autoCompact; set => Set(ref _autoCompact, value); }
    public string CompactSuggest { get => _compactSuggest; set => Set(ref _compactSuggest, value); }
    public string CompactApply { get => _compactApply; set => Set(ref _compactApply, value); }
    public string? Status { get => _status; private set { if (Set(ref _status, value)) OnPropertyChanged(nameof(HasStatus)); } }
    public bool HasStatus => !string.IsNullOrWhiteSpace(_status);
    public bool IsBusy { get => _isBusy; private set { if (Set(ref _isBusy, value)) (SaveCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged(); } }

    public string DataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LolikLLM");
    public string DbKind => _ctx.Chats.Kind;

    public System.Windows.Input.ICommand SaveCommand { get; }
    public System.Windows.Input.ICommand TestConnectionCommand { get; }
    public System.Windows.Input.ICommand BrowseModelDirCommand { get; }
    public System.Windows.Input.ICommand BrowseLlamaPathCommand { get; }
    public System.Windows.Input.ICommand OpenDataFolderCommand { get; }

    private void LoadFromSettings()
    {
        var s = _ctx.Settings.Current;
        _backendUrl = s.BackendUrl;
        _modelDir = s.ModelDir;
        _llamaPath = s.LlamaPath;
        _controlPort = s.ControlPort.ToString();
        _apiPort = s.ApiPort.ToString();
        _idleUnload = s.IdleUnloadMinutes.ToString();
        _autoApiKey = s.AutoApiKey;
        _redactLogs = s.RedactLogs;
        _shareDiagnostics = s.ShareDiagnostics;
        _saveReasoning = s.SaveReasoning;
        _allowLan = s.AllowLan;
        _contextEngine = s.ContextEngineEnabled;
        _autoCompact = s.AutoCompact;
        _compactSuggest = s.CompactSuggestPercent.ToString();
        _compactApply = s.CompactApplyPercent.ToString();
        _selectedLanguage = Languages.FirstOrDefault(l => l.Code == LocalizationService.Instance.Language) ?? Languages[0];
        _selectedTheme = Themes.FirstOrDefault(t => t.Id == s.Theme) ?? Themes[0];
        OnPropertyChanged(string.Empty);
    }

    public void RefreshLocalization()
    {
        Themes[1].Label = L.T("theme_graphite");
        Themes[0].Label = L.T("theme_dark");
        OnPropertyChanged(nameof(Themes));
    }

    private async Task SaveAsync()
    {
        IsBusy = true;
        try
        {
            var s = _ctx.Settings.Current;
            var errors = new List<string>();

            if (!Uri.TryCreate(BackendUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                errors.Add(L.T("invalid_backend_url"));

            bool controlOk = int.TryParse(ControlPort, out var controlPort) && controlPort is >= 1 and <= 65535;
            bool apiOk = int.TryParse(ApiPort, out var apiPort) && apiPort is >= 1 and <= 65535;
            if (!controlOk) errors.Add(L.T("invalid_control_port"));
            if (!apiOk) errors.Add(L.T("invalid_api_port"));
            if (controlOk && apiOk && controlPort == apiPort)
                errors.Add(L.T("ports_must_differ"));
            if (!int.TryParse(IdleUnload, out var idle) || idle < 0)
                errors.Add(L.T("invalid_idle"));

            var suggestOk = int.TryParse(CompactSuggest, out var suggestPct) && suggestPct is >= 1 and <= 100;
            var applyOk = int.TryParse(CompactApply, out var applyPct) && applyPct is >= 1 and <= 100;
            if (!suggestOk || !applyOk) errors.Add(L.T("ctx_pct_invalid"));
            else if (suggestPct > applyPct) errors.Add(L.T("ctx_pct_order"));

            if (errors.Count > 0)
            {
                Status = string.Join("  ·  ", errors);
                return;
            }

            s.BackendUrl = BackendUrl.Trim().TrimEnd('/');
            s.ModelDir = ModelDir.Trim();
            s.LlamaPath = LlamaPath.Trim();
            s.ControlPort = controlPort;
            s.ApiPort = apiPort;
            s.IdleUnloadMinutes = idle;
            s.AutoApiKey = AutoApiKey;
            s.RedactLogs = RedactLogs;
            s.ShareDiagnostics = ShareDiagnostics;
            s.SaveReasoning = SaveReasoning;
            s.AllowLan = AllowLan;
            s.ContextEngineEnabled = ContextEngine;
            s.AutoCompact = AutoCompact;
            s.CompactSuggestPercent = suggestPct;
            s.CompactApplyPercent = applyPct;
            if (SelectedLanguage != null) s.Language = SelectedLanguage.Code;
            if (SelectedTheme != null) s.Theme = SelectedTheme.Id;
            _ctx.Settings.Save();

            var pushed = await _api.PutAsync("/api/settings", new
            {
                language = s.Language,
                theme = s.Theme,
                modelDir = s.ModelDir,
                llamaPath = s.LlamaPath,
                controlPort = s.ControlPort,
                apiPort = s.ApiPort,
                idleUnloadMinutes = s.IdleUnloadMinutes,
                autoApiKey = s.AutoApiKey,
                lan = s.AllowLan,
                privacy = new
                {
                    redactLogs = s.RedactLogs,
                    shareDiagnostics = s.ShareDiagnostics,
                    saveReasoning = s.SaveReasoning
                }
            });

            Status = pushed ? L.T("settings_saved") : L.T("settings_saved_local");
        }
        catch (Exception ex)
        {
            Status = ex.Message;
            Log.Error("Failed to save settings", ex);
        }
        finally { IsBusy = false; }
    }

    private async Task TestConnectionAsync()
    {
        IsBusy = true;
        Status = L.T("testing");
        try
        {
            var health = await _api.CheckHealthAsync();
            if (health == null)
            {
                Status = L.T("connection_failed");
                return;
            }
            var up = health.UptimeSec is double sec ? TimeSpan.FromSeconds(sec).ToString(@"hh\:mm\:ss") : "n/a";
            Status = L.F("connection_ok", health.Version ?? "?", up);
            _api.NoteOnline();
        }
        catch (Exception ex)
        {
            Status = L.T("connection_failed") + " " + ex.Message;
        }
        finally { IsBusy = false; }
    }

    private void BrowseModelDir()
    {
        var dlg = new OpenFolderDialog { Title = L.T("choose_model_dir") };
        try
        {
            if (Directory.Exists(ModelDir)) dlg.InitialDirectory = ModelDir;
        }
        catch { }
        if (dlg.ShowDialog() == true) ModelDir = dlg.FolderName;
    }

    private void BrowseLlamaPath()
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("choose_llama_path"),
            Filter = "llama-server|llama-server.exe|Executable|*.exe|All files|*.*"
        };
        if (dlg.ShowDialog() == true) LlamaPath = dlg.FileName;
    }

    private void OpenDataFolder()
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            Process.Start(new ProcessStartInfo(DataFolder) { UseShellExecute = true });
        }
        catch (Exception ex) { Status = ex.Message; }
    }
}
