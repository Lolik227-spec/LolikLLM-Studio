using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using LolikStudio.Infrastructure;
using LolikStudio.Models;
using LolikStudio.Services;

namespace LolikStudio.ViewModels;

public sealed class LocalApiViewModel : ObservableObject, IActivatable, IDisposable, ILocalizablePage
{
    private readonly AppContext _ctx;
    private readonly ControlApi _api;
    private readonly DispatcherTimer _timer;
    private bool _isRunning;
    private bool _isBusy;
    private int _port;
    private bool _lan;
    private bool _requireKey = true;
    private string? _maskedKey;
    private string? _fullKey;
    private string? _status;
    private string? _baseUrl;
    private int _activeRequests;
    private int _waitingRequests;
    private string _uptimeText = "n/a";
    private int _selectedSnippet;
    private bool _isActive;

    public LocalApiViewModel(AppContext ctx)
    {
        _ctx = ctx;
        _api = ctx.Api;
        _port = ctx.Settings.Current.ApiPort;

        StartCommand = new AsyncRelayCommand(StartAsync, () => !IsRunning && !IsBusy);
        StopCommand = new AsyncRelayCommand(StopAsync, () => IsRunning && !IsBusy);
        RotateKeyCommand = new AsyncRelayCommand(RotateKeyAsync, () => !IsBusy);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        CopyCommand = new RelayCommand(p => Copy(p as string));
        SelectSnippetCommand = new RelayCommand(p =>
        {
            if (p is string s && int.TryParse(s, out var i)) SelectedSnippet = i;
        });

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timer.Tick += async (_, _) => await LoadStatusAsync();
    }

    // ---------------- state ----------------

    public bool IsRunning { get => _isRunning; private set { if (Set(ref _isRunning, value)) { OnPropertyChanged(nameof(StatusText)); RaiseCommands(); } } }
    public bool IsBusy { get => _isBusy; private set { if (Set(ref _isBusy, value)) { OnPropertyChanged(nameof(StatusText)); RaiseCommands(); } } }
    public int Port
    {
        get => _port;
        set
        {
            if (!Set(ref _port, value)) return;
            _baseUrl = null;
            OnPropertyChanged(nameof(BaseUrl));
            OnPropertyChanged(nameof(UiBaseUrl));
            OnPropertyChanged(nameof(SnippetText));
        }
    }
    public bool Lan { get => _lan; set { if (Set(ref _lan, value)) OnPropertyChanged(nameof(LanWarning)); } }
    public bool RequireKey
    {
        get => _requireKey;
        set { if (Set(ref _requireKey, value)) OnPropertyChanged(nameof(AuthText)); }
    }
    public string? MaskedKey { get => _maskedKey; private set { if (Set(ref _maskedKey, value)) OnPropertyChanged(nameof(KeyDisplay)); } }
    public string KeyDisplay => string.IsNullOrWhiteSpace(_maskedKey) ? L.T("key_not_generated") : _maskedKey!;
    public bool HasFullKey => !string.IsNullOrWhiteSpace(_fullKey);
    public string FullKeyDisplay => _fullKey ?? "";
    public string? Status { get => _status; private set => Set(ref _status, value); }
    public int ActiveRequests
    {
        get => _activeRequests;
        private set { if (Set(ref _activeRequests, value)) OnPropertyChanged(nameof(RequestsText)); }
    }
    public int WaitingRequests
    {
        get => _waitingRequests;
        private set { if (Set(ref _waitingRequests, value)) OnPropertyChanged(nameof(RequestsText)); }
    }
    public string UptimeText { get => _uptimeText; private set => Set(ref _uptimeText, value); }
    public bool IsActive { get => _isActive; private set => Set(ref _isActive, value); }

    public string BaseUrl => _baseUrl ?? $"http://127.0.0.1:{Port}/v1";
    public string UiBaseUrl => $"http://127.0.0.1:{Port}";
    public string LanWarning => Lan ? L.T("lan_warning") : "";
    public string StatusText => IsBusy ? L.T("working") : IsRunning ? L.T("server_running") : L.T("server_stopped");
    public string RequestsText => L.F("requests_active", ActiveRequests, WaitingRequests);
    public string AuthText => RequireKey ? L.T("auth_on") : L.T("auth_off");

    public string SnippetText => SelectedSnippet switch
    {
        1 => PythonSnippet,
        2 => CurlSnippet,
        _ => OpenCodeSnippet
    };

    public string SnippetLanguage => SelectedSnippet switch
    {
        1 => "python",
        2 => "bash",
        _ => "json"
    };

    private string KeyForSnippet => !string.IsNullOrWhiteSpace(_fullKey) ? _fullKey! : "sk-lolik-…";

    private string OpenCodeSnippet => $$"""
    {
      "$schema": "https://opencode.ai/config.json",
      "provider": {
        "lolik": {
          "npm": "@ai-sdk/openai-compatible",
          "name": "Lolik Local",
          "options": {
            "baseURL": "{{UiBaseUrl}}/v1",
            "apiKey": "{{KeyForSnippet}}"
          },
          "models": {
            "local-model": { "name": "Lolik local model" }
          }
        }
      }
    }
    """;

    private string PythonSnippet => $$"""
    from openai import OpenAI

    client = OpenAI(
        base_url="{{UiBaseUrl}}/v1",
        api_key="{{KeyForSnippet}}",
    )

    stream = client.chat.completions.create(
        model="local-model",
        messages=[{"role": "user", "content": "Hello!"}],
        stream=True,
    )
    for chunk in stream:
        delta = chunk.choices[0].delta.content
        if delta:
            print(delta, end="", flush=True)
    """;

    private string CurlSnippet => $$"""
    curl {{UiBaseUrl}}/v1/chat/completions ^
      -H "Content-Type: application/json" ^
      -H "Authorization: Bearer {{KeyForSnippet}}" ^
      -d "{\"model\":\"local-model\",\"messages\":[{\"role\":\"user\",\"content\":\"Hello!\"}],\"stream\":true}"
    """;

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(KeyDisplay));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(RequestsText));
        OnPropertyChanged(nameof(AuthText));
        OnPropertyChanged(nameof(LanWarning));
        OnPropertyChanged(nameof(SnippetText));
        OnPropertyChanged(nameof(IsOpenCodeSelected));
        OnPropertyChanged(nameof(IsPythonSelected));
        OnPropertyChanged(nameof(IsCurlSelected));
    }

    public int SelectedSnippet
    {
        get => _selectedSnippet;
        set
        {
            if (Set(ref _selectedSnippet, value))
            {
                OnPropertyChanged(nameof(SnippetText));
                OnPropertyChanged(nameof(SnippetLanguage));
                OnPropertyChanged(nameof(IsOpenCodeSelected));
                OnPropertyChanged(nameof(IsPythonSelected));
                OnPropertyChanged(nameof(IsCurlSelected));
            }
            // Re-assert the tab check state after a click on the already active tab.
            OnPropertyChanged(nameof(SelectedSnippet));
        }
    }

    public bool IsOpenCodeSelected => SelectedSnippet == 0;
    public bool IsPythonSelected => SelectedSnippet == 1;
    public bool IsCurlSelected => SelectedSnippet == 2;

    // ---------------- commands ----------------

    public System.Windows.Input.ICommand StartCommand { get; }
    public System.Windows.Input.ICommand StopCommand { get; }
    public System.Windows.Input.ICommand RotateKeyCommand { get; }
    public System.Windows.Input.ICommand RefreshCommand { get; }
    public System.Windows.Input.ICommand CopyCommand { get; }
    public System.Windows.Input.ICommand SelectSnippetCommand { get; }

    private void RaiseCommands()
    {
        (StartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (StopCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (RotateKeyCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }

    // ---------------- lifecycle ----------------

    public async Task OnActivatedAsync()
    {
        IsActive = true;
        await RefreshAsync();
        _timer.Start();
    }

    public void OnDeactivated()
    {
        IsActive = false;
        _timer.Stop();
    }

    public void Dispose() => _timer.Stop();

    private async Task RefreshAsync()
    {
        await LoadStatusAsync();
        await LoadKeyAsync();
        var health = await _api.CheckHealthAsync();
        if (health?.Queue != null)
        {
            ActiveRequests = health.Queue.Active;
            WaitingRequests = health.Queue.Waiting;
        }
        OnPropertyChanged(nameof(BaseUrl));
        OnPropertyChanged(nameof(UiBaseUrl));
    }

    private async Task LoadStatusAsync()
    {
        var status = await _api.GetAsync<ServerStatusResponse>("/api/server/status");
        if (status != null)
        {
            IsRunning = status.Enabled;
            // While stopped the server reports stale defaults; do not overwrite the
            // port/LAN/auth choices the user is currently editing.
            if (status.Enabled)
            {
                Port = status.Port > 0 ? status.Port : Port;
                Lan = status.Lan;
                RequireKey = status.AuthRequired;
                _baseUrl = $"http://127.0.0.1:{status.Port}/v1";
                OnPropertyChanged(nameof(BaseUrl));
                OnPropertyChanged(nameof(UiBaseUrl));
            }
        }

        var health = await _api.CheckHealthAsync();
        if (health?.Queue != null)
        {
            ActiveRequests = health.Queue.Active;
            WaitingRequests = health.Queue.Waiting;
            OnPropertyChanged(nameof(RequestsText));
        }
        if (health?.UptimeSec is double seconds)
            UptimeText = TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss");
    }

    private async Task LoadKeyAsync()
    {
        var key = await _api.GetAsync<ApiKeyResponse>("/api/apikey");
        if (key != null && !string.IsNullOrWhiteSpace(key.Masked))
            MaskedKey = key.Masked;

        // The full key lives only on disk; load it so snippets are copy-ready and starting
        // the server reuses the existing key instead of silently rotating it.
        if (string.IsNullOrWhiteSpace(_fullKey))
        {
            _fullKey = ReadStoredKey();
            if (!string.IsNullOrWhiteSpace(_fullKey))
            {
                ControlApi.SetApiKey(_fullKey);
                OnPropertyChanged(nameof(HasFullKey));
                OnPropertyChanged(nameof(FullKeyDisplay));
                OnPropertyChanged(nameof(SnippetText));
            }
        }
    }

    private static string? ReadStoredKey()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LolikLLM", "apikey.txt");
            if (!File.Exists(path)) return null;
            var key = File.ReadAllText(path).Trim();
            return key.Length == 0 ? null : key;
        }
        catch
        {
            return null;
        }
    }

    private async Task StartAsync()
    {
        if (IsRunning) return;
        IsBusy = true;
        Status = null;
        try
        {
            string apiKey = "";
            if (RequireKey)
            {
                if (string.IsNullOrWhiteSpace(_fullKey)) _fullKey = ReadStoredKey();
                if (string.IsNullOrWhiteSpace(_fullKey))
                {
                    var generated = await _api.PostAsync<ApiKeyResponse>("/api/apikey/rotate");
                    _fullKey = generated?.ApiKey;
                    MaskedKey = generated?.Masked ?? MaskFromKey(_fullKey);
                    OnPropertyChanged(nameof(HasFullKey));
                    OnPropertyChanged(nameof(FullKeyDisplay));
                }
                if (!string.IsNullOrWhiteSpace(_fullKey)) ControlApi.SetApiKey(_fullKey);
                apiKey = _fullKey ?? "";
            }

            var ok = await _api.PostAsync("/api/server/start", new ServerStartRequest
            {
                Port = Port,
                Lan = Lan,
                ApiKey = apiKey
            });
            Status = ok ? L.F("server_started_on", Port) : L.T("server_start_failed");
            await LoadStatusAsync();
            _ctx.Settings.Current.ApiPort = Port;
            _ctx.Settings.Current.AllowLan = Lan;
            _ctx.Settings.Save();
            OnPropertyChanged(nameof(SnippetText));
        }
        catch (Exception ex)
        {
            Status = L.T("server_start_failed") + " " + ex.Message;
        }
        finally { IsBusy = false; }
    }

    private async Task StopAsync()
    {
        IsBusy = true;
        try
        {
            var ok = await _api.PostAsync("/api/server/stop");
            Status = ok ? L.T("server_stopped_status") : L.T("server_stop_failed");
            await LoadStatusAsync();
        }
        catch (Exception ex) { Status = ex.Message; }
        finally { IsBusy = false; }
    }

    private async Task RotateKeyAsync()
    {
        if (!DialogService.Confirm(L.T("rotate_key"), L.T("rotate_key_confirm"))) return;
        IsBusy = true;
        try
        {
            var key = await _api.PostAsync<ApiKeyResponse>("/api/apikey/rotate");
            if (key?.ApiKey != null)
            {
                _fullKey = key.ApiKey;
                ControlApi.SetApiKey(_fullKey);
                MaskedKey = string.IsNullOrWhiteSpace(key.Masked) ? MaskFromKey(_fullKey) : key.Masked;
                OnPropertyChanged(nameof(HasFullKey));
                OnPropertyChanged(nameof(FullKeyDisplay));
                OnPropertyChanged(nameof(SnippetText));
                Status = L.T("key_rotated");
            }
            else Status = L.T("key_rotate_failed");
        }
        catch (Exception ex) { Status = ex.Message; }
        finally { IsBusy = false; }
    }

    private static string MaskFromKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "";
        if (key.Length <= 12) return key[..Math.Min(4, key.Length)] + "…";
        return key[..8] + "…" + key[^4..];
    }

    private void Copy(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            Clipboard.SetText(text);
            Status = L.T("copied");
        }
        catch (Exception ex) { Status = ex.Message; }
    }
}
