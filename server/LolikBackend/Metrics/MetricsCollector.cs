using System.Diagnostics;
using System.Text.Json;
using LolikBackend.Contracts;
using LolikBackend.Logging;
using LolikBackend.Storage;
using LolikBackend.Supervisor;

namespace LolikBackend.Metrics;

public sealed class RequestTiming
{
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
    public double? DecodeTps { get; set; }
    public double? PrefillTps { get; set; }
    public double? TtftMs { get; set; }
    public double? AcceptRate { get; set; }
    public long? PromptTokens { get; set; }
    public long? PredictedTokens { get; set; }
}

/// <summary>
/// One-second sampling loop: llama-server prometheus counters + /props, nvidia-smi,
/// and Windows process/memory counters. Publishes a single MetricSample per tick.
/// </summary>
public sealed class MetricsCollector : BackgroundService
{
    private readonly LlamaSupervisor _supervisor;
    private readonly GpuSampler _gpu;
    private readonly MetricsHub _hub;
    private readonly SettingsStore _settings;
    private readonly LogHub _log;
    private readonly RuntimeOptions _runtime;
    private readonly HttpClient _http;

    private readonly object _lock = new();
    private PromCounters? _previous;
    private RequestTiming? _lastRequest;
    private int? _propsCtx;
    private DateTime _propsFetched = DateTime.MinValue;
    private DateTime _lastGpuFetch = DateTime.MinValue;
    private GpuStatus _lastGpu = new();
    private (TimeSpan Cpu, DateTime At, int Pid)? _cpuPrev;
    private long _peakVramMb;
    private long? _lastVram;
    private int _lastPid;
    private int _consecutiveErrors;
    private DateTime? _startedAt;
    private string? _lastServerStatus;

    public MetricsCollector(
        LlamaSupervisor supervisor,
        GpuSampler gpu,
        MetricsHub hub,
        SettingsStore settings,
        LogHub log,
        RuntimeOptions runtime)
    {
        _supervisor = supervisor;
        _gpu = gpu;
        _hub = hub;
        _settings = settings;
        _log = log;
        _runtime = runtime;
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(800),
        })
        {
            Timeout = TimeSpan.FromSeconds(2),
        };
    }

    public MetricSample? LastSample { get; private set; }
    public RequestTiming? LastRequest { get { lock (_lock) return _lastRequest; } }

    public void RecordRequest(RequestTiming timing)
    {
        lock (_lock) _lastRequest = timing;
    }

    public long ResetPeakVram()
    {
        lock (_lock)
        {
            var peak = _peakVramMb;
            _peakVramMb = _lastVram ?? 0;
            return peak;
        }
    }

    public long PeakVramMb { get { lock (_lock) return _peakVramMb; } }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _startedAt = DateTime.UtcNow;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken).ConfigureAwait(false);
                _consecutiveErrors = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _consecutiveErrors++;
                if (_consecutiveErrors <= 3)
                    _log.Warn("backend", $"Metrics tick failed: {ex.Message}");
            }

            try { await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var running = _supervisor.IsRunning;
        var pid = _supervisor.Pid;
        var status = StatusFor(running);

        if (running && _startedAt is null) _startedAt = now;

        double? decode = null;
        long? genTokens = null;
        double? ctxTokens = null;
        double? requestsProcessing = null;
        int? ctxSize = null;

        if (running)
        {
            var metrics = await FetchMetricsAsync(ct).ConfigureAwait(false);
            if (metrics is not null)
            {
                var counters = ParseCounters(metrics);
                lock (_lock)
                {
                    if (_previous is { } prev && counters.PredictedTokens >= prev.PredictedTokens)
                    {
                        var dTok = counters.PredictedTokens - prev.PredictedTokens;
                        var dSec = counters.PredictedSeconds - prev.PredictedSeconds;
                        if (dTok > 0)
                        {
                            var wall = Math.Max(0.001, (now - prev.At).TotalSeconds);
                            decode = dSec > 0.0001 ? dTok / dSec : dTok / wall;
                            genTokens = (long)dTok;
                        }
                        else
                        {
                            decode = 0;
                            genTokens = 0;
                        }
                    }
                    else decode = 0;
                    counters.At = now;
                    _previous = counters;
                }

                if (counters.KvCacheTokens is { } kv) ctxTokens = kv;
                requestsProcessing = counters.RequestsProcessing;
            }

            if (now - _propsFetched > TimeSpan.FromSeconds(3))
            {
                _propsFetched = now;
                var ctx = await FetchPropsAsync(ct).ConfigureAwait(false);
                if (ctx is > 0) _propsCtx = ctx;
            }

            ctxSize = _propsCtx is > 0 ? _propsCtx : (_supervisor.ContextSize > 0 ? _supervisor.ContextSize : null);
            _lastPid = pid ?? 0;
        }
        else
        {
            lock (_lock)
            {
                _previous = null;
                _lastRequest = null;
            }
            _propsCtx = null;
            _propsFetched = DateTime.MinValue;
            _lastPid = 0;
        }

        // GPU every second, but don't let a slow nvidia-smi stall the whole tick.
        if (_runtime.TestMode)
        {
            _lastGpu = new GpuStatus();
        }
        else if (now - _lastGpuFetch > TimeSpan.FromSeconds(1))
        {
            _lastGpu = await _gpu.QueryAsync(ct).ConfigureAwait(false);
            _lastGpuFetch = now;
        }
        var gpu = _lastGpu;

        double? cpuPct = null;
        long? workingSet = null;
        if (running && pid is { } p)
        {
            try
            {
                using var process = Process.GetProcessById(p);
                workingSet = process.WorkingSet64 / (1024 * 1024);
                var cpuNow = process.TotalProcessorTime;
                lock (_lock)
                {
                    if (_cpuPrev is { } prev && prev.Pid == p)
                    {
                        var wall = Math.Max(0.001, (now - prev.At).TotalSeconds);
                        var used = Math.Max(0, (cpuNow - prev.Cpu).TotalSeconds);
                        cpuPct = Math.Clamp(used / wall / Math.Max(1, Environment.ProcessorCount) * 100.0, 0, 100);
                    }
                    _cpuPrev = (cpuNow, now, p);
                }
            }
            catch
            {
                // process disappeared between checks
            }
        }
        else
        {
            lock (_lock) _cpuPrev = null;
        }

        RequestTiming? last;
        lock (_lock) last = _lastRequest;

        var memory = NativeMethods.GetMemory();
        var sample = new MetricSample
        {
            Ts = now.ToString("O"),
            DecodeTps = decode,
            PrefillTps = last?.PrefillTps,
            TtftMs = last?.TtftMs,
            VramDedicatedMb = gpu.VramUsedMb,
            VramSharedMb = gpu.SharedMb,
            VramTotalMb = gpu.VramTotalMb,
            RamWorkingSetMb = workingSet,
            CommitMb = memory is { } m ? (long?)m.CommitMb : null,
            CpuPct = cpuPct,
            GpuPct = gpu.UtilPct,
            GpuTempC = gpu.TempC,
            CtxTokens = ctxTokens is { } c ? (int?)Math.Round(c) : null,
            CtxSize = ctxSize,
            GenTokens = genTokens,
            AcceptRate = last?.AcceptRate,
            ExpertHitRate = null,
            ServerStatus = status,
            RequestsProcessing = requestsProcessing,
        };

        if (gpu.VramUsedMb is { } vramUsed)
        {
            lock (_lock)
            {
                _lastVram = vramUsed;
                if (vramUsed > _peakVramMb) _peakVramMb = vramUsed;
            }
        }

        LastSample = sample;
        _hub.Publish(sample);

        if (_lastServerStatus != status)
        {
            _log.Info("backend", $"llama state: {status}");
            _lastServerStatus = status;
        }

        try { await _supervisor.CheckIdleAsync(ct).ConfigureAwait(false); }
        catch { }
    }

    private string StatusFor(bool running)
    {
        if (!running)
        {
            var state = _supervisor.State;
            return state is "error" ? "error" : "stopped";
        }
        return _supervisor.State switch
        {
            "ready" => "ready",
            "loading" => "loading",
            "error" => "error",
            _ => "loading",
        };
    }

    private async Task<string?> FetchMetricsAsync(CancellationToken ct)
    {
        try
        {
            var url = $"{_supervisor.BaseUrl}/metrics";
            return await _http.GetStringAsync(url, ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private async Task<int?> FetchPropsAsync(CancellationToken ct)
    {
        try
        {
            var url = $"{_supervisor.BaseUrl}/props";
            var text = await _http.GetStringAsync(url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;

            if (root.TryGetProperty("default_generation_settings", out var dgs) &&
                dgs.TryGetProperty("n_ctx", out var nctx) && nctx.TryGetInt32(out var value))
                return value;
            if (root.TryGetProperty("n_ctx", out var top) && top.TryGetInt32(out var topValue))
                return topValue;
        }
        catch
        {
            // not ready or unsupported
        }
        return null;
    }

    private static PromCounters ParseCounters(string text)
    {
        var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var space = line.LastIndexOf(' ');
            if (space <= 0) continue;
            var namePart = line[..space];
            var valuePart = line[(space + 1)..].Trim();
            var brace = namePart.IndexOf('{');
            var name = brace >= 0 ? namePart[..brace] : namePart;
            if (double.TryParse(valuePart, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var value))
            {
                // Sum duplicated label sets; llama.cpp counters are normally single-series.
                values[name] = values.TryGetValue(name, out var existing) ? existing + value : value;
            }
        }

        return new PromCounters
        {
            PredictedTokens = Find(values, "tokens_predicted_total", "predicted_tokens_total", "gen_tokens_total") ?? 0,
            PredictedSeconds = Find(values, "predicted_seconds_total", "tokens_predicted_seconds_total", "gen_seconds_total") ?? 0,
            PromptTokens = Find(values, "prompt_tokens_total") ?? 0,
            PromptSeconds = Find(values, "prompt_seconds_total", "prompt_tokens_seconds_total") ?? 0,
            KvCacheTokens = Find(values, "kv_cache_tokens", "kv_cache_used_cells"),
            RequestsProcessing = Find(values, "requests_processing", "requests_processing_total"),
        };
    }

    private static double? Find(Dictionary<string, double> values, params string[] suffixes)
    {
        foreach (var suffix in suffixes)
        {
            foreach (var kv in values)
            {
                if (kv.Key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return kv.Value;
            }
        }
        return null;
    }

    private sealed class PromCounters
    {
        public double PredictedTokens { get; set; }
        public double PredictedSeconds { get; set; }
        public double PromptTokens { get; set; }
        public double PromptSeconds { get; set; }
        public double? KvCacheTokens { get; set; }
        public double? RequestsProcessing { get; set; }
        public DateTime At { get; set; } = DateTime.UtcNow;
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}
