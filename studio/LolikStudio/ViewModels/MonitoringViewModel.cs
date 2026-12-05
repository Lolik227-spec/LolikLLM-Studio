using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using LolikStudio.Infrastructure;
using LolikStudio.Models;
using LolikStudio.Services;

namespace LolikStudio.ViewModels;

public sealed class MetricCardViewModel : ObservableObject
{
    private string _valueText = "n/a";
    private string _secondaryText = "";
    private string _unit = "";

    public string TitleKey { get; init; } = "";
    public string Title => L.T(TitleKey);
    public string Unit { get => _unit; set => Set(ref _unit, value); }
    public string ValueText { get => _valueText; private set => Set(ref _valueText, value); }
    public string SecondaryText { get => _secondaryText; private set => Set(ref _secondaryText, value); }
    public ObservableCollection<double?> Values { get; } = new();
    public int MaxPoints { get; init; } = 120;

    public void Push(double? value, string formatted, string? secondary = null)
    {
        Values.Add(value);
        while (Values.Count > MaxPoints) Values.RemoveAt(0);
        ValueText = value is null ? "n/a" : formatted;
        SecondaryText = secondary ?? "";
    }

    public void Reset()
    {
        Values.Clear();
        ValueText = "n/a";
        SecondaryText = "";
    }

    public void RefreshLocalization() => OnPropertyChanged(nameof(Title));
}

public sealed class MonitoringViewModel : ObservableObject, IActivatable, IDisposable
{
    private readonly AppContext _ctx;
    private readonly ControlApi _api;
    private CancellationTokenSource? _cts;
    private bool _isLive;
    private string _connectionText = "";
    private string _lastUpdateText = "";
    private string _serverStatusText = "n/a";
    private SystemResponse? _system;
    private bool _isActive;

    public ObservableCollection<MetricCardViewModel> Cards { get; } = new();

    public MetricCardViewModel DecodeCard { get; }
    public MetricCardViewModel PrefillCard { get; }
    public MetricCardViewModel TtftCard { get; }
    public MetricCardViewModel VramCard { get; }
    public MetricCardViewModel VramSharedCard { get; }
    public MetricCardViewModel RamCard { get; }
    public MetricCardViewModel CommitCard { get; }
    public MetricCardViewModel CpuCard { get; }
    public MetricCardViewModel GpuCard { get; }
    public MetricCardViewModel TempCard { get; }
    public MetricCardViewModel CtxCard { get; }
    public MetricCardViewModel GenCard { get; }
    public MetricCardViewModel AcceptCard { get; }
    public MetricCardViewModel ExpertCard { get; }

    public MonitoringViewModel(AppContext ctx)
    {
        _ctx = ctx;
        _api = ctx.Api;

        DecodeCard = AddCard("metric_decode", "t/s");
        PrefillCard = AddCard("metric_prefill", "t/s");
        TtftCard = AddCard("metric_ttft", "ms");
        VramCard = AddCard("metric_vram_dedicated", "GB");
        VramSharedCard = AddCard("metric_vram_shared", "GB");
        RamCard = AddCard("metric_ram_working", "GB");
        CommitCard = AddCard("metric_commit", "GB");
        CpuCard = AddCard("metric_cpu", "%");
        GpuCard = AddCard("metric_gpu", "%");
        TempCard = AddCard("metric_gpu_temp", "°C");
        CtxCard = AddCard("metric_ctx_tokens", "tok");
        GenCard = AddCard("metric_gen_tokens", "tok");
        AcceptCard = AddCard("metric_accept_rate", "%");
        ExpertCard = AddCard("metric_expert_hit", "%");

        ToggleLiveCommand = new AsyncRelayCommand(ToggleLiveAsync);
        ResetCommand = new RelayCommand(Reset);

        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    private MetricCardViewModel AddCard(string key, string unit)
    {
        var card = new MetricCardViewModel { TitleKey = key, Unit = unit };
        Cards.Add(card);
        return card;
    }

    public System.Windows.Input.ICommand ToggleLiveCommand { get; }
    public System.Windows.Input.ICommand ResetCommand { get; }

    public bool IsLive
    {
        get => _isLive;
        private set
        {
            if (!Set(ref _isLive, value)) return;
            OnPropertyChanged(nameof(LiveButtonText));
            OnPropertyChanged(nameof(LiveIndicatorText));
        }
    }

    public string LiveButtonText => IsLive ? L.T("pause_live") : L.T("resume_live");
    public string LiveIndicatorText => IsLive ? L.T("live") : L.T("paused");
    public string ConnectionText { get => _connectionText; private set => Set(ref _connectionText, value); }
    public string LastUpdateText { get => _lastUpdateText; private set => Set(ref _lastUpdateText, value); }
    public string ServerStatusText { get => _serverStatusText; private set => Set(ref _serverStatusText, value); }
    public string GpuName => _system?.Gpu?.Name ?? "n/a";
    public string VramTotalText => _system?.Gpu == null ? "n/a" : Fmt.Mb(_system.Gpu.VramTotalMb);
    public string RamTotalText => _system?.Ram == null ? "n/a" : Fmt.Mb(_system.Ram.TotalMb);
    public string CpuName => _system?.Cpu?.Name ?? "n/a";

    public async Task OnActivatedAsync()
    {
        _isActive = true;
        _system = await _api.GetAsync<SystemResponse>("/api/system");
        OnPropertyChanged(nameof(GpuName));
        OnPropertyChanged(nameof(VramTotalText));
        OnPropertyChanged(nameof(RamTotalText));
        OnPropertyChanged(nameof(CpuName));
        if (!IsLive) await StartAsync();
    }

    public void OnDeactivated()
    {
        _isActive = false;
        Stop();
    }

    public void Dispose()
    {
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        Stop();
    }

    private async Task ToggleLiveAsync()
    {
        if (IsLive) Stop();
        else await StartAsync();
    }

    private void Reset()
    {
        foreach (var card in Cards) card.Reset();
        LastUpdateText = "";
        ServerStatusText = "n/a";
    }

    private async Task StartAsync()
    {
        Stop();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IsLive = true;
        ConnectionText = L.T("connecting");
        _ = RunAsync(ct);
        await Task.CompletedTask;
    }

    private void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
        IsLive = false;
        ConnectionText = L.T("paused");
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _api.StreamSseAsync("/api/metrics/stream", element =>
                {
                    Apply(element);
                    return Task.CompletedTask;
                }, ct);
                if (ct.IsCancellationRequested) break;
                ConnectionText = L.T("stream_closed");
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                ConnectionText = L.T("backend_offline") + " · " + L.T("retrying");
                Log.Warn("Metrics stream: " + ex.Message);
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(3000, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private void Apply(JsonElement element)
    {
        try
        {
            var p = JsonSerializer.Deserialize<MetricPoint>(element.GetRawText(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (p == null) return;

            ConnectionText = L.T("stream_live");
            LastUpdateText = p.Ts is null ? DateTime.Now.ToString("HH:mm:ss", CultureInfo.CurrentCulture)
                                          : p.Ts.Value.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture);
            ServerStatusText = p.ServerStatus ?? "n/a";

            DecodeCard.Push(p.DecodeTps, Fmt.Num(p.DecodeTps, 1));
            PrefillCard.Push(p.PrefillTps, Fmt.Num(p.PrefillTps, 1));
            TtftCard.Push(p.TtftMs, Fmt.Num(p.TtftMs, 0));
            VramCard.Push(p.VramDedicatedMb, p.VramDedicatedMb is null ? "n/a" : Fmt.Mb(p.VramDedicatedMb),
                _system?.Gpu?.VramTotalMb is double total ? LocalizationService.F("of_total", Fmt.Mb(total)) : "");
            VramSharedCard.Push(p.VramSharedMb, p.VramSharedMb is null ? "n/a" : Fmt.Mb(p.VramSharedMb));
            RamCard.Push(p.RamWorkingSetMb, p.RamWorkingSetMb is null ? "n/a" : Fmt.Mb(p.RamWorkingSetMb),
                _system?.Ram?.TotalMb is double ramTotal ? LocalizationService.F("of_total", Fmt.Mb(ramTotal)) : "");
            CommitCard.Push(p.CommitMb, p.CommitMb is null ? "n/a" : Fmt.Mb(p.CommitMb));
            CpuCard.Push(p.CpuPct, Fmt.Pct(p.CpuPct));
            GpuCard.Push(p.GpuPct, Fmt.Pct(p.GpuPct));
            TempCard.Push(p.GpuTempC, p.GpuTempC is null ? "n/a" : p.GpuTempC.Value.ToString("0", CultureInfo.CurrentCulture));
            CtxCard.Push(p.CtxTokens, p.CtxTokens is null ? "n/a" : p.CtxTokens.Value.ToString("N0", CultureInfo.CurrentCulture),
                p.CtxSize is > 0 ? LocalizationService.F("of_total_short", p.CtxSize.Value.ToString("N0", CultureInfo.CurrentCulture)) : "");
            GenCard.Push(p.GenTokens, p.GenTokens is null ? "n/a" : p.GenTokens.Value.ToString("N0", CultureInfo.CurrentCulture));
            AcceptCard.Push(p.AcceptRate, p.AcceptRate is null ? "n/a" : p.AcceptRate.Value.ToString("P0", CultureInfo.CurrentCulture));
            ExpertCard.Push(p.ExpertHitRate, p.ExpertHitRate is null ? "n/a" : p.ExpertHitRate.Value.ToString("P0", CultureInfo.CurrentCulture));
        }
        catch (JsonException ex)
        {
            Log.Warn("Bad metric payload: " + ex.Message);
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        foreach (var card in Cards) card.RefreshLocalization();
        OnPropertyChanged(nameof(LiveButtonText));
        OnPropertyChanged(nameof(LiveIndicatorText));
        OnPropertyChanged(nameof(ConnectionText));
        OnPropertyChanged(nameof(ServerStatusText));
    }

    public void RefreshLocalization()
    {
        foreach (var card in Cards) card.RefreshLocalization();
        OnPropertyChanged(nameof(LiveButtonText));
        OnPropertyChanged(nameof(LiveIndicatorText));
        OnPropertyChanged(nameof(ConnectionText));
        OnPropertyChanged(nameof(ServerStatusText));
        OnPropertyChanged(nameof(GpuName));
    }
}
