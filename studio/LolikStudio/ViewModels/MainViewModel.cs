using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Threading;
using LolikStudio.Infrastructure;
using LolikStudio.Models;
using LolikStudio.Services;

namespace LolikStudio.ViewModels;

public sealed class NavItem : ObservableObject
{
    private bool _isSelected;
    public string Key { get; init; } = "";
    public string TitleKey { get; init; } = "";
    public string SubtitleKey { get; init; } = "";
    public string Glyph { get; init; } = "";
    public string Title => L.T(TitleKey);
    public string Subtitle => L.T(SubtitleKey);
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Subtitle));
    }
}

/// <summary>One context option in the top-bar selector (Fast 8K … XXL 128K).</summary>
public sealed class ModeOptionViewModel : ObservableObject
{
    private bool _isSelectable = true;

    public string Id { get; init; } = "";
    public string ModeId { get; init; } = "";
    public string Family { get; init; } = "";
    public string Title { get; init; } = "";
    public string ModelId { get; init; } = "";
    public string ApiModelId { get; init; } = "";
    public int ContextSize { get; init; }
    public double? DecodeTps { get; init; }
    public bool IsExperimental { get; init; }
    public string Label { get; init; } = "";
    public string Caption { get; init; } = "";
    public string Display => string.IsNullOrWhiteSpace(Caption) ? Label : Label + " · " + Caption;

    public bool IsSelectable
    {
        get => _isSelectable;
        set
        {
            if (!Set(ref _isSelectable, value)) return;
            OnPropertyChanged(nameof(Display));
        }
    }

    public override string ToString() => Display;
}


public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly AppContext _ctx;
    private readonly ControlApi _api;
    private readonly DispatcherTimer _healthTimer;
    private readonly Dictionary<string, object> _pages = new();
    private NavItem? _selectedNav;
    private object? _currentPage;
    private bool _isBackendOnline;
    private string? _backendVersion;
    private string _backendStatusText = "";
    private bool _initialized;
    private bool _isBusy;
    private bool _windowVisible = true;

    private bool _hasModeData;
    private bool _isModeSwitching;
    private string? _modeSwitchText;
    private string? _modeErrorText;
    private string _selectedFamily = "turbo";
    private string? _activeModeId;
    private string? _activeApiModelId;
    private string? _activeModeTitle;
    private int? _activeModeContext;
    private string? _smartModeId;
    private string? _selectedTurboModeId = "turbo-balanced";
    private ModeOptionViewModel? _selectedContextOption;
    private CancellationTokenSource? _modeCts;
    private bool _modeCancelByUser;
    private bool _loadingModes;

    public MainViewModel(AppContext ctx)
    {
        _ctx = ctx;
        _api = ctx.Api;

        NavItems = new ObservableCollection<NavItem>
        {
            new() { Key = "chats", TitleKey = "nav_chats", SubtitleKey = "chats_subtitle", Glyph = "\uE8BD" },
            new() { Key = "models", TitleKey = "nav_models", SubtitleKey = "models_subtitle", Glyph = "\uE8F1" },
            new() { Key = "api", TitleKey = "nav_api", SubtitleKey = "local_api_subtitle", Glyph = "\uE774" },
            new() { Key = "lab", TitleKey = "nav_lab", SubtitleKey = "lab_subtitle", Glyph = "\uE9D2" },
            new() { Key = "monitoring", TitleKey = "nav_monitoring", SubtitleKey = "monitoring_subtitle", Glyph = "\uE9D9" },
            new() { Key = "benchmarks", TitleKey = "nav_benchmarks", SubtitleKey = "benchmarks_subtitle", Glyph = "\uE943" },
            new() { Key = "settings", TitleKey = "nav_settings", SubtitleKey = "settings_subtitle", Glyph = "\uE713" }
        };

        Chats = new ChatsViewModel(ctx);
        Models = new ModelsViewModel(ctx);
        LocalApi = new LocalApiViewModel(ctx);
        Lab = new LabViewModel(ctx);
        Monitoring = new MonitoringViewModel(ctx);
        Bench = new BenchViewModel(ctx);
        Settings = new SettingsViewModel(ctx);

        _pages["chats"] = Chats;
        _pages["models"] = Models;
        _pages["api"] = LocalApi;
        _pages["lab"] = Lab;
        _pages["monitoring"] = Monitoring;
        _pages["benchmarks"] = Bench;
        _pages["settings"] = Settings;

        SelectNavCommand = new RelayCommand(p =>
        {
            if (p is NavItem item) SelectedNav = item;
        });

        CancelModeSwitchCommand = new RelayCommand(_ => CancelModeSwitch());
        DismissModeErrorCommand = new RelayCommand(_ => ModeErrorText = null);

        _healthTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _healthTimer.Tick += async (_, _) => await PollHealthAsync(silent: true);

        _api.OnlineChanged += OnApiOnlineChanged;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        Chats.PropertyChanged += OnChatsPropertyChanged;

        BackendStatusText = L.T("status_checking");
    }

    public ObservableCollection<NavItem> NavItems { get; }
    public ChatsViewModel Chats { get; }
    public ModelsViewModel Models { get; }
    public LocalApiViewModel LocalApi { get; }
    public LabViewModel Lab { get; }
    public MonitoringViewModel Monitoring { get; }
    public BenchViewModel Bench { get; }
    public SettingsViewModel Settings { get; }

    public System.Windows.Input.ICommand SelectNavCommand { get; }
    public System.Windows.Input.ICommand CancelModeSwitchCommand { get; }
    public System.Windows.Input.ICommand DismissModeErrorCommand { get; }

    public ObservableCollection<ModeOptionViewModel> ContextOptions { get; } = new();

    public bool IsChatsPage => string.Equals(_selectedNav?.Key, "chats", StringComparison.Ordinal);

    public string HeaderTitle => IsChatsPage ? Chats.TitleText : CurrentTitle;
    public string HeaderSubtitle => IsChatsPage ? Chats.CurrentSubtitle : CurrentSubtitle;

    public NavItem? SelectedNav
    {
        get => _selectedNav;
        set
        {
            if (!Set(ref _selectedNav, value) || value == null) return;
            foreach (var item in NavItems) item.IsSelected = ReferenceEquals(item, value);
            SwitchPage(value);
        }
    }

    public object? CurrentPage
    {
        get => _currentPage;
        private set => Set(ref _currentPage, value);
    }

    public string CurrentTitle => _selectedNav?.Title ?? L.T("app_name");
    public string CurrentSubtitle => _selectedNav?.Subtitle ?? "";

    public bool IsBackendOnline
    {
        get => _isBackendOnline;
        private set
        {
            if (!Set(ref _isBackendOnline, value)) return;
            RaiseBackendText();
        }
    }

    public string BackendStatusText { get => _backendStatusText; private set => Set(ref _backendStatusText, value); }

    public string BackendVersionText => string.IsNullOrWhiteSpace(_backendVersion) ? "" : "v" + _backendVersion;
    public string AppVersion => AppVersionValue;
    public const string AppVersionValue = "1.0.1";
    public string FooterText => $"{L.T("app_name")} · {L.T("app_tagline")}";
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }

    // ---------------- Main mode / context selector ----------------

    public bool HasModeData
    {
        get => _hasModeData;
        private set
        {
            if (!Set(ref _hasModeData, value)) return;
            OnPropertyChanged(nameof(IsContextSelectorEnabled));
            OnPropertyChanged(nameof(CanSwitchMode));
        }
    }

    public bool IsModeSwitching
    {
        get => _isModeSwitching;
        private set
        {
            if (!Set(ref _isModeSwitching, value)) return;
            OnPropertyChanged(nameof(IsContextSelectorEnabled));
            OnPropertyChanged(nameof(CanSwitchMode));
        }
    }

    // Segments are only clickable when the backend exposes modes and no switch is in flight.
    public bool CanSwitchMode => HasModeData && !IsModeSwitching;

    public string? ModeSwitchText
    {
        get => _modeSwitchText;
        private set
        {
            if (!Set(ref _modeSwitchText, value)) return;
            OnPropertyChanged(nameof(HasModeSwitchStatus));
        }
    }
    public bool HasModeSwitchStatus => !string.IsNullOrWhiteSpace(_modeSwitchText);

    public string? ModeErrorText
    {
        get => _modeErrorText;
        private set
        {
            if (!Set(ref _modeErrorText, value)) return;
            OnPropertyChanged(nameof(HasModeError));
        }
    }

    public bool HasModeError => !string.IsNullOrWhiteSpace(_modeErrorText);

    public bool IsSmartSelected
    {
        get => _selectedFamily == "smart";
        set
        {
            if (!value) { OnPropertyChanged(); return; }
            RequestFamily("smart");
        }
    }

    public bool IsTurboSelected
    {
        get => _selectedFamily == "turbo";
        set
        {
            if (!value) { OnPropertyChanged(); return; }
            RequestFamily("turbo");
        }
    }

    public bool IsContextSelectorEnabled => HasModeData && _selectedFamily == "turbo" && !IsModeSwitching;

    public ModeOptionViewModel? SelectedContextOption
    {
        get => _selectedContextOption;
        set
        {
            var previous = _selectedContextOption;
            if (!Set(ref _selectedContextOption, value) || value == null) return;
            if (IsModeSwitching || !value.IsSelectable)
            {
                // Unavailable/experimental options stay visible but must not become the pending mode.
                _selectedContextOption = previous;
                OnPropertyChanged(nameof(SelectedContextOption));
                return;
            }
            _selectedTurboModeId = value.ModeId;
            _selectedFamily = "turbo";
            RaiseModeSelection();
            if (string.Equals(_activeModeId, value.ModeId, StringComparison.OrdinalIgnoreCase)) return;
            _ = ActivateModeAsync(value.ModeId, value.Label);
        }
    }

    public string ActiveModeSummary => string.IsNullOrWhiteSpace(_activeModeTitle)
        ? ""
        : (_activeModeContext is int ctx ? $"{_activeModeTitle} · {FormatContext(ctx)}" : _activeModeTitle);

    private void RequestFamily(string family)
    {
        if (string.Equals(_selectedFamily, family, StringComparison.OrdinalIgnoreCase))
        {
            RaiseModeSelection();
            return;
        }

        // Guard before mutating state so a click during a switch can't flip the highlight
        // while nothing is actually switched.
        if (!HasModeData || IsModeSwitching) return;

        _selectedFamily = family;
        RaiseModeSelection();

        var target = family == "smart" ? _smartModeId : _selectedTurboModeId;
        if (string.IsNullOrWhiteSpace(target)) return;
        if (string.Equals(target, _activeModeId, StringComparison.OrdinalIgnoreCase)) return;
        var label = family == "smart"
            ? L.T("mode_smart")
            : ContextOptions.FirstOrDefault(o => string.Equals(o.ModeId, target, StringComparison.OrdinalIgnoreCase))?.Label
              ?? L.T("mode_turbo");
        _ = ActivateModeAsync(target, label);
    }

    private void RaiseModeSelection()
    {
        OnPropertyChanged(nameof(IsSmartSelected));
        OnPropertyChanged(nameof(IsTurboSelected));
        OnPropertyChanged(nameof(IsContextSelectorEnabled));
    }

    public async Task LoadModesAsync(bool force = false)
    {
        if (_loadingModes || (IsModeSwitching && !force)) return;
        _loadingModes = true;
        try
        {
            var response = await _api.GetModesAsync();
            var modes = response?.Modes;
            if (modes == null || modes.Count == 0)
            {
                // The endpoint is still being implemented in parallel: keep the selector hidden,
                // never throw a modal error for a missing capability.
                if (!HasModeData) return;
                HasModeData = false;
                return;
            }

            HasModeData = true;
            ApplyModes(response!);
        }
        catch (Exception ex)
        {
            Log.Warn("Mode list failed: " + ex.Message);
        }
        finally
        {
            _loadingModes = false;
        }
    }

    private void ApplyModes(ModesResponse response)
    {
        var modes = response.Modes ?? new List<ModeDto>();
        var smart = modes.FirstOrDefault(m => string.Equals(m.Family, "smart", StringComparison.OrdinalIgnoreCase));
        var turboModes = modes
            .Where(m => string.Equals(m.Family, "turbo", StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.ContextSize ?? m.MaxContextSize ?? 0)
            .ToList();

        _smartModeId = smart?.Id;
        if (string.IsNullOrWhiteSpace(_smartModeId)) _smartModeId = "smart";

        var active = modes.FirstOrDefault(m =>
            string.Equals(m.Id, response.ActiveMode, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.ApiModelId, response.ActiveMode, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.ModelId, response.ActiveMode, StringComparison.OrdinalIgnoreCase));

        ContextOptions.Clear();
        foreach (var mode in turboModes)
        {
            var context = mode.ContextSize ?? mode.MaxContextSize ?? 0;
            var decode = mode.Measured?.DecodeTps;
            var measured = decode is > 0 ? decode.Value.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture) + " t/s" : L.T("n_a");
            var fitOk = mode.Fit?.Fits != false && mode.LaunchFit?.Fits != false;
            var selectable = mode.Enabled && mode.Available && fitOk;
            var caption = measured;
            if (mode.Experimental) caption += " · " + L.T("mode_experimental");
            if (!selectable) caption += " · " + L.T("mode_unavailable");

            ContextOptions.Add(new ModeOptionViewModel
            {
                Id = mode.Id,
                ModeId = mode.Id,
                Family = mode.Family ?? "turbo",
                Title = mode.Title ?? "",
                ModelId = mode.ModelId ?? "",
                ApiModelId = ModeApiId(mode),
                ContextSize = context,
                DecodeTps = decode,
                IsExperimental = mode.Experimental,
                Label = ContextLabel(context, mode),
                Caption = caption,
                IsSelectable = selectable
            });
        }

        var activeFamily = active?.Family ?? response.ActiveFamily ?? _selectedFamily;
        _selectedFamily = string.Equals(activeFamily, "smart", StringComparison.OrdinalIgnoreCase) ? "smart" : "turbo";
        if (active != null)
        {
            _activeModeId = active.Id;
            _activeApiModelId = ModeApiId(active);
        }
        _activeModeTitle = active?.Title ?? _activeModeTitle;
        _activeModeContext = active?.ContextSize ?? _activeModeContext;

        if (active != null && string.Equals(active.Family, "turbo", StringComparison.OrdinalIgnoreCase))
            _selectedTurboModeId = active.Id;

        var selected = ContextOptions.FirstOrDefault(o =>
                           string.Equals(o.ModeId, _activeModeId, StringComparison.OrdinalIgnoreCase)) ??
                       ContextOptions.FirstOrDefault(o =>
                           string.Equals(o.ModeId, _selectedTurboModeId, StringComparison.OrdinalIgnoreCase)) ??
                       ContextOptions.FirstOrDefault(o => o.IsSelectable) ??
                       ContextOptions.FirstOrDefault();

        _selectedContextOption = selected;
        OnPropertyChanged(nameof(SelectedContextOption));
        RaiseModeSelection();
        OnPropertyChanged(nameof(ActiveModeSummary));
        Chats.SetActiveMode(_activeModeTitle, _activeModeContext, _activeApiModelId);
        // Prefer the supervisor's verified per-mode state; fall back to the top-level flag.
        Chats.SetDraftState(
            active?.DraftActive ?? response.DraftActive,
            active?.DraftRequested ?? active?.DraftEnabled == true,
            active?.DraftReason ?? active?.Warning);
    }

    private static string ModeApiId(ModeDto? mode)
        => mode == null ? "" : (string.IsNullOrWhiteSpace(mode.ApiModelId) ? mode.ModelId ?? mode.Id : mode.ApiModelId);

    private static string ContextLabel(int context, ModeDto mode)
    {
        var name = context switch
        {
            <= 8192 => "Fast",
            <= 32768 => "Balanced",
            <= 65536 => "Long",
            _ => "XXL"
        };
        if (string.Equals(mode.Title, "Smart", StringComparison.OrdinalIgnoreCase)) name = "Smart";
        return FormatContext(context) is var ctx && !string.IsNullOrWhiteSpace(ctx) ? $"{name} {ctx}" : name;
    }

    private static string FormatContext(int context)
    {
        if (context <= 0) return "";
        if (context % 1024 == 0)
        {
            var k = context / 1024;
            return k >= 128 ? "128K" : k + "K";
        }
        return context.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
    }

    private async Task ActivateModeAsync(string modeId, string label)
    {
        if (IsModeSwitching) return;
        IsModeSwitching = true;
        ModeErrorText = null;
        ModeSwitchText = L.F("mode_loading", label);
        Chats.SetModeSwitchState(true, L.T("mode_switching_composer"));
        var cts = new CancellationTokenSource();
        // Hard bound so a stuck backend job can never leave the UI switching forever.
        cts.CancelAfter(TimeSpan.FromMinutes(15));
        _modeCancelByUser = false;
        _modeCts = cts;
        var refresh = true;
        var userCancelled = false;
        var timedOut = false;
        try
        {
            await _api.ActivateModeAsync(modeId, cts.Token);
            while (!cts.IsCancellationRequested)
            {
                await Task.Delay(650, cts.Token);
                var job = await _api.GetModeJobAsync(cts.Token);
                if (job == null) break;
                if (!string.IsNullOrWhiteSpace(job.Message)) ModeSwitchText = job.Message;
                else if (job.Percent is int pct) ModeSwitchText = L.F("mode_loading_percent", label, pct);
                if (!string.IsNullOrWhiteSpace(job.Error))
                    throw new ControlApiException(job.Error!, null, job.Error);
                if (!job.Running)
                {
                    if (job.Success == false)
                        throw new ControlApiException(job.Message ?? L.T("mode_switch_failed"), null, job.Message);
                    ModeSwitchText = null;
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            userCancelled = _modeCancelByUser;
            timedOut = !userCancelled;
            if (timedOut)
            {
                _ = _api.CancelModeSwitchAsync();
                ModeErrorText = L.T("mode_switch_failed");
                ModeSwitchText = null;
                Log.Warn("Mode switch timed out after 15 minutes.");
            }
            else
            {
                ModeSwitchText = L.T("mode_switch_cancelled");
            }
            refresh = true;
        }
        catch (Exception ex)
        {
            ModeErrorText = DescribeApiError(ex);
            ModeSwitchText = null;
            refresh = true;
            Log.Warn("Mode switch failed: " + ex.Message);
        }
        finally
        {
            IsModeSwitching = false;
            Chats.SetModeSwitchState(false, null);
            _modeCts?.Dispose();
            _modeCts = null;
        }

        if (refresh)
        {
            await LoadModesAsync(force: true);
            // When the backend restored the previous mode, reflect it in the selector instead of
            // leaving the optimistically selected segment highlighted. Keep the user-facing
            // cancellation text visible instead of wiping it the instant it appears.
            if (!userCancelled) ModeSwitchText = null;
        }

        // Read the supervisor-verified draft state after every switch; never infer it from the
        // selector, because a bad spec-type makes llama-server run without the draft silently.
        Chats.RefreshRuntimeState();
    }

    private void CancelModeSwitch()
    {
        if (!IsModeSwitching) return;
        _modeCancelByUser = true;
        ModeSwitchText = L.T("mode_switch_cancelling");
        try { _modeCts?.Cancel(); } catch (ObjectDisposedException) { }
        _ = _api.CancelModeSwitchAsync();
    }

    private static string DescribeApiError(Exception ex)
    {
        if (ex is ControlApiException api && !string.IsNullOrWhiteSpace(api.Body))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(api.Body);
                var root = doc.RootElement;
                foreach (var name in new[] { "error", "detail", "message", "title" })
                {
                    if (!root.TryGetProperty(name, out var value)) continue;
                    if (value.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        var text = value.GetString();
                        if (!string.IsNullOrWhiteSpace(text)) return text!;
                    }
                    if (value.ValueKind == System.Text.Json.JsonValueKind.Object &&
                        value.TryGetProperty("message", out var inner) &&
                        inner.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        var text = inner.GetString();
                        if (!string.IsNullOrWhiteSpace(text)) return text!;
                    }
                }
            }
            catch (System.Text.Json.JsonException) { }
        }

        return ex.Message;
    }

    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;
        IsBusy = true;
        try
        {
            // A desktop shortcut only starts the studio, so bring the backend up first
            // (or explain why it is offline) before the regular health polling begins.
            var backendReady = await EnsureBackendAsync();
            await PollHealthAsync(silent: backendReady);
            // Navigate immediately so the window is never blank while a slow/offline
            // backend is being probed; the model list arrives through ModelCatalog.Changed.
            SelectedNav = NavItems.First();
            _healthTimer.Start();
            try { await _ctx.Models.RefreshAsync(); } catch (Exception ex) { Log.Warn("Model refresh failed: " + ex.Message); }
            try { await LoadModesAsync(); } catch (Exception ex) { Log.Warn("Mode refresh failed: " + ex.Message); }
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Starts LolikBackend.exe when the configured backend is unreachable, waits for
    /// <c>/api/health</c> for up to 25 s, and reports progress through <see cref="BackendStatusText"/>.
    /// Never starts anything for a non-loopback backend URL and never blocks the UI thread.
    /// </summary>
    private async Task<bool> EnsureBackendAsync()
    {
        BackendStatusText = L.T("status_checking");
        if (await _api.CheckHealthAsync() != null) return true;

        if (!IsLoopbackBackend())
        {
            BackendStatusText = L.T("backend_offline_hint");
            return false;
        }

        var exe = BackendLauncher.Locate();
        if (exe == null)
        {
            BackendStatusText = L.T("backend_offline_hint");
            Log.Warn("LolikBackend.exe was not found; staying offline");
            return false;
        }

        BackendStatusText = L.T("starting_engine");
        if (!BackendLauncher.TryStart(exe, LaunchControlPort()))
        {
            BackendStatusText = L.T("backend_offline_hint");
            return false;
        }

        if (await BackendLauncher.WaitHealthyAsync(TimeSpan.FromSeconds(25)))
        {
            IsBackendOnline = true;
            return true;
        }

        BackendStatusText = L.T("backend_offline_hint");
        Log.Warn("The backend did not answer /api/health within 25 s");
        return false;
    }

    private bool IsLoopbackBackend()
    {
        if (!Uri.TryCreate(_api.BaseUrl, UriKind.Absolute, out var uri)) return true;
        return uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    private int LaunchControlPort()
    {
        if (Uri.TryCreate(_api.BaseUrl, UriKind.Absolute, out var uri) && uri.Port > 0) return uri.Port;
        return 8090;
    }

    private async Task PollHealthAsync(bool silent)
    {
        if (!silent && !_api.IsOnline) BackendStatusText = L.T("status_checking");
        try
        {
            var health = await _api.CheckHealthAsync();
            if (health == null)
            {
                IsBackendOnline = false;
                _backendVersion = null;
                OnPropertyChanged(nameof(BackendVersionText));
                return;
            }
            _backendVersion = health.Version;
            OnPropertyChanged(nameof(BackendVersionText));
            IsBackendOnline = true;
        }
        catch (Exception ex)
        {
            Log.Warn("Health poll failed: " + ex.Message);
            IsBackendOnline = false;
        }
    }

    private void OnApiOnlineChanged(object? sender, bool online)
    {
        if (!online) IsBackendOnline = false;
        else
        {
            if (!IsBackendOnline) IsBackendOnline = true;
            if (!HasModeData && !IsModeSwitching) _ = LoadModesAsync();
        }
    }

    private void RaiseBackendText()
    {
        BackendStatusText = IsBackendOnline ? L.T("status_online") : L.T("status_offline");
    }

    /// <summary>Stops the chat runtime poll while the window is minimized/hidden.</summary>
    public void SetWindowVisible(bool visible)
    {
        _windowVisible = visible;
        Chats.SetViewVisible(visible && IsChatsPage);
    }

    private void SwitchPage(NavItem nav)
    {
        if (_currentPage is IActivatable oldPage) oldPage.OnDeactivated();
        Chats.SetViewVisible(_windowVisible && string.Equals(nav.Key, "chats", StringComparison.Ordinal));
        CurrentPage = _pages.TryGetValue(nav.Key, out var page) ? page : null;
        OnPropertyChanged(nameof(CurrentTitle));
        OnPropertyChanged(nameof(CurrentSubtitle));
        OnPropertyChanged(nameof(IsChatsPage));
        OnPropertyChanged(nameof(HeaderTitle));
        OnPropertyChanged(nameof(HeaderSubtitle));
        if (page is IActivatable activatable)
        {
            _ = ActivatePageAsync(activatable, nav.Key);
        }
    }

    private async Task ActivatePageAsync(IActivatable page, string key)
    {
        try
        {
            await page.OnActivatedAsync();
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to activate page {key}", ex);
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        foreach (var nav in NavItems) nav.RefreshLocalization();
        OnPropertyChanged(nameof(CurrentTitle));
        OnPropertyChanged(nameof(CurrentSubtitle));
        OnPropertyChanged(nameof(HeaderTitle));
        OnPropertyChanged(nameof(HeaderSubtitle));
        OnPropertyChanged(nameof(FooterText));
        RaiseBackendText();

        foreach (var page in new object[] { Models, LocalApi, Lab, Monitoring, Bench, Settings })
        {
            if (page is ILocalizablePage loc)
            {
                try { loc.RefreshLocalization(); }
                catch (Exception ex) { Log.Warn("Localization refresh failed: " + ex.Message); }
            }
        }
        Chats.RefreshLocalization();
        Monitoring.RefreshLocalization();
    }

    private void OnChatsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!IsChatsPage) return;
        if (e.PropertyName is nameof(ChatsViewModel.TitleText) or nameof(ChatsViewModel.CurrentSubtitle))
        {
            OnPropertyChanged(nameof(HeaderTitle));
            OnPropertyChanged(nameof(HeaderSubtitle));
        }
    }

    public void Dispose()
    {
        _healthTimer.Stop();
        _api.OnlineChanged -= OnApiOnlineChanged;
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        Chats.PropertyChanged -= OnChatsPropertyChanged;
        try { _modeCts?.Cancel(); } catch (ObjectDisposedException) { }
        _modeCts?.Dispose();
        Chats.Dispose();
        Models.Dispose();
        LocalApi.Dispose();
        Lab.Dispose();
        Monitoring.Dispose();
        Bench.Dispose();
    }
}

