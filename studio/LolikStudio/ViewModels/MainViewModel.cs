using System.Collections.ObjectModel;
using System.Windows.Threading;
using LolikStudio.Infrastructure;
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

        _healthTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _healthTimer.Tick += async (_, _) => await PollHealthAsync(silent: true);

        _api.OnlineChanged += OnApiOnlineChanged;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;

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
    public string AppVersion => "1.0.0";
    public string FooterText => $"{L.T("app_name")} · {L.T("app_tagline")}";
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }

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
        else if (!IsBackendOnline) IsBackendOnline = true;
    }

    private void RaiseBackendText()
    {
        BackendStatusText = IsBackendOnline ? L.T("status_online") : L.T("status_offline");
    }

    private void SwitchPage(NavItem nav)
    {
        if (_currentPage is IActivatable oldPage) oldPage.OnDeactivated();
        CurrentPage = _pages.TryGetValue(nav.Key, out var page) ? page : null;
        OnPropertyChanged(nameof(CurrentTitle));
        OnPropertyChanged(nameof(CurrentSubtitle));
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

    public void Dispose()
    {
        _healthTimer.Stop();
        _api.OnlineChanged -= OnApiOnlineChanged;
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        Chats.Dispose();
        Models.Dispose();
        LocalApi.Dispose();
        Lab.Dispose();
        Monitoring.Dispose();
        Bench.Dispose();
    }
}
