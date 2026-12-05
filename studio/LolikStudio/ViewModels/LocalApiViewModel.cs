using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Threading;
using LolikStudio.Infrastructure;
using LolikStudio.Models;
using LolikStudio.Services;

namespace LolikStudio.ViewModels;

/// <summary>Static row for the OpenAI model-id table.</summary>
public sealed class ApiModelIdRow
{
    public ApiModelIdRow(string id, string description, string recommendedUse, bool experimental = false)
    {
        Id = id;
        Description = description;
        RecommendedUse = recommendedUse;
        Experimental = experimental;
    }

    public string Id { get; }
    public string Description { get; }
    public string RecommendedUse { get; }
    public bool Experimental { get; }
}

/// <summary>Static row for the endpoint table.</summary>
public sealed class ApiEndpointRow
{
    public ApiEndpointRow(string method, string path, string description, string? openUrl)
    {
        Method = method;
        Path = path;
        Description = description;
        OpenUrl = openUrl;
    }

    public string Method { get; }
    public string Path { get; }
    public string Description { get; }
    public string? OpenUrl { get; }
    public bool CanOpen => !string.IsNullOrWhiteSpace(OpenUrl);
    public bool IsPost => string.Equals(Method, "POST", StringComparison.OrdinalIgnoreCase);
}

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
    private bool _isTesting;
    private string _testerPrompt = "Reply with the single word OK.";
    private string? _testResult;
    private string? _testDetail;
    private bool _testOk;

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
        OpenUrlCommand = new RelayCommand(p => OpenUrl(p as string));
        TestCommand = new AsyncRelayCommand(TestAsync, () => !IsTesting);

        ModelIds = new List<ApiModelIdRow>
        {
            new("smart-35b", "35B-A3B MoE, 64K context, expert offload", "Best answer quality"),
            new("turbo-9b", "9B + DFlash draft, 8K context", "Lowest latency"),
            new("turbo-9b-balanced", "9B + DFlash draft, 32K context", "Daily coding default"),
            new("turbo-9b-long", "9B, 64K context, draft disabled", "Long documents"),
            new("turbo-9b-xxl", "9B, 128K launch context, Q4 KV cache", "Long-context experiments", experimental: true),
        };

        Endpoints = new List<ApiEndpointRow>
        {
            new("GET", "/v1/models", "List available model ids", OpenAiBaseUrl + "/models"),
            new("POST", "/v1/chat/completions", "OpenAI-compatible chat, streaming SSE", null),
            new("GET", "/api/health", "Backend health, queue and uptime", _api.BaseUrl + "/api/health"),
            new("GET", "/", "Service descriptor and ports", _api.BaseUrl + "/"),
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timer.Tick += async (_, _) => await LoadStatusAsync();

        _api.OnlineChanged += OnApiOnlineChanged;
    }

    private void OnApiOnlineChanged(object? sender, bool online)
    {
        var app = Application.Current;
        if (app?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(NotifyServerState);
            return;
        }
        NotifyServerState();
    }

    // ---------------- state ----------------

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (!Set(ref _isRunning, value)) return;
            OnPropertyChanged(nameof(StatusText));
            NotifyServerState();
            RaiseCommands();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(StatusText));
            RaiseCommands();
        }
    }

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

    public bool BackendOnline => _api.IsOnline;
    public bool IsServerOnline => _api.IsOnline && IsRunning;
    public string ServerPillText => !_api.IsOnline
        ? L.T("status_offline")
        : IsRunning ? L.T("status_online") : L.T("server_stopped");
    public string ServerPillCaption => _api.IsOnline ? "control API " + _api.BaseUrl : L.T("backend_offline_hint");

    public string BaseUrl => _baseUrl ?? $"http://127.0.0.1:{Port}/v1";
    public string UiBaseUrl => $"http://127.0.0.1:{Port}";
    public string OpenAiBaseUrl => _api.BaseUrl + "/v1";
    public string LanWarning => Lan ? L.T("lan_warning") : "";
    public string StatusText => IsBusy ? L.T("working") : IsRunning ? L.T("server_running") : L.T("server_stopped");
    public string RequestsText => L.F("requests_active", ActiveRequests, WaitingRequests);
    public string AuthText => RequireKey ? L.T("auth_on") : L.T("auth_off");

    public IReadOnlyList<ApiModelIdRow> ModelIds { get; }
    public IReadOnlyList<ApiEndpointRow> Endpoints { get; }

    public string SecurityNote =>
        "Loopback only by default. LAN exposure is off; when enabled it is gated by the API key. " +
        "No prompt or telemetry leaves this machine.";

    // ---------------- snippets ----------------

    public string SnippetText => SelectedSnippet switch
    {
        1 => PythonSnippet,
        2 => TypeScriptSnippet,
        _ => CurlSnippet
    };

    public string SnippetLanguage => SelectedSnippet switch
    {
        1 => "python",
        2 => "typescript",
        _ => "bash"
    };

    private string KeyForSnippet => !string.IsNullOrWhiteSpace(_fullKey) ? _fullKey! : "sk-lolik-…";

    private string TypeScriptSnippet => $$"""
    import OpenAI from "openai";

    const client = new OpenAI({
      baseURL: "{{OpenAiBaseUrl}}",
      apiKey: "{{KeyForSnippet}}",
    });

    const stream = await client.chat.completions.create({
      model: "turbo-9b-balanced",
      messages: [{ role: "user", content: "Hello!" }],
      stream: true,
    });

    for await (const chunk of stream) {
      process.stdout.write(chunk.choices[0]?.delta?.content ?? "");
    }
    """;

    private string PythonSnippet => $$"""
    from openai import OpenAI

    client = OpenAI(
        base_url="{{OpenAiBaseUrl}}",
        api_key="{{KeyForSnippet}}",
    )

    stream = client.chat.completions.create(
        model="turbo-9b-balanced",
        messages=[{"role": "user", "content": "Hello!"}],
        stream=True,
    )
    for chunk in stream:
        delta = chunk.choices[0].delta.content
        if delta:
            print(delta, end="", flush=True)
    """;

    private string CurlSnippet => $$"""
    curl {{OpenAiBaseUrl}}/chat/completions ^
      -H "Content-Type: application/json" ^
      -H "Authorization: Bearer {{KeyForSnippet}}" ^
      -d "{\"model\":\"turbo-9b-balanced\",\"messages\":[{\"role\":\"user\",\"content\":\"Hello!\"}],\"stream\":true}"
    """;

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(KeyDisplay));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(RequestsText));
        OnPropertyChanged(nameof(AuthText));
        OnPropertyChanged(nameof(LanWarning));
        OnPropertyChanged(nameof(SnippetText));
        OnPropertyChanged(nameof(SnippetLanguage));
        OnPropertyChanged(nameof(IsCurlSelected));
        OnPropertyChanged(nameof(IsPythonSelected));
        OnPropertyChanged(nameof(IsTypeScriptSelected));
        NotifyServerState();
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
                OnPropertyChanged(nameof(IsCurlSelected));
                OnPropertyChanged(nameof(IsPythonSelected));
                OnPropertyChanged(nameof(IsTypeScriptSelected));
            }
            // Re-assert the tab check state after a click on the already active tab.
            OnPropertyChanged(nameof(SelectedSnippet));
        }
    }

    public bool IsCurlSelected => SelectedSnippet == 0;
    public bool IsPythonSelected => SelectedSnippet == 1;
    public bool IsTypeScriptSelected => SelectedSnippet == 2;

    // ---------------- connection tester ----------------

    public string TesterPrompt { get => _testerPrompt; set => Set(ref _testerPrompt, value); }
    public bool IsTesting
    {
        get => _isTesting;
        private set
        {
            if (!Set(ref _isTesting, value)) return;
            OnPropertyChanged(nameof(TestButtonText));
            (TestCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public string? TestResult { get => _testResult; private set { if (Set(ref _testResult, value)) OnPropertyChanged(nameof(HasTestResult)); } }
    public bool HasTestResult => !string.IsNullOrWhiteSpace(_testResult);
    public string? TestDetail { get => _testDetail; private set => Set(ref _testDetail, value); }
    public bool TestOk { get => _testOk; private set => Set(ref _testOk, value); }
    public string TestButtonText => IsTesting ? L.T("testing") : "Send test request";

    private async Task TestAsync()
    {
        if (IsTesting) return;
        IsTesting = true;
        TestResult = null;
        TestDetail = null;
        TestOk = false;
        var sw = Stopwatch.StartNew();
        try
        {
            var models = await _api.GetAsync<V1ModelsResponse>("/v1/models");
            var ids = models?.Data?.Select(m => m.Id).Where(id => !string.IsNullOrWhiteSpace(id)).ToList() ?? new List<string?>();
            if (!_api.IsOnline || models == null)
            {
                sw.Stop();
                TestResult = $"{L.T("status_offline")} · {sw.ElapsedMilliseconds} ms";
                TestDetail = "The backend did not answer on " + _api.BaseUrl;
                return;
            }

            var modelId = ids.FirstOrDefault(id => string.Equals(id, "turbo-9b-balanced", StringComparison.OrdinalIgnoreCase))
                          ?? ids.FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(modelId) && !string.IsNullOrWhiteSpace(TesterPrompt))
            {
                await _api.PostAsync<JsonElement>("/v1/chat/completions", new
                {
                    model = modelId,
                    messages = new[] { new { role = "user", content = TesterPrompt } },
                    max_tokens = 16,
                    stream = false,
                });
            }

            sw.Stop();
            TestOk = true;
            TestResult = $"200 OK · {sw.ElapsedMilliseconds} ms · {ids.Count} models";
            TestDetail = string.IsNullOrWhiteSpace(modelId)
                ? "No model id was advertised."
                : $"answered by {modelId} · {OpenAiBaseUrl}";
        }
        catch (ControlApiException ex)
        {
            sw.Stop();
            var code = ex.Status is { } status ? ((int)status).ToString(CultureInfo.InvariantCulture) : "error";
            TestResult = $"{code} · {sw.ElapsedMilliseconds} ms";
            TestDetail = ex.Message;
        }
        catch (Exception ex)
        {
            sw.Stop();
            TestResult = $"error · {sw.ElapsedMilliseconds} ms";
            TestDetail = ex.Message;
        }
        finally
        {
            IsTesting = false;
            OnPropertyChanged(nameof(TestButtonText));
        }
    }

    // ---------------- commands ----------------

    public System.Windows.Input.ICommand StartCommand { get; }
    public System.Windows.Input.ICommand StopCommand { get; }
    public System.Windows.Input.ICommand RotateKeyCommand { get; }
    public System.Windows.Input.ICommand RefreshCommand { get; }
    public System.Windows.Input.ICommand CopyCommand { get; }
    public System.Windows.Input.ICommand SelectSnippetCommand { get; }
    public System.Windows.Input.ICommand OpenUrlCommand { get; }
    public System.Windows.Input.ICommand TestCommand { get; }

    private void RaiseCommands()
    {
        (StartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (StopCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (RotateKeyCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }

    private void NotifyServerState()
    {
        OnPropertyChanged(nameof(BackendOnline));
        OnPropertyChanged(nameof(IsServerOnline));
        OnPropertyChanged(nameof(ServerPillText));
        OnPropertyChanged(nameof(ServerPillCaption));
        OnPropertyChanged(nameof(OpenAiBaseUrl));
        OnPropertyChanged(nameof(SnippetText));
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

    public void Dispose()
    {
        _timer.Stop();
        _api.OnlineChanged -= OnApiOnlineChanged;
    }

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
        NotifyServerState();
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
        NotifyServerState();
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
            _fullKey = await ReadStoredKeyAsync();
            if (!string.IsNullOrWhiteSpace(_fullKey))
            {
                ControlApi.SetApiKey(_fullKey);
                OnPropertyChanged(nameof(HasFullKey));
                OnPropertyChanged(nameof(FullKeyDisplay));
                OnPropertyChanged(nameof(SnippetText));
            }
        }
    }

    private static async Task<string?> ReadStoredKeyAsync()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LolikLLM", "apikey.txt");
            if (!File.Exists(path)) return null;
            var key = (await File.ReadAllTextAsync(path)).Trim();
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
                if (string.IsNullOrWhiteSpace(_fullKey)) _fullKey = await ReadStoredKeyAsync();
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

    private void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Status = ex.Message;
            Log.Warn("Open URL failed: " + ex.Message);
        }
    }
}

// ---------------- data contracts for the connection tester ----------------

internal sealed class V1ModelsResponse
{
    [JsonPropertyName("data")] public List<V1ModelDto>? Data { get; set; }
}

internal sealed class V1ModelDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
}
