using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using LolikStudio.Infrastructure;
using LolikStudio.Models;
using LolikStudio.Services;
using Microsoft.Win32;

namespace LolikStudio.ViewModels;

public sealed class ModelItemViewModel : ObservableObject
{
    private static readonly Regex ParamsRegex =
        new(@"(\d+(?:\.\d+)?[Bb](?:-[A-Za-z]\d+[A-Za-z]*)?)", RegexOptions.Compiled);

    private bool _isLoaded;
    private string? _activeMessage;
    private double? _requiredVramMb;
    private double? _freeVramMb;
    private string? _modeId;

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
    public string ContextShortText => FormatContext(Dto.ContextLength);
    public string MultimodalText => Dto.Multimodal ? L.T("yes") : L.T("no");
    public string PathText => string.IsNullOrWhiteSpace(Dto.Path) ? "n/a" : Dto.Path!;
    public bool Downloaded => Dto.Downloaded;
    public string DownloadedText => Dto.Downloaded ? L.T("downloaded") : L.T("not_downloaded");

    /// <summary>"35B-A3B", "9B" … parsed from the display name, then the file name.</summary>
    public string ParamsText
    {
        get
        {
            var match = ParamsRegex.Match(Name);
            if (!match.Success && Dto.Path != null) match = ParamsRegex.Match(Path.GetFileName(Dto.Path));
            return match.Success ? match.Value.ToUpperInvariant() : "n/a";
        }
    }

    /// <summary>Family/params cell: architecture plus the parameter count when known.</summary>
    public string FamilyText => ParamsText == "n/a" ? Arch : $"{Arch} · {ParamsText}";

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

    /// <summary>Planner estimate when a mode was matched, otherwise the legacy file-size heuristic.</summary>
    public double EstimatedVramMb
    {
        get
        {
            if (_requiredVramMb is > 0) return _requiredVramMb.Value;
            if (Dto.SizeBytes == null) return 0;
            return SizeGb * 1024 * 1.06 + 614 + (Dto.ContextLength ?? 8192) / 32768.0 * 819;
        }
    }

    public string VramEstimateText
    {
        get
        {
            if (Dto.SizeBytes == null && _requiredVramMb is null) return "n/a";
            return "≈ " + FormatMb(EstimatedVramMb);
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
        set
        {
            if (!Set(ref _isLoaded, value)) return;
            OnPropertyChanged(nameof(LoadedText));
            OnPropertyChanged(nameof(StateText));
            OnPropertyChanged(nameof(StateKind));
            OnPropertyChanged(nameof(CanLoad));
        }
    }

    public string LoadedText => _isLoaded ? L.T("loaded") : L.T("not_loaded");

    public bool NeedsVram =>
        !IsLoaded && Downloaded && _freeVramMb is { } free && EstimatedVramMb > free;

    public bool CanLoad => Downloaded && !IsLoaded && !NeedsVram;

    public string StateText
    {
        get
        {
            if (IsLoaded) return L.T("loaded");
            if (!Downloaded) return "No file";
            if (NeedsVram) return "Needs " + FormatMb(EstimatedVramMb - (_freeVramMb ?? 0));
            return "Ready";
        }
    }

    public string StateKind => IsLoaded ? "loaded" : !Downloaded ? "muted" : NeedsVram ? "warn" : "ready";

    public string? ActiveMessage
    {
        get => _activeMessage;
        set => Set(ref _activeMessage, value);
    }

    public string? ModeId => _modeId;

    /// <summary>Applies the backend planner's estimate for the mode that owns this file.</summary>
    public void ApplyFit(double? requiredMb, double? freeMb, string? modeId)
    {
        _requiredVramMb = requiredMb;
        _freeVramMb = freeMb;
        _modeId = modeId;
        OnPropertyChanged(nameof(VramEstimateText));
        OnPropertyChanged(nameof(NeedsVram));
        OnPropertyChanged(nameof(CanLoad));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(StateKind));
    }

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(MultimodalText));
        OnPropertyChanged(nameof(DownloadedText));
        OnPropertyChanged(nameof(IntegrityText));
        OnPropertyChanged(nameof(LoadedText));
        OnPropertyChanged(nameof(StateText));
    }

    internal static string FormatContext(int? value)
    {
        if (value is null or <= 0) return "n/a";
        if (value.Value >= 1024 && value.Value % 1024 == 0)
            return (value.Value / 1024).ToString(CultureInfo.CurrentCulture) + "K";
        return value.Value.ToString("N0", CultureInfo.CurrentCulture);
    }

    internal static string FormatMb(double mb)
    {
        if (mb <= 0) return "n/a";
        return mb >= 1024
            ? (mb / 1024.0).ToString("0.0", CultureInfo.CurrentCulture) + " GB"
            : mb.ToString("0", CultureInfo.CurrentCulture) + " MB";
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
    public string ContextShortText => ModelItemViewModel.FormatContext(Entry.ContextLength);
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

/// <summary>One row of the Turbo variants table.</summary>
public sealed class ModeRowViewModel : ObservableObject
{
    public ModeViewDto Dto { get; }

    public ModeRowViewModel(ModeViewDto dto) => Dto = dto;

    public string Id => Dto.Id;
    public string Title => string.IsNullOrWhiteSpace(Dto.Title) ? Dto.Id : Dto.Title;
    public string ApiId => string.IsNullOrWhiteSpace(Dto.ApiModelId) ? Dto.Id : Dto.ApiModelId;
    public string ContextText => ModelItemViewModel.FormatContext(Dto.ContextSize);
    public string DecodeText => Number(Dto.Measured?.DecodeTps);
    public string PrefillText => Number(Dto.Measured?.PrefillTps);
    public string KvText => Dto.KvCacheType;

    public string DraftText => Dto.DraftEnabled ? "on" : Dto.DraftAvailable ? "off" : "—";

    public bool IsExperimental => Dto.Experimental;
    public bool IsDefault => Dto.IsDefault;
    public bool IsActive => Dto.Active;
    public bool IsLoaded => Dto.Loaded;

    public bool CanLoad => Dto.Enabled && Dto.Available && !Dto.Loaded && !Dto.Active;

    public string FitText
    {
        get
        {
            var fit = Dto.LaunchFit;
            if (fit?.Fits == true) return "fits";
            if (fit?.Fits == false)
            {
                if (fit.FreeMb is { } free)
                {
                    var missing = fit.RequiredMb - free;
                    if (missing > 0) return "needs " + ModelItemViewModel.FormatMb(missing);
                }
                return "no fit";
            }
            return "not evaluated";
        }
    }

    public string FitKind => Dto.LaunchFit?.Fits == true ? "ok" : Dto.LaunchFit?.Fits == false ? "warn" : "muted";

    public string FitToolTip
    {
        get
        {
            var fit = Dto.LaunchFit;
            var parts = new List<string>();
            if (fit is null) return Dto.Warning ?? "Planner did not evaluate this mode.";
            if (fit.RequiredMb > 0) parts.Add("planner: " + ModelItemViewModel.FormatMb(fit.RequiredMb) + " required");
            if (fit.EffectiveContext > 0) parts.Add("ctx " + ModelItemViewModel.FormatContext(fit.EffectiveContext));
            if (!string.IsNullOrWhiteSpace(fit.Reason)) parts.Add(fit.Reason!);
            if (!string.IsNullOrWhiteSpace(Dto.Warning)) parts.Add(Dto.Warning!);
            return string.Join(" · ", parts);
        }
    }

    public string ContextToolTip =>
        "max ctx " + ModelItemViewModel.FormatContext(Dto.MaxContextSize) +
        (Dto.SuggestedContext > 0 ? " · suggested " + ModelItemViewModel.FormatContext(Dto.SuggestedContext) : "");

    public string Warning => Dto.Warning ?? "";

    private static string Number(double? value) =>
        value is null ? "—" : value.Value.ToString("0.0", CultureInfo.CurrentCulture);
}

public sealed class ModelsViewModel : ObservableObject, IActivatable, IDisposable, ILocalizablePage
{
    private readonly AppContext _ctx;
    private readonly ControlApi _api;
    private readonly DispatcherTimer _downloadTimer;
    private readonly DispatcherTimer _runtimeTimer;
    private string? _status;
    private bool _isBusy;
    private bool _isLoading;
    private HealthResponse? _health;
    private SystemResponse? _system;
    private ModeListResponse? _modes;
    private MetricPoint? _metrics;
    private ProfileDto? _smartProfile;
    private bool _downloadRefreshDone;
    private bool _livePolling;

    public ObservableCollection<ModelItemViewModel> Models { get; } = new();
    public ObservableCollection<HfItemViewModel> Catalog { get; } = new();
    public ObservableCollection<DownloadRowViewModel> Downloads { get; } = new();
    public ObservableCollection<ModeRowViewModel> TurboModes { get; } = new();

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
        RevealCommand = new RelayCommand(p => Reveal((p as ModelItemViewModel)?.PathText));
        OpenModelFolderCommand = new RelayCommand(OpenModelFolder);
        ActivateModeCommand = new AsyncRelayCommand(p => ActivateModeAsync(p as ModeRowViewModel), _ => !IsBusy);

        _downloadTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _downloadTimer.Tick += async (_, _) => await PollDownloadsAsync();

        _runtimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _runtimeTimer.Tick += async (_, _) => await PollLiveAsync();

        _ctx.Models.Changed += (_, _) => RebuildModels();

        _api.OnlineChanged += OnApiOnlineChanged;
    }

    private void OnApiOnlineChanged(object? sender, bool online)
    {
        var app = Application.Current;
        if (app?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => NotifyRuntime());
            return;
        }
        NotifyRuntime();
    }

    public string? Status { get => _status; private set => Set(ref _status, value); }
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }
    public bool IsLoading { get => _isLoading; private set => Set(ref _isLoading, value); }
    public bool HasStatus => !string.IsNullOrWhiteSpace(_status);

    public bool BackendOnline => _api.IsOnline;
    public bool BackendOffline => !_api.IsOnline;
    public string BackendStatusText => _api.IsOnline ? L.T("status_online") : L.T("status_offline");

    // ---------------- runtime strip ----------------

    private ModeViewDto? ActiveMode =>
        _modes?.Modes?.FirstOrDefault(m => m.Active)
        ?? _modes?.Modes?.FirstOrDefault(m =>
            !string.IsNullOrWhiteSpace(m.Id) &&
            string.Equals(m.Id, _modes?.ActiveMode, StringComparison.OrdinalIgnoreCase));

    private ModeViewDto? SmartMode =>
        _modes?.Modes?.FirstOrDefault(m => string.Equals(m.Family, "smart", StringComparison.OrdinalIgnoreCase));

    public string ActiveModeTitle => ActiveMode?.Title ?? L.T("no_model_loaded");
    public string ActiveModeApiId => ActiveMode?.ApiModelId ?? (ActiveMode?.Id ?? "—");
    public string ActiveModeContextText => ActiveMode is null ? "—" : ModelItemViewModel.FormatContext(ActiveMode.ContextSize);

    public string ActiveModeMeta
    {
        get
        {
            var mode = ActiveMode;
            if (mode is null) return "Runtime not reported";
            var draft = mode.DraftEnabled ? "draft on" : mode.DraftAvailable ? "draft off" : "no draft";
            return $"{ActiveModeApiId} · {ModelItemViewModel.FormatContext(mode.ContextSize)} ctx · {mode.KvCacheType} KV · {draft}";
        }
    }

    public string LoadedFileName
    {
        get
        {
            var path = _health?.Llama?.ModelPath;
            return string.IsNullOrWhiteSpace(path) ? L.T("no_model_loaded") : Path.GetFileName(path);
        }
    }

    public string DecodeValueText => FormatRate(_metrics?.DecodeTps ?? ActiveMode?.Measured?.DecodeTps);
    public string PrefillCaption => "prefill " + FormatRate(_metrics?.PrefillTps ?? ActiveMode?.Measured?.PrefillTps);

    private double? VramTotalMb => _modes?.Vram?.TotalMb ?? _system?.Gpu?.VramTotalMb;
    private double? VramUsedMb => _modes?.Vram?.UsedMb ?? _system?.Gpu?.VramUsedMb;
    private double? VramFreeMb
    {
        get
        {
            if (_modes?.Vram?.FreeMb is { } free) return free;
            if (VramTotalMb is { } total && VramUsedMb is { } used) return Math.Max(0.0, total - used);
            return null;
        }
    }

    public string VramValueText => VramTotalMb is { } total
        ? $"{ModelItemViewModel.FormatMb(VramUsedMb ?? 0)} / {ModelItemViewModel.FormatMb(total)}"
        : "n/a";

    public string VramCaption
    {
        get
        {
            if (VramTotalMb is not { } total || total <= 0 || VramUsedMb is not { } used) return "not reported";
            return $"{used / total * 100:0}% allocated";
        }
    }

    public string VramFreeText => VramFreeMb is { } free ? ModelItemViewModel.FormatMb(free) + " free" : "—";
    public string VramFreeCaption => _system?.Gpu?.Name ?? "VRAM free";

    private static string FormatRate(double? value) =>
        value is null ? "—" : value.Value.ToString("0.0", CultureInfo.CurrentCulture) + " t/s";

    // ---------------- storage ----------------

    public string ModelRootText
    {
        get
        {
            var dir = _ctx.Settings.Current.ModelDir;
            return string.IsNullOrWhiteSpace(dir) ? Path.Combine(Environment.CurrentDirectory, "models") : dir;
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

    public string DiskFreeText
    {
        get
        {
            var disk = FindModelDisk();
            if (disk?.FreeGb is not { } free) return "Disk free: n/a";
            var letter = string.IsNullOrWhiteSpace(disk.Path) ? "" : " · " + disk.Path;
            return free.ToString("0.0", CultureInfo.CurrentCulture) + " GB free" + letter;
        }
    }

    private DiskInfo? FindModelDisk()
    {
        if (_system?.Disks == null) return null;
        var root = ModelRootText;
        var drive = Path.GetPathRoot(root) ?? "";
        return _system.Disks.FirstOrDefault(d =>
                   !string.IsNullOrWhiteSpace(d.Path) &&
                   string.Equals(Path.GetPathRoot(d.Path!) ?? d.Path, drive, StringComparison.OrdinalIgnoreCase))
               ?? _system.Disks.FirstOrDefault();
    }

    // ---------------- smart (35B) card ----------------

    public string SmartTitle => SmartMode?.Title ?? "Smart (35B)";
    public string SmartContextText => "Context " + ModelItemViewModel.FormatContext(SmartMode?.ContextSize ?? 65536);
    public string SmartKvText => (SmartMode?.KvCacheType ?? "q8_0") + " KV";
    public string SmartDecodeText => FormatRate(SmartMode?.Measured?.DecodeTps);
    public string SmartPrefillText => FormatRate(SmartMode?.Measured?.PrefillTps);
    public string SmartPeakVramText => SmartMode?.Measured?.PeakVramMb is { } peak
        ? ModelItemViewModel.FormatMb(peak) + " peak"
        : "not measured";

    public string SmartExpertText
    {
        get
        {
            var args = _smartProfile?.Args;
            if (args?.NCpuMoe is > 0)
                return $"{args.NCpuMoe} MoE experts offloaded to CPU" +
                       (args.Threads is > 0 ? $" · {args.Threads} threads" : "");
            return "MoE expert offload · no per-mode breakdown reported";
        }
    }

    // ---------------- live performance rail ----------------

    public string RailDecodeText => FormatRate(_metrics?.DecodeTps);
    public string RailPrefillText => FormatRate(_metrics?.PrefillTps);
    public string RailTtftText => _metrics?.TtftMs is { } ttft ? ttft.ToString("0", CultureInfo.CurrentCulture) + " ms" : "—";
    public string RailAcceptText => _metrics?.AcceptRate is { } accept ? (accept <= 1 ? accept * 100 : accept).ToString("0", CultureInfo.CurrentCulture) + "%" : "—";
    public bool HasLiveMetrics => _metrics != null && _api.IsOnline;

    // ---------------- commands ----------------

    public System.Windows.Input.ICommand RefreshCommand { get; }
    public System.Windows.Input.ICommand ScanCommand { get; }
    public System.Windows.Input.ICommand LoadCommand { get; }
    public System.Windows.Input.ICommand UnloadCommand { get; }
    public System.Windows.Input.ICommand ImportCommand { get; }
    public System.Windows.Input.ICommand PauseDownloadCommand { get; }
    public System.Windows.Input.ICommand ResumeDownloadCommand { get; }
    public System.Windows.Input.ICommand CancelDownloadCommand { get; }
    public System.Windows.Input.ICommand RefreshDownloadsCommand { get; }
    public System.Windows.Input.ICommand RevealCommand { get; }
    public System.Windows.Input.ICommand OpenModelFolderCommand { get; }
    public System.Windows.Input.ICommand ActivateModeCommand { get; }

    // ---------------- lifecycle ----------------

    public async Task OnActivatedAsync()
    {
        if (Models.Count == 0) await RefreshAsync();
        else RebuildModels();
        await LoadSystemAsync();
        await LoadHealthAsync();
        await LoadModesAsync();
        await LoadMetricsAsync();
        await PollDownloadsAsync(startTimerIfActive: true);
        _runtimeTimer.Start();
    }

    public void OnDeactivated()
    {
        _downloadTimer.Stop();
        _runtimeTimer.Stop();
    }

    public void Dispose()
    {
        _downloadTimer.Stop();
        _runtimeTimer.Stop();
        _api.OnlineChanged -= OnApiOnlineChanged;
    }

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
            await LoadModesAsync();
            await LoadMetricsAsync();
        }
        finally
        {
            IsBusy = false;
            IsLoading = false;
        }
    }

    private async Task PollLiveAsync()
    {
        if (_livePolling || IsBusy) return;
        _livePolling = true;
        try
        {
            await LoadHealthAsync();
            await LoadMetricsAsync();
        }
        finally { _livePolling = false; }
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
            await LoadModesAsync();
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

            var mode = FindModeForModel(dto);
            vm.ApplyFit(
                mode?.LaunchFit?.RequiredMb,
                mode?.LaunchFit?.FreeMb ?? VramFreeMb,
                mode?.Id);
            Models.Add(vm);
        }
        OnPropertyChanged(nameof(ModelsDiskUsage));
        OnPropertyChanged(nameof(ModelCountText));
        OnPropertyChanged(nameof(LoadedFileName));
    }

    /// <summary>Installed files are shared by several Turbo modes; prefer the active one, then Balanced.</summary>
    private ModeViewDto? FindModeForModel(ModelDto dto)
    {
        var modes = _modes?.Modes;
        if (modes == null || modes.Count == 0 || string.IsNullOrWhiteSpace(dto.Path)) return null;
        var sameFile = modes.Where(m =>
            !string.IsNullOrWhiteSpace(m.ModelPath) &&
            string.Equals(Path.GetFullPath(m.ModelPath), Path.GetFullPath(dto.Path!), StringComparison.OrdinalIgnoreCase)).ToList();
        if (sameFile.Count == 0) return null;
        return sameFile.FirstOrDefault(m => m.Active)
               ?? sameFile.FirstOrDefault(m => m.Id == "turbo-balanced")
               ?? sameFile[0];
    }

    public string ModelCountText => Models.Count.ToString(CultureInfo.CurrentCulture);
    public string CatalogCountText => L.F("hf_catalog_count", Catalog.Count);

    private async Task LoadHealthAsync()
    {
        var health = await _api.CheckHealthAsync();
        var changed = health is null
            ? _health?.Llama?.Running == true
            : _health is null
              || !string.Equals(health.Llama?.ModelPath, _health.Llama?.ModelPath, StringComparison.OrdinalIgnoreCase)
              || health.Llama?.Running != _health.Llama?.Running;
        _health = health;

        OnPropertyChanged(nameof(LoadedFileName));
        NotifyRuntime();
        if (changed) RebuildModels();
    }

    private async Task LoadSystemAsync()
    {
        _system = await _api.GetAsync<SystemResponse>("/api/system");
        OnPropertyChanged(nameof(CpuText));
        OnPropertyChanged(nameof(GpuText));
        OnPropertyChanged(nameof(RamText));
        OnPropertyChanged(nameof(DiskText));
        OnPropertyChanged(nameof(DiskFreeText));
        NotifyRuntime();
    }

    private async Task LoadModesAsync()
    {
        _modes = await _api.GetAsync<ModeListResponse>("/api/modes");
        TurboModes.Clear();
        if (_modes?.Modes != null)
            foreach (var mode in _modes.Modes) TurboModes.Add(new ModeRowViewModel(mode));

        if (_modes?.Modes != null)
        {
            var smart = SmartMode;
            var profile = await _api.GetAsync<ProfilesResponse>("/api/profiles");
            _smartProfile = profile?.Profiles?.FirstOrDefault(p =>
                (smart?.ProfileId != null && string.Equals(p.Id, smart.ProfileId, StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(p.Mode, "stable", StringComparison.OrdinalIgnoreCase));
        }

        NotifyRuntime();
        RebuildModels();
    }

    private async Task LoadMetricsAsync()
    {
        var metrics = await _api.GetAsync<MetricPoint>("/api/metrics");
        if (metrics != null) _metrics = metrics;
        NotifyRuntime();
    }

    private void NotifyRuntime()
    {
        OnPropertyChanged(nameof(BackendOnline));
        OnPropertyChanged(nameof(BackendOffline));
        OnPropertyChanged(nameof(BackendStatusText));
        OnPropertyChanged(nameof(ActiveModeTitle));
        OnPropertyChanged(nameof(ActiveModeApiId));
        OnPropertyChanged(nameof(ActiveModeContextText));
        OnPropertyChanged(nameof(ActiveModeMeta));
        OnPropertyChanged(nameof(DecodeValueText));
        OnPropertyChanged(nameof(PrefillCaption));
        OnPropertyChanged(nameof(VramValueText));
        OnPropertyChanged(nameof(VramCaption));
        OnPropertyChanged(nameof(VramFreeText));
        OnPropertyChanged(nameof(VramFreeCaption));
        OnPropertyChanged(nameof(SmartTitle));
        OnPropertyChanged(nameof(SmartContextText));
        OnPropertyChanged(nameof(SmartKvText));
        OnPropertyChanged(nameof(SmartDecodeText));
        OnPropertyChanged(nameof(SmartPrefillText));
        OnPropertyChanged(nameof(SmartPeakVramText));
        OnPropertyChanged(nameof(SmartExpertText));
        OnPropertyChanged(nameof(RailDecodeText));
        OnPropertyChanged(nameof(RailPrefillText));
        OnPropertyChanged(nameof(RailTtftText));
        OnPropertyChanged(nameof(RailAcceptText));
        OnPropertyChanged(nameof(HasLiveMetrics));
        OnPropertyChanged(nameof(DiskFreeText));
    }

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
                await LoadModesAsync();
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
            await LoadModesAsync();
        }
        finally { IsBusy = false; }
    }

    private async Task ActivateModeAsync(ModeRowViewModel? mode)
    {
        if (mode == null || !mode.CanLoad) return;
        IsBusy = true;
        Status = "Switching to " + mode.ApiId + "…";
        try
        {
            var started = await _api.PostAsync<ModeActivationDto>($"/api/modes/{Uri.EscapeDataString(mode.Id)}/activate");
            if (started == null)
            {
                Status = "Mode switch could not be started.";
                return;
            }

            for (var i = 0; i < 90; i++)
            {
                await Task.Delay(1000);
                var job = await _api.GetAsync<ModeJobDto>("/api/modes/job");
                if (job == null) break;
                if (!string.IsNullOrWhiteSpace(job.Message)) Status = job.Message;
                if (!job.Running)
                {
                    Status = job.Success == true
                        ? $"Mode {mode.ApiId} is active."
                        : job.Error ?? "Mode switch failed.";
                    break;
                }
            }

            await LoadHealthAsync();
            await LoadModesAsync();
            await LoadSystemAsync();
        }
        catch (ControlApiException ex)
        {
            Status = ex.Message;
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

    private void Reveal(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "n/a") return;
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false });
                return;
            }
            var folder = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            else
                Status = "Model file is not on disk.";
        }
        catch (Exception ex)
        {
            Status = ex.Message;
            Log.Warn("Reveal model failed: " + ex.Message);
        }
    }

    private void OpenModelFolder()
    {
        var dir = ModelRootText;
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Status = ex.Message;
            Log.Warn("Open models folder failed: " + ex.Message);
        }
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
        OnPropertyChanged(nameof(LoadedFileName));
        OnPropertyChanged(nameof(CatalogCountText));
        OnPropertyChanged(nameof(ActiveModeTitle));
    }
}

// ---------------- data contracts for /api/modes (GUI-local) ----------------

internal sealed class ModeListResponse
{
    [JsonPropertyName("activeMode")] public string? ActiveMode { get; set; }
    [JsonPropertyName("activeFamily")] public string? ActiveFamily { get; set; }
    [JsonPropertyName("modes")] public List<ModeViewDto>? Modes { get; set; }
    [JsonPropertyName("vram")] public ModeVramDto? Vram { get; set; }
}

internal sealed class ModeVramDto
{
    [JsonPropertyName("totalMb")] public double? TotalMb { get; set; }
    [JsonPropertyName("usedMb")] public double? UsedMb { get; set; }
    [JsonPropertyName("freeMb")] public double? FreeMb { get; set; }
}

public sealed class ModeViewDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("family")] public string Family { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("modelId")] public string ModelId { get; set; } = "";
    [JsonPropertyName("apiModelId")] public string ApiModelId { get; set; } = "";
    [JsonPropertyName("profileId")] public string ProfileId { get; set; } = "";
    [JsonPropertyName("modelPath")] public string ModelPath { get; set; } = "";
    [JsonPropertyName("loaded")] public bool Loaded { get; set; }
    [JsonPropertyName("active")] public bool Active { get; set; }
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("available")] public bool Available { get; set; }
    [JsonPropertyName("experimental")] public bool Experimental { get; set; }
    [JsonPropertyName("isDefault")] public bool IsDefault { get; set; }
    [JsonPropertyName("modelExists")] public bool ModelExists { get; set; }
    [JsonPropertyName("contextSize")] public int ContextSize { get; set; }
    [JsonPropertyName("maxContextSize")] public int MaxContextSize { get; set; }
    [JsonPropertyName("suggestedContext")] public int SuggestedContext { get; set; }
    [JsonPropertyName("kvCacheType")] public string KvCacheType { get; set; } = "q8_0";
    [JsonPropertyName("draftEnabled")] public bool DraftEnabled { get; set; }
    [JsonPropertyName("draftAvailable")] public bool DraftAvailable { get; set; }
    [JsonPropertyName("measured")] public MeasuredDto? Measured { get; set; }
    [JsonPropertyName("fit")] public ModeFitDto? Fit { get; set; }
    [JsonPropertyName("launchFit")] public ModeFitDto? LaunchFit { get; set; }
    [JsonPropertyName("warning")] public string? Warning { get; set; }
}

public sealed class ModeFitDto
{
    [JsonPropertyName("fits")] public bool? Fits { get; set; }
    [JsonPropertyName("freeMb")] public double? FreeMb { get; set; }
    [JsonPropertyName("requiredMb")] public double RequiredMb { get; set; }
    [JsonPropertyName("draftEnabled")] public bool DraftEnabled { get; set; }
    [JsonPropertyName("effectiveContext")] public int EffectiveContext { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("suggestedContext")] public int SuggestedContext { get; set; }
    [JsonPropertyName("contextReduced")] public bool ContextReduced { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
}

internal sealed class ModeActivationDto
{
    [JsonPropertyName("jobId")] public string? JobId { get; set; }
    [JsonPropertyName("modeId")] public string? ModeId { get; set; }
    [JsonPropertyName("phase")] public string? Phase { get; set; }
    [JsonPropertyName("statusUrl")] public string? StatusUrl { get; set; }
}

internal sealed class ModeJobDto
{
    [JsonPropertyName("phase")] public string? Phase { get; set; }
    [JsonPropertyName("percent")] public int Percent { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("success")] public bool? Success { get; set; }
    [JsonPropertyName("running")] public bool Running { get; set; }
}
