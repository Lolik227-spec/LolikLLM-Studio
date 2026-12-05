using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Threading;
using LolikStudio.Infrastructure;
using LolikStudio.Models;
using LolikStudio.Services;
using Microsoft.Win32;

namespace LolikStudio.ViewModels;

public sealed class ModelItemViewModel : ObservableObject
{
    private bool _isLoaded;
    private string? _activeMessage;

    public ModelDto Dto { get; }

    public ModelItemViewModel(ModelDto dto) => Dto = dto;

    public string Id => Dto.Id;
    public string Name => string.IsNullOrWhiteSpace(Dto.Name) ? Dto.Id : Dto.Name;
    public string Quant => string.IsNullOrWhiteSpace(Dto.Quant) ? "n/a" : Dto.Quant!;
    public string Arch => string.IsNullOrWhiteSpace(Dto.Arch) ? "n/a" : Dto.Arch!;
    public string License => string.IsNullOrWhiteSpace(Dto.License) ? "n/a" : Dto.License!;
    public string Source => string.IsNullOrWhiteSpace(Dto.Source) ? "n/a" : Dto.Source!;
    public string SizeText => Fmt.Size(Dto.SizeBytes);
    public string ContextText => Dto.ContextLength is null ? "n/a" : Dto.ContextLength.Value.ToString("N0", CultureInfo.CurrentCulture);
    public string MultimodalText => Dto.Multimodal ? L.T("yes") : L.T("no");
    public string PathText => string.IsNullOrWhiteSpace(Dto.Path) ? "n/a" : Dto.Path!;
    public bool Downloaded => Dto.Downloaded;
    public string DownloadedText => Dto.Downloaded ? L.T("downloaded") : L.T("not_downloaded");

    public string IntegrityText
    {
        get
        {
            if (!Dto.Downloaded) return L.T("integrity_missing_file");
            if (string.IsNullOrWhiteSpace(Dto.Sha256)) return "n/a";
            var sha = Dto.Sha256!;
            return sha.Length > 16 ? sha[..16] + "…" : sha;
        }
    }

    private double SizeGb => (Dto.SizeBytes ?? 0) / 1024.0 / 1024.0 / 1024.0;

    public string VramEstimateText
    {
        get
        {
            if (Dto.SizeBytes == null) return "n/a";
            double vram = SizeGb * 1.06 + 0.6 + (Dto.ContextLength ?? 8192) / 32768.0 * 0.8;
            return "≈ " + vram.ToString("0.0", CultureInfo.CurrentCulture) + " GB";
        }
    }

    public string RamEstimateText
    {
        get
        {
            if (Dto.SizeBytes == null) return "n/a";
            double ram = Math.Max(2.0, SizeGb * 0.3 + 1.5);
            return "≈ " + ram.ToString("0.0", CultureInfo.CurrentCulture) + " GB";
        }
    }

    public bool IsLoaded
    {
        get => _isLoaded;
        set { if (Set(ref _isLoaded, value)) OnPropertyChanged(nameof(LoadedText)); }
    }

    public string LoadedText => _isLoaded ? L.T("loaded") : L.T("not_loaded");

    public string? ActiveMessage
    {
        get => _activeMessage;
        set => Set(ref _activeMessage, value);
    }

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(MultimodalText));
        OnPropertyChanged(nameof(DownloadedText));
        OnPropertyChanged(nameof(IntegrityText));
        OnPropertyChanged(nameof(LoadedText));
    }
}

public sealed class DownloadRowViewModel : ObservableObject
{
    private DownloadItem _item;

    public DownloadRowViewModel(DownloadItem item) => _item = item;

    public string Id => _item.Id;
    public string FileName => string.IsNullOrWhiteSpace(_item.File) ? _item.Id : Path.GetFileName(_item.File);
    public long? Bytes => _item.Bytes;
    public long? TotalBytes => _item.TotalBytes;
    public string? State => _item.State;
    public double? Mbps => _item.Mbps;

    public double Percent => _item.TotalBytes is > 0
        ? Math.Clamp((_item.Bytes ?? 0) * 100.0 / _item.TotalBytes.Value, 0, 100)
        : 0;

    public string ProgressText => _item.TotalBytes is > 0
        ? $"{Fmt.Size(_item.Bytes)} / {Fmt.Size(_item.TotalBytes)} · {Percent:0}%"
        : $"{Fmt.Size(_item.Bytes)} / n/a";

    public string SpeedText => _item.State == "running" ? Fmt.Speed(_item.Mbps) : "";

    public string StateText => _item.State switch
    {
        "running" => L.T("dl_running"),
        "paused" => L.T("dl_paused"),
        "done" => L.T("dl_done"),
        "error" => L.T("dl_error"),
        _ => _item.State ?? "n/a"
    };

    public bool IsActive => _item.State is "running" or "paused";
    public bool IsRunning => _item.State == "running";
    public bool IsPaused => _item.State == "paused";

    public void Apply(DownloadItem item)
    {
        _item = item;
        OnPropertyChanged(nameof(Bytes));
        OnPropertyChanged(nameof(TotalBytes));
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(Mbps));
        OnPropertyChanged(nameof(Percent));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(SpeedText));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsPaused));
    }
}

public sealed class HfItemViewModel : ObservableObject
{
    private string _status = "";
    private double _percent;
    private bool _isBusy;

    public HfModelEntry Entry { get; }
    public event EventHandler? DownloadRequested;

    public HfItemViewModel(HfModelEntry entry)
    {
        Entry = entry;
        DownloadCommand = new RelayCommand(RequestDownload, () => !IsBusy);
    }

    public System.Windows.Input.ICommand DownloadCommand { get; }

    public string Id => Entry.Id;
    public string Name => string.IsNullOrWhiteSpace(Entry.Name) ? Entry.Id : Entry.Name;
    public string Quant => Entry.Quant ?? "n/a";
    public string Arch => Entry.Arch ?? "n/a";
    public string License => Entry.License ?? "n/a";
    public string SizeText => Fmt.Size(Entry.SizeBytes);
    public string ContextText => Entry.ContextLength is null ? "n/a" : Entry.ContextLength.Value.ToString("N0", CultureInfo.CurrentCulture);
    public string MultimodalText => Entry.Multimodal ? L.T("yes") : L.T("no");
    public string Url => Entry.Url;
    public string Note => Entry.Note ?? "";

    public string Status { get => _status; set => Set(ref _status, value); }
    public double Percent { get => _percent; set => Set(ref _percent, value); }
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (!Set(ref _isBusy, value)) return;
            (DownloadCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public void RequestDownload() => DownloadRequested?.Invoke(this, EventArgs.Empty);

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(MultimodalText));
    }
}

public sealed class ModelsViewModel : ObservableObject, IActivatable, IDisposable, ILocalizablePage
{
    private readonly AppContext _ctx;
    private readonly ControlApi _api;
    private readonly DispatcherTimer _downloadTimer;
    private string? _status;
    private bool _isBusy;
    private bool _isLoading;
    private HealthResponse? _health;
    private SystemResponse? _system;
    private bool _downloadRefreshDone;

    public ObservableCollection<ModelItemViewModel> Models { get; } = new();
    public ObservableCollection<HfItemViewModel> Catalog { get; } = new();
    public ObservableCollection<DownloadRowViewModel> Downloads { get; } = new();

    public ModelsViewModel(AppContext ctx)
    {
        _ctx = ctx;
        _api = ctx.Api;

        foreach (var entry in HfCatalog.Load())
        {
            var vm = new HfItemViewModel(entry);
            vm.DownloadRequested += async (_, _) => await StartDownloadAsync(vm);
            Catalog.Add(vm);
        }

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        ScanCommand = new AsyncRelayCommand(ScanAsync);
        LoadCommand = new AsyncRelayCommand(p => LoadAsync(p as ModelItemViewModel), _ => !IsBusy);
        UnloadCommand = new AsyncRelayCommand(UnloadAsync, () => !IsBusy);
        ImportCommand = new AsyncRelayCommand(ImportAsync, () => !IsBusy);
        PauseDownloadCommand = new AsyncRelayCommand(p => DownloadActionAsync(p as DownloadRowViewModel, "pause"));
        ResumeDownloadCommand = new AsyncRelayCommand(p => DownloadActionAsync(p as DownloadRowViewModel, "resume"));
        CancelDownloadCommand = new AsyncRelayCommand(p => DownloadActionAsync(p as DownloadRowViewModel, "cancel"));
        RefreshDownloadsCommand = new AsyncRelayCommand(PollDownloadsAsync);

        _downloadTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _downloadTimer.Tick += async (_, _) => await PollDownloadsAsync();

        _ctx.Models.Changed += (_, _) => RebuildModels();
    }

    public string? Status { get => _status; private set => Set(ref _status, value); }
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }
    public bool IsLoading { get => _isLoading; private set => Set(ref _isLoading, value); }
    public bool HasStatus => !string.IsNullOrWhiteSpace(_status);

    public bool BackendOnline => _api.IsOnline;
    public string BackendStatusText => _api.IsOnline ? L.T("status_online") : L.T("status_offline");

    public string LoadedModelName
    {
        get
        {
            var path = _health?.Llama?.ModelPath;
            if (string.IsNullOrWhiteSpace(path)) return L.T("no_model_loaded");
            return Path.GetFileName(path);
        }
    }

    public string LoadedContextText => _health?.Llama?.ContextSize is int c ? c.ToString("N0", CultureInfo.CurrentCulture) + " ctx" : "n/a";
    public string UptimeText => _health?.UptimeSec is double s ? TimeSpan.FromSeconds(s).ToString(@"hh\:mm\:ss") : "n/a";

    public string CpuText => _system?.Cpu == null
        ? "n/a"
        : $"{_system.Cpu.Name ?? "CPU"} · {_system.Cpu.Cores?.ToString() ?? "?"}C/{_system.Cpu.Threads?.ToString() ?? "?"}T";

    public string GpuText => _system?.Gpu == null
        ? "n/a"
        : $"{_system.Gpu.Name ?? "GPU"} · {Fmt.Mb(_system.Gpu.VramUsedMb)} / {Fmt.Mb(_system.Gpu.VramTotalMb)}";

    public string RamText => _system?.Ram == null
        ? "n/a"
        : $"{Fmt.Mb((_system.Ram.TotalMb ?? 0) - (_system.Ram.FreeMb ?? 0))} / {Fmt.Mb(_system.Ram.TotalMb)}";

    public string DiskText
    {
        get
        {
            if (_system?.Disks == null || _system.Disks.Count == 0) return "n/a";
            return string.Join("   ", _system.Disks.Where(d => d.Path != null)
                .Select(d => $"{d.Path} {d.FreeGb?.ToString("0.0", CultureInfo.CurrentCulture) ?? "n/a"} GB " + L.T("free_space")));
        }
    }

    public string ModelsDiskUsage
    {
        get
        {
            var total = Models.Where(m => m.Dto.Downloaded).Sum(m => m.Dto.SizeBytes ?? 0);
            return Fmt.Size(total);
        }
    }

    public string CatalogCountText => L.F("hf_catalog_count", Catalog.Count);

    public System.Windows.Input.ICommand RefreshCommand { get; }
    public System.Windows.Input.ICommand ScanCommand { get; }
    public System.Windows.Input.ICommand LoadCommand { get; }
    public System.Windows.Input.ICommand UnloadCommand { get; }
    public System.Windows.Input.ICommand ImportCommand { get; }
    public System.Windows.Input.ICommand PauseDownloadCommand { get; }
    public System.Windows.Input.ICommand ResumeDownloadCommand { get; }
    public System.Windows.Input.ICommand CancelDownloadCommand { get; }
    public System.Windows.Input.ICommand RefreshDownloadsCommand { get; }

    public async Task OnActivatedAsync()
    {
        if (Models.Count == 0) await RefreshAsync();
        else RebuildModels();
        await LoadSystemAsync();
        await PollDownloadsAsync(startTimerIfActive: true);
    }

    public void OnDeactivated() => _downloadTimer.Stop();

    public void Dispose() => _downloadTimer.Stop();

    private async Task RefreshAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        IsLoading = true;
        Status = null;
        try
        {
            await _ctx.Models.RefreshAsync();
            RebuildModels();
            if (!_api.IsOnline) Status = L.T("backend_offline_hint");
            else if (Models.Count == 0) Status = L.T("no_models_hint");
            await LoadSystemAsync();
            await LoadHealthAsync();
        }
        finally
        {
            IsBusy = false;
            IsLoading = false;
        }
    }

    private async Task ScanAsync()
    {
        IsBusy = true;
        Status = L.T("scanning");
        try
        {
            var resp = await _api.PostAsync<ModelsResponse>("/api/models/scan");
            if (resp?.Models == null)
            {
                Status = L.T("scan_failed");
                return;
            }
            await _ctx.Models.RefreshAsync();
            RebuildModels();
            Status = L.F("scan_done", resp.Models.Count);
        }
        catch (ControlApiException ex)
        {
            Status = ex.Message;
        }
        finally { IsBusy = false; }
    }

    private void RebuildModels()
    {
        var loadedPath = _health?.Llama?.ModelPath;
        var existing = Models.ToDictionary(m => m.Id);
        Models.Clear();
        foreach (var dto in _ctx.Models.Models)
        {
            var vm = new ModelItemViewModel(dto);
            if (existing.TryGetValue(dto.Id, out var old)) vm.ActiveMessage = old.ActiveMessage;
            vm.IsLoaded = _health?.Llama?.Running == true &&
                          (!string.IsNullOrEmpty(loadedPath) && !string.IsNullOrEmpty(dto.Path)
                              ? string.Equals(Path.GetFullPath(loadedPath), Path.GetFullPath(dto.Path), StringComparison.OrdinalIgnoreCase)
                              : false);
            Models.Add(vm);
        }
        OnPropertyChanged(nameof(ModelsDiskUsage));
        OnPropertyChanged(nameof(ModelCountText));
    }

    public string ModelCountText => Models.Count.ToString(CultureInfo.CurrentCulture);

    private async Task LoadHealthAsync()
    {
        _health = await _api.CheckHealthAsync();
        OnPropertyChanged(nameof(LoadedModelName));
        OnPropertyChanged(nameof(LoadedContextText));
        OnPropertyChanged(nameof(UptimeText));
        OnPropertyChanged(nameof(BackendOnline));
        OnPropertyChanged(nameof(BackendStatusText));
        RebuildModels();
    }

    private async Task LoadSystemAsync()
    {
        _system = await _api.GetAsync<SystemResponse>("/api/system");
        OnPropertyChanged(nameof(CpuText));
        OnPropertyChanged(nameof(GpuText));
        OnPropertyChanged(nameof(RamText));
        OnPropertyChanged(nameof(DiskText));
    }

    private async Task LoadAsync(ModelItemViewModel? model)
    {
        if (model == null) return;
        IsBusy = true;
        Status = L.F("loading_model", model.Name);
        try
        {
            var ok = await _ctx.Models.LoadAsync(model.Id);
            if (ok)
            {
                Status = L.F("model_loaded_status", model.Name);
                await LoadHealthAsync();
            }
            else Status = L.T("model_load_failed");
        }
        finally { IsBusy = false; }
    }

    private async Task UnloadAsync()
    {
        IsBusy = true;
        try
        {
            var ok = await _ctx.Models.UnloadAsync();
            Status = ok ? L.T("model_unloaded_status") : L.T("model_unload_failed");
            await LoadHealthAsync();
        }
        finally { IsBusy = false; }
    }

    private async Task ImportAsync()
    {
        var dlg = new OpenFileDialog { Title = L.T("import_gguf"), Filter = "GGUF model|*.gguf|All files|*.*" };
        if (dlg.ShowDialog() != true) return;
        IsBusy = true;
        Status = L.T("importing");
        try
        {
            var imported = await _ctx.Models.ImportAsync(dlg.FileName);
            Status = imported != null ? L.F("import_ok", imported.Name) : L.T("import_failed");
            RebuildModels();
            OnPropertyChanged(nameof(ModelsDiskUsage));
        }
        finally { IsBusy = false; }
    }

    private async Task StartDownloadAsync(HfItemViewModel item)
    {
        if (item.IsBusy) return;
        item.IsBusy = true;
        item.Status = L.T("dl_starting");
        try
        {
            var dest = Path.Combine(string.IsNullOrWhiteSpace(_ctx.Settings.Current.ModelDir)
                ? Path.Combine(Environment.CurrentDirectory, "models")
                : _ctx.Settings.Current.ModelDir, item.Entry.File);
            var resp = await _api.PostAsync<DownloadStartResponse>("/api/download", new DownloadStartRequest
            {
                Url = item.Entry.Url,
                Dest = dest,
                ExpectedBytes = item.Entry.SizeBytes,
                Sha256 = item.Entry.Sha256
            });
            if (resp == null)
            {
                item.Status = L.T("download_failed");
                item.IsBusy = false;
                return;
            }
            item.Status = L.T("dl_queued");
            _downloadRefreshDone = false;
            _downloadTimer.Start();
            await PollDownloadsAsync();
        }
        catch (ControlApiException ex)
        {
            item.Status = ex.Message;
            item.IsBusy = false;
            Log.Warn("Download start failed: " + ex.Message);
        }
    }

    private async Task DownloadActionAsync(DownloadRowViewModel? row, string action)
    {
        if (row == null) return;
        await _api.PostAsync($"/api/download/{row.Id}/{action}");
        await PollDownloadsAsync();
    }

    private async Task PollDownloadsAsync() => await PollDownloadsAsync(false);

    private async Task PollDownloadsAsync(bool startTimerIfActive)
    {
        var resp = await _api.GetAsync<DownloadsResponse>("/api/download");
        if (resp?.Items == null)
        {
            if (_downloadTimer.IsEnabled) _downloadTimer.Stop();
            return;
        }

        foreach (var item in resp.Items)
        {
            var row = Downloads.FirstOrDefault(d => d.Id == item.Id);
            if (row != null) row.Apply(item);
            else Downloads.Add(new DownloadRowViewModel(item));
        }

        // Mirror progress onto catalog rows.
        foreach (var hf in Catalog)
        {
            var match = resp.Items.FirstOrDefault(i =>
                i.File != null && i.File.EndsWith(hf.Entry.File, StringComparison.OrdinalIgnoreCase));
            if (match == null) continue;
            hf.Percent = match.TotalBytes is > 0 ? Math.Clamp((match.Bytes ?? 0) * 100.0 / match.TotalBytes.Value, 0, 100) : 0;
            hf.Status = match.State switch
            {
                "running" => $"{Fmt.Speed(match.Mbps)} · {hf.Percent:0}%",
                "paused" => L.T("dl_paused"),
                "done" => L.T("dl_done"),
                "error" => L.T("dl_error"),
                _ => match.State ?? ""
            };
            hf.IsBusy = match.State is "running" or "paused";
        }

        var active = resp.Items.Any(i => i.State is "running" or "paused");
        if (active || (startTimerIfActive && resp.Items.Count > 0)) _downloadTimer.Start();
        else
        {
            _downloadTimer.Stop();
            if (resp.Items.Any(i => i.State == "done") && !_downloadRefreshDone)
            {
                _downloadRefreshDone = true;
                await _ctx.Models.RefreshAsync();
                RebuildModels();
            }
        }
    }

    public void RefreshLocalization()
    {
        foreach (var m in Models) m.RefreshLocalization();
        foreach (var c in Catalog) c.RefreshLocalization();
        OnPropertyChanged(nameof(BackendStatusText));
        OnPropertyChanged(nameof(LoadedModelName));
        OnPropertyChanged(nameof(CatalogCountText));
    }
}
