using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using LolikStudio.Infrastructure;
using LolikStudio.Models;
using LolikStudio.Services;
using Microsoft.Win32;

namespace LolikStudio.ViewModels;

public sealed class ProfileItemViewModel : ObservableObject
{
    private bool _isBest;
    private bool _isActive;

    public ProfileDto Dto { get; }
    public event EventHandler? Edited;

    public ProfileItemViewModel(ProfileDto dto)
    {
        Dto = dto;
        Dto.Args ??= new ProfileArgs();
    }

    public string Id => Dto.Id;
    public string Name => string.IsNullOrWhiteSpace(Dto.Name) ? Dto.Id : Dto.Name;
    public string Mode => Dto.Mode ?? "n/a";
    public string ModelId => Dto.ModelId ?? "n/a";

    public MeasuredDto Measured => Dto.Measured ?? new MeasuredDto();
    public string DecodeText => Fmt.Tps(Measured.DecodeTps);
    public string PrefillText => Fmt.Tps(Measured.PrefillTps);
    public string TtftText => Measured.TtftMs is null ? "n/a" : Measured.TtftMs.Value.ToString("0", CultureInfo.CurrentCulture) + " ms";
    public string AcceptText => Measured.AcceptRate is null ? "n/a" : Measured.AcceptRate.Value.ToString("P0", CultureInfo.CurrentCulture);
    public string VramText => Fmt.Mb(Measured.PeakVramMb);

    public bool IsBest { get => _isBest; set => Set(ref _isBest, value); }
    public bool IsActive { get => _isActive; set { if (Set(ref _isActive, value)) OnPropertyChanged(nameof(ActiveText)); } }
    public string ActiveText => _isActive ? L.T("profile_active") : "";

    public string ArgsSummary
    {
        get
        {
            var a = Dto.Args!;
            var parts = new List<string>();
            if (a.NGpuLayers != null) parts.Add("nGpuLayers=" + a.NGpuLayers);
            if (a.NCpuMoe != null) parts.Add("nCpuMoe=" + a.NCpuMoe);
            if (a.Threads != null) parts.Add("threads=" + a.Threads);
            if (a.Batch != null) parts.Add("batch=" + a.Batch);
            if (a.ContextSize != null) parts.Add("ctx=" + a.ContextSize);
            if (!string.IsNullOrWhiteSpace(a.CacheTypeK)) parts.Add("K=" + a.CacheTypeK);
            if (!string.IsNullOrWhiteSpace(a.CacheTypeV)) parts.Add("V=" + a.CacheTypeV);
            if (!string.IsNullOrWhiteSpace(a.FlashAttn)) parts.Add("fa=" + a.FlashAttn);
            if (!string.IsNullOrWhiteSpace(a.SpecType)) parts.Add("spec=" + a.SpecType);
            if (a.ExpertCacheMb != null && a.ExpertCacheMb > 0) parts.Add("expertCache=" + a.ExpertCacheMb + "MB");
            return string.Join("  ·  ", parts);
        }
    }

    // Independent experimental switches.
    public bool FlashAttnOn
    {
        get => string.Equals(Dto.Args!.FlashAttn, "on", StringComparison.OrdinalIgnoreCase);
        set
        {
            Dto.Args!.FlashAttn = value ? "on" : "off";
            OnPropertyChanged(); OnPropertyChanged(nameof(ArgsSummary)); Edited?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool MmapOn
    {
        get => Dto.Args!.Mmap ?? true;
        set
        {
            Dto.Args!.Mmap = value;
            OnPropertyChanged(); OnPropertyChanged(nameof(ArgsSummary)); Edited?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool KvQuantized
    {
        get => string.Equals(Dto.Args!.CacheTypeK, "q8_0", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(Dto.Args!.CacheTypeV, "q8_0", StringComparison.OrdinalIgnoreCase);
        set
        {
            Dto.Args!.CacheTypeK = value ? "q8_0" : "f16";
            Dto.Args!.CacheTypeV = value ? "q8_0" : "f16";
            OnPropertyChanged(); OnPropertyChanged(nameof(ArgsSummary)); Edited?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool SpeculativeOn
    {
        get => !string.IsNullOrWhiteSpace(Dto.Args!.SpecType) &&
               !string.Equals(Dto.Args!.SpecType, "off", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(Dto.Args!.SpecType, "none", StringComparison.OrdinalIgnoreCase);
        set
        {
            Dto.Args!.SpecType = value ? "draft-dflash2" : "off";
            OnPropertyChanged(); OnPropertyChanged(nameof(ArgsSummary)); Edited?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool ExpertCacheOn
    {
        get => (Dto.Args!.ExpertCacheMb ?? 0) > 0;
        set
        {
            Dto.Args!.ExpertCacheMb = value ? 512 : 0;
            OnPropertyChanged(); OnPropertyChanged(nameof(ArgsSummary)); Edited?.Invoke(this, EventArgs.Empty);
        }
    }

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(ActiveText));
    }
}

public sealed class LabViewModel : ObservableObject, IActivatable, IDisposable, ILocalizablePage
{
    private readonly AppContext _ctx;
    private readonly ControlApi _api;
    private readonly DispatcherTimer _tuneTimer;
    private readonly DispatcherTimer _uiTimer;
    private ProfileItemViewModel? _selectedProfile;
    private ModelDto? _selectedModel;
    private bool _isBusy;
    private bool _autoTuneRunning;
    private string? _status;
    private string _phase = "";
    private double _progress;
    private double? _currentDecode;
    private double? _bestDecode;
    private string _bestProfileId = "";
    private string? _previousProfileId;
    private bool _stable = true, _balanced = true, _turbo = true, _experimental, _lowmem;
    private int _budgetSeconds = 90;
    private string _diagnosis = "";
    private double? _acceptRate;
    private double? _expertHitRate;
    private int _profileEdits;
    private int _trialIndex;
    private int _trialTotal;
    private CancellationTokenSource? _metricsCts;
    private bool _isActive;

    public ObservableCollection<ProfileItemViewModel> Profiles { get; } = new();
    public ObservableCollection<string> TuneLog { get; } = new();

    public LabViewModel(AppContext ctx)
    {
        _ctx = ctx;
        _api = ctx.Api;

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        ApplyCommand = new AsyncRelayCommand(p => ApplyAsync(p as ProfileItemViewModel), _ => !_isBusy);
        RevertCommand = new AsyncRelayCommand(RevertAsync, () => !string.IsNullOrWhiteSpace(_previousProfileId) && !_isBusy);
        StartAutoTuneCommand = new AsyncRelayCommand(StartAutoTuneAsync, () => !_isBusy && !AutoTuneRunning);
        CancelAutoTuneCommand = new AsyncRelayCommand(CancelAutoTuneAsync, () => AutoTuneRunning);
        SaveProfileCommand = new AsyncRelayCommand(SaveSelectedProfileAsync, () => SelectedProfile != null && !_isBusy);
        ExportProfileCommand = new AsyncRelayCommand(ExportProfileAsync, () => SelectedProfile != null);
        ImportProfileCommand = new AsyncRelayCommand(ImportProfileAsync, () => !_isBusy);

        _tuneTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _tuneTimer.Tick += async (_, _) => await PollAutoTuneAsync();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _uiTimer.Tick += (_, _) => PushMetricUi();

        _ctx.Models.Changed += (_, _) => SyncModel();
    }

    public ObservableCollection<ModelDto> Models => _ctx.Models.Models;

    public ProfileItemViewModel? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (!Set(ref _selectedProfile, value)) return;
            OnPropertyChanged(nameof(HasSelectedProfile));
            OnPropertyChanged(nameof(SelectedProfileSwitchesVisible));
            (SaveProfileCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (ExportProfileCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public ModelDto? SelectedModel
    {
        get => _selectedModel;
        set => Set(ref _selectedModel, value);
    }

    public bool HasSelectedProfile => _selectedProfile != null;
    public bool SelectedProfileSwitchesVisible => _selectedProfile != null;
    public bool IsBusy { get => _isBusy; private set { if (Set(ref _isBusy, value)) RaiseCommandStates(); } }
    public string? Status { get => _status; private set => Set(ref _status, value); }
    public bool HasProfiles => Profiles.Count > 0;
    public bool CanRevert => !string.IsNullOrWhiteSpace(_previousProfileId);
    public string PreviousProfileText => string.IsNullOrWhiteSpace(_previousProfileId)
        ? L.T("no_previous_profile")
        : L.F("previous_profile", _previousProfileId);

    public int BudgetSeconds { get => _budgetSeconds; set => Set(ref _budgetSeconds, value); }

    public bool ModeStable { get => _stable; set => Set(ref _stable, value); }
    public bool ModeBalanced { get => _balanced; set => Set(ref _balanced, value); }
    public bool ModeTurbo { get => _turbo; set => Set(ref _turbo, value); }
    public bool ModeExperimental { get => _experimental; set => Set(ref _experimental, value); }
    public bool ModeLowMem { get => _lowmem; set => Set(ref _lowmem, value); }

    public bool AutoTuneRunning
    {
        get => _autoTuneRunning;
        private set
        {
            if (!Set(ref _autoTuneRunning, value)) return;
            OnPropertyChanged(nameof(TuneButtonText));
            (StartAutoTuneCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (CancelAutoTuneCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public string TuneButtonText => AutoTuneRunning ? L.T("autotune_running") : L.T("autotune_start");
    public string PhaseText => string.IsNullOrWhiteSpace(_phase) ? "—" : _phase;
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public string TrialText => L.F("trial_progress", _trialIndex, _trialTotal);
    public string CurrentDecodeText => Fmt.Tps(_currentDecode);
    public string BestDecodeText => Fmt.Tps(_bestDecode);
    public string BestProfileText => string.IsNullOrWhiteSpace(_bestProfileId) ? "n/a" : _bestProfileId;
    public string AcceptRateText => _acceptRate is null ? "n/a" : _acceptRate.Value.ToString("P0", CultureInfo.CurrentCulture);
    public string ExpertHitText => _expertHitRate is null ? "n/a" : _expertHitRate.Value.ToString("P0", CultureInfo.CurrentCulture);
    public string DiagnosisText => string.IsNullOrWhiteSpace(_diagnosis) ? L.T("diag_insufficient") : _diagnosis;
    public string ProfileCountText => L.F("profiles_count", Profiles.Count);

    public bool HasProfileEdits => _profileEdits > 0;
    public string SaveProfileHint => _profileEdits > 0 ? L.T("profile_edits_pending") : L.T("profile_saved_hint");

    public System.Windows.Input.ICommand RefreshCommand { get; }
    public System.Windows.Input.ICommand ApplyCommand { get; }
    public System.Windows.Input.ICommand RevertCommand { get; }
    public System.Windows.Input.ICommand StartAutoTuneCommand { get; }
    public System.Windows.Input.ICommand CancelAutoTuneCommand { get; }
    public System.Windows.Input.ICommand SaveProfileCommand { get; }
    public System.Windows.Input.ICommand ExportProfileCommand { get; }
    public System.Windows.Input.ICommand ImportProfileCommand { get; }

    private void RaiseCommandStates()
    {
        (ApplyCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (RevertCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (StartAutoTuneCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (CancelAutoTuneCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (SaveProfileCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (ImportProfileCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }

    // ---------------- lifecycle ----------------

    public async Task OnActivatedAsync()
    {
        _isActive = true;
        if (Profiles.Count == 0) await RefreshAsync();
        if (SelectedProfile == null) SelectedProfile = Profiles.FirstOrDefault();
        SyncModel();
        StartMetrics();
    }

    public void OnDeactivated()
    {
        _isActive = false;
        _tuneTimer.Stop();
        StopMetrics();
    }

    public void Dispose()
    {
        _tuneTimer.Stop();
        StopMetrics();
    }

    private void SyncModel()
    {
        if (_selectedModel == null && _ctx.Models.Models.Count > 0)
            SelectedModel = _ctx.Models.Models[0];
    }

    private bool _refreshingProfiles;

    private async Task RefreshAsync()
    {
        if (_refreshingProfiles) return;
        _refreshingProfiles = true;
        IsBusy = true;
        Status = null;
        try
        {
            var resp = await _api.GetAsync<ProfilesResponse>("/api/profiles");
            var list = resp?.Profiles ?? new List<ProfileDto>();
            Profiles.Clear();
            foreach (var profile in list)
            {
                var vm = new ProfileItemViewModel(profile);
                vm.Edited += OnProfileEdited;
                Profiles.Add(vm);
            }
            ComputeBest();
            OnPropertyChanged(nameof(HasProfiles));
            OnPropertyChanged(nameof(ProfileCountText));
            if (_selectedProfile != null)
                SelectedProfile = Profiles.FirstOrDefault(p => p.Id == _selectedProfile.Id) ?? Profiles.FirstOrDefault();
            else SelectedProfile = Profiles.FirstOrDefault();

            if (list.Count == 0 && !_api.IsOnline) Status = L.T("backend_offline_hint");
        }
        finally
        {
            IsBusy = false;
            _refreshingProfiles = false;
            RaiseCommandStates();
        }
    }

    private void ComputeBest()
    {
        double best = 0;
        foreach (var p in Profiles)
        {
            p.IsBest = false;
            var d = p.Measured.DecodeTps ?? 0;
            if (d > best) best = d;
        }
        if (best <= 0) return;
        foreach (var p in Profiles)
            if (Math.Abs((p.Measured.DecodeTps ?? 0) - best) < 0.0001) p.IsBest = true;
    }

    private void OnProfileEdited(object? sender, EventArgs e)
    {
        _profileEdits++;
        OnPropertyChanged(nameof(HasProfileEdits));
        OnPropertyChanged(nameof(SaveProfileHint));
    }

    // ---------------- apply / revert ----------------

    private async Task ApplyAsync(ProfileItemViewModel? profile)
    {
        if (profile == null || _isBusy) return;
        IsBusy = true;
        Status = null;
        try
        {
            var ok = await _api.PostAsync($"/api/profiles/{Uri.EscapeDataString(profile.Id)}/activate");
            if (ok)
            {
                var previouslyActive = Profiles.FirstOrDefault(p => p.IsActive)?.Id;
                foreach (var p in Profiles) p.IsActive = p.Id == profile.Id;
                if (!string.IsNullOrWhiteSpace(profile.Dto.ModelId)) SelectedModel = _ctx.Models.Find(profile.Dto.ModelId) ?? SelectedModel;
                if (!string.IsNullOrWhiteSpace(previouslyActive) &&
                    !string.Equals(previouslyActive, profile.Id, StringComparison.OrdinalIgnoreCase))
                    _previousProfileId = previouslyActive;
                Status = L.F("profile_applied", profile.Name);
                OnPropertyChanged(nameof(PreviousProfileText));
                (RevertCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
            else Status = L.T("profile_apply_failed");
        }
        finally { IsBusy = false; }
    }

    private async Task RevertAsync()
    {
        if (string.IsNullOrWhiteSpace(_previousProfileId)) return;
        var previous = Profiles.FirstOrDefault(p => p.Id == _previousProfileId);
        if (previous == null) return;
        var target = previous;
        var old = SelectedProfile;
        _previousProfileId = old?.Id;
        await ApplyAsync(target);
    }

    // ---------------- autotune ----------------

    private async Task StartAutoTuneAsync()
    {
        if (AutoTuneRunning) return;
        var model = SelectedModel ?? _ctx.Models.Models.FirstOrDefault();
        if (model == null)
        {
            Status = L.T("select_model_first");
            return;
        }
        var modes = new List<string>();
        if (ModeStable) modes.Add("stable");
        if (ModeBalanced) modes.Add("balanced");
        if (ModeTurbo) modes.Add("turbo");
        if (ModeExperimental) modes.Add("experimental");
        if (ModeLowMem) modes.Add("lowmem");
        if (modes.Count == 0)
        {
            Status = L.T("select_mode_hint");
            return;
        }

        IsBusy = true;
        try
        {
            var ok = await _api.PostAsync("/api/autotune/start", new AutoTuneStartRequest
            {
                ModelId = model.Id,
                Modes = modes,
                BudgetShortSec = Math.Clamp(BudgetSeconds, 10, 3600)
            });
            if (!ok)
            {
                Status = L.T("autotune_start_failed");
                return;
            }
            TuneLog.Clear();
            AutoTuneRunning = true;
            Status = null;
            _tuneTimer.Start();
            await PollAutoTuneAsync();
        }
        catch (ControlApiException ex)
        {
            Status = ex.Message;
        }
        finally { IsBusy = false; }
    }

    private async Task CancelAutoTuneAsync()
    {
        await _api.PostAsync("/api/autotune/cancel");
        AutoTuneRunning = false;
        _tuneTimer.Stop();
        Status = L.T("autotune_cancelled");
        await RefreshAsync();
    }

    private bool _pollingTune;

    private async Task PollAutoTuneAsync()
    {
        if (_pollingTune) return;
        _pollingTune = true;
        try
        {
        var status = await _api.GetAsync<AutoTuneStatus>("/api/autotune/status");
        if (status == null)
        {
            _tuneTimer.Stop();
            return;
        }
        _phase = status.Phase ?? "";
        var total = status.TrialTotal ?? 0;
        var index = status.TrialIndex ?? 0;
        _trialTotal = total;
        _trialIndex = index;
        Progress = total > 0 ? Math.Clamp((double)index / total, 0, 1) : 0;
        _currentDecode = status.Current?.DecodeTps;
        _bestDecode = status.BestSoFar?.DecodeTps;
        _bestProfileId = status.BestSoFar?.ProfileId ?? "";
        OnPropertyChanged(nameof(PhaseText));
        OnPropertyChanged(nameof(TrialText));
        OnPropertyChanged(nameof(CurrentDecodeText));
        OnPropertyChanged(nameof(BestDecodeText));
        OnPropertyChanged(nameof(BestProfileText));

        if (status.Log != null)
        {
            foreach (var line in status.Log.Skip(TuneLog.Count))
            {
                TuneLog.Add(line);
                if (TuneLog.Count > 300) TuneLog.RemoveAt(0);
            }
        }

        var running = status.Running;
        if (AutoTuneRunning != running) AutoTuneRunning = running;
        if (!running)
        {
            _tuneTimer.Stop();
            Status = L.T("autotune_done");
            await RefreshAsync();
            if (!string.IsNullOrWhiteSpace(_bestProfileId))
                SelectedProfile = Profiles.FirstOrDefault(p => p.Id == _bestProfileId) ?? SelectedProfile;
        }
        }
        finally
        {
            _pollingTune = false;
        }
    }

    // ---------------- profile save / import / export ----------------

    private async Task SaveSelectedProfileAsync()
    {
        if (SelectedProfile == null) return;
        IsBusy = true;
        try
        {
            var ok = await _api.PutAsync($"/api/profiles/{Uri.EscapeDataString(SelectedProfile.Id)}", SelectedProfile.Dto);
            if (ok)
            {
                _profileEdits = 0;
                OnPropertyChanged(nameof(HasProfileEdits));
                OnPropertyChanged(nameof(SaveProfileHint));
                Status = L.T("profile_saved");
                await RefreshAsync();
            }
            else Status = L.T("profile_save_failed");
        }
        finally { IsBusy = false; }
    }

    private async Task ExportProfileAsync()
    {
        if (SelectedProfile == null) return;
        var dlg = new SaveFileDialog
        {
            Title = L.T("export_profile"),
            Filter = "Profile JSON|*.json",
            FileName = SelectedProfile.Id + ".profile.json"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            await File.WriteAllTextAsync(dlg.FileName, JsonSerializer.Serialize(SelectedProfile.Dto,
                new JsonSerializerOptions { WriteIndented = true }));
            Status = L.T("export_done");
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    private async Task ImportProfileAsync()
    {
        var dlg = new OpenFileDialog { Title = L.T("import_profile"), Filter = "Profile JSON|*.json|All files|*.*" };
        if (dlg.ShowDialog() != true) return;
        IsBusy = true;
        try
        {
            var json = await File.ReadAllTextAsync(dlg.FileName);
            var profile = JsonSerializer.Deserialize<ProfileDto>(json);
            if (profile == null || string.IsNullOrWhiteSpace(profile.Name))
            {
                Status = L.T("profile_import_invalid");
                return;
            }
            if (string.IsNullOrWhiteSpace(profile.Id)) profile.Id = Guid.NewGuid().ToString("N");
            var ok = await _api.PostAsync<ProfileDto>("/api/profiles", profile);
            Status = ok != null ? L.F("profile_imported", ok.Name) : L.T("profile_import_failed");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            Status = L.T("profile_import_invalid");
            Log.Error("Profile import failed", ex);
        }
        finally { IsBusy = false; }
    }

    // ---------------- live metrics for accept rate / diagnosis ----------------

    private void StartMetrics()
    {
        StopMetrics();
        _metricsCts = new CancellationTokenSource();
        var ct = _metricsCts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await _api.StreamSseAsync("/api/metrics/stream", element =>
                    {
                        try
                        {
                            var point = JsonSerializer.Deserialize<MetricPoint>(element.GetRawText(),
                                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                            if (point == null) return Task.CompletedTask;
                            _acceptRate = point.AcceptRate ?? _acceptRate;
                            _expertHitRate = point.ExpertHitRate ?? _expertHitRate;
                            var diag = Diagnose(point);
                            lock (_diagLock)
                            {
                                _pendingDiagnosis = diag;
                            }
                            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                            {
                                if (_isActive && !_uiTimer.IsEnabled) _uiTimer.Start();
                            });
                        }
                        catch (JsonException) { }
                        return Task.CompletedTask;
                    }, ct);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Log.Warn("Lab metrics stream unavailable: " + ex.Message);
                }
                try { await Task.Delay(3000, ct); }
                catch (OperationCanceledException) { break; }
            }
        }, ct);
    }

    private readonly object _diagLock = new();
    private string? _pendingDiagnosis;

    private void StopMetrics()
    {
        try { _metricsCts?.Cancel(); } catch { }
        _metricsCts?.Dispose();
        _metricsCts = null;
        _uiTimer.Stop();
    }

    private void PushMetricUi()
    {
        if (!_isActive) return;
        OnPropertyChanged(nameof(AcceptRateText));
        OnPropertyChanged(nameof(ExpertHitText));
        string? diag;
        lock (_diagLock) { diag = _pendingDiagnosis; }
        if (diag != null)
        {
            _diagnosis = diag;
            OnPropertyChanged(nameof(DiagnosisText));
        }
    }

    private string Diagnose(MetricPoint p)
    {
        if (p.DecodeTps == null && p.VramDedicatedMb == null) return L.T("diag_insufficient");

        if (p.CtxTokens != null && p.CtxSize is > 0 && p.CtxTokens >= p.CtxSize * 0.92)
            return L.T("diag_context");
        if (p.ExpertHitRate is double hit && hit < 0.6)
            return L.T("diag_moe");
        if (p.AcceptRate is double acc && acc < 0.4 && p.DecodeTps is > 0 && _selectedProfile?.SpeculativeOn == true)
            return L.T("diag_spec");
        if (p.GpuPct is double gpuPct && gpuPct < 25 && p.DecodeTps is > 0 && (p.CpuPct ?? 0) > 55)
            return L.T("diag_cpu");
        if (p.DecodeTps is > 0 && p.GpuPct is >= 25)
            return L.T("diag_ok");
        return L.T("diag_insufficient");
    }

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(TuneButtonText));
        OnPropertyChanged(nameof(PhaseText));
        OnPropertyChanged(nameof(TrialText));
        OnPropertyChanged(nameof(CurrentDecodeText));
        OnPropertyChanged(nameof(BestDecodeText));
        OnPropertyChanged(nameof(AcceptRateText));
        OnPropertyChanged(nameof(ExpertHitText));
        OnPropertyChanged(nameof(DiagnosisText));
        OnPropertyChanged(nameof(PreviousProfileText));
        OnPropertyChanged(nameof(ProfileCountText));
        OnPropertyChanged(nameof(SaveProfileHint));
        foreach (var p in Profiles) p.RefreshLocalization();
    }
}
