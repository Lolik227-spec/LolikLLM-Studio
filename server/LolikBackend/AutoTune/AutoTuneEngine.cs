using LolikBackend.Contracts;
using LolikBackend.Logging;
using LolikBackend.Metrics;
using LolikBackend.Storage;
using LolikBackend.Supervisor;

namespace LolikBackend.AutoTune;

public sealed class AutoTuneTrialDto
{
    public string ProfileId { get; set; } = "";
    public string Mode { get; set; } = "";
    public string Description { get; set; } = "";
    public double? DecodeTps { get; set; }
}

public sealed class AutoTuneStatusDto
{
    public bool Running { get; set; }
    public string Phase { get; set; } = "idle";
    public int TrialIndex { get; set; }
    public int TrialTotal { get; set; }
    public AutoTuneTrialDto? Current { get; set; }
    public AutoTuneTrialDto? BestSoFar { get; set; }
    public List<string> Log { get; set; } = new();
    public string? Error { get; set; }
    public string? ModelId { get; set; }
    public double ElapsedSec { get; set; }
    public int BudgetSec { get; set; }
}

public sealed class AutoTuneEngine
{
    private static readonly string[] AllowedModes = { "stable", "balanced", "turbo", "experimental", "lowmem" };

    private readonly object _lock = new();
    private readonly LlamaSupervisor _supervisor;
    private readonly TrialHarness _harness;
    private readonly ModelCatalog _models;
    private readonly ProfileStore _profiles;
    private readonly GpuSampler _gpu;
    private readonly LogHub _log;

    private bool _running;
    private bool _starting;
    private CancellationTokenSource? _cts;
    private AutoTuneStatusDto _status = new();
    private DateTime _startedAt;
    private int _budgetSec;

    public AutoTuneEngine(
        LlamaSupervisor supervisor,
        TrialHarness harness,
        ModelCatalog models,
        ProfileStore profiles,
        GpuSampler gpu,
        LogHub log)
    {
        _supervisor = supervisor;
        _harness = harness;
        _models = models;
        _profiles = profiles;
        _gpu = gpu;
        _log = log;
    }

    public async Task<AutoTuneStatusDto> StartAsync(AutoTuneStartRequest request, CancellationToken ct)
    {
        ModelInfo model;
        lock (_lock)
        {
            if (_running || _starting) throw new InvalidOperationException("AutoTune is already running.");
            _starting = true;
        }

        try
        {
            model = _models.Find(request.ModelId) ?? _models.FirstDownloaded()
                    ?? throw new InvalidOperationException("No GGUF models found. Scan or import a model first.");

            if (!File.Exists(model.Path))
                throw new FileNotFoundException($"Model file not found: {model.Path}");

            var modes = (request.Modes ?? new List<string> { "balanced" })
                .Select(m => m.Trim().ToLowerInvariant())
                .Where(m => AllowedModes.Contains(m))
                .Distinct()
                .ToList();
            if (modes.Count == 0) modes.Add("balanced");

            var budgetSec = Math.Clamp(request.BudgetShortSec ?? 90, 15, 600);
            var maxTrials = Math.Clamp(request.MaxTrials ?? 24, 1, 64);

            var gpu = await _gpu.QueryAsync(ct).ConfigureAwait(false);
            long? freeVram = gpu.VramTotalMb is { } total && gpu.VramUsedMb is { } used
                ? Math.Max(0, total - used)
                : null;

            var draft = FindDraftModel(model);
            var candidates = ProfileSearchSpace.Build(model, modes, freeVram, draft?.Path,
                Environment.ProcessorCount, maxPerMode: 4);
            if (candidates.Count == 0)
                throw new InvalidOperationException("Search space produced no candidates.");
            if (candidates.Count > maxTrials) candidates = candidates.Take(maxTrials).ToList();

            var status = new AutoTuneStatusDto
            {
                Running = true,
                Phase = "starting",
                TrialIndex = 0,
                TrialTotal = candidates.Count,
                ModelId = model.Id,
                BudgetSec = budgetSec,
            };
            AddLog(status, $"Model {model.Name} ({model.SizeBytes / (1024.0 * 1024.0):0} MiB), modes: {string.Join(", ", modes)}");
            AddLog(status, freeVram is { } free
                ? $"Free VRAM {free} MiB; CPU-expert estimate: {ProfileSearchSpace.EstimateCpuMoe(model, freeVram)?.ToString() ?? "dense"}"
                : "VRAM telemetry unavailable; CPU-expert estimate uses model size only");
            if (draft is not null) AddLog(status, $"Draft model available: {draft.Name}");

            var cts = new CancellationTokenSource();
            lock (_lock)
            {
                _cts = cts;
                _running = true;
                _starting = false;
                _status = status;
                _startedAt = DateTime.UtcNow;
                _budgetSec = budgetSec;
            }

            _log.Info("backend", $"AutoTune started for {model.Id} ({candidates.Count} trials).");
            _ = Task.Run(() => RunAsync(model, candidates, budgetSec, cts.Token), CancellationToken.None);
            return Snapshot();
        }
        catch
        {
            lock (_lock) _starting = false;
            throw;
        }
    }

    public AutoTuneStatusDto Status()
    {
        lock (_lock)
        {
            var snapshot = Clone(_status);
            snapshot.ElapsedSec = _startedAt == default ? 0 : Math.Round((DateTime.UtcNow - _startedAt).TotalSeconds, 1);
            return snapshot;
        }
    }

    public bool Cancel()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            if (!_running) return false;
            _status.Phase = "cancelling";
            AddLog(_status, "Cancel requested; stopping current trial.");
            cts = _cts;
        }
        try { cts?.Cancel(); } catch { }
        _ = Task.Run(async () =>
        {
            try { await _supervisor.StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
        });
        return true;
    }

    private async Task RunAsync(ModelInfo model, List<TrialCandidate> candidates, int budgetSec, CancellationToken ct)
    {
        var perTrialSec = Math.Clamp(budgetSec, 15, 300);
        var bestByMode = new Dictionary<string, (TrialCandidate Candidate, TrialMeasurement Measurement)>(StringComparer.OrdinalIgnoreCase);
        (TrialCandidate Candidate, TrialMeasurement Measurement)? globalBest = null;
        var consecutiveStartupFailures = 0;
        _supervisor.SetBusy(true);

        try
        {
            Update(s =>
            {
                s.Phase = "trial";
                AddLog(s, $"Running {candidates.Count} sequential trials, {perTrialSec}s per trial budget.");
            });

            for (var i = 0; i < candidates.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var candidate = candidates[i];
                var profileId = ProfileIdFor(model, candidate.Mode);
                Update(s =>
                {
                    s.Phase = "trial";
                    s.TrialIndex = i + 1;
                    s.Current = new AutoTuneTrialDto
                    {
                        ProfileId = profileId,
                        Mode = candidate.Mode,
                        Description = candidate.Description,
                    };
                    AddLog(s, $"[{i + 1}/{candidates.Count}] {candidate.Mode}: {candidate.Description}");
                });

                var outcome = await _harness.RunTrialAsync(
                    model.Id,
                    model.Path,
                    candidate.Args,
                    new TrialOptions { MaxTokens = 96, TimeoutSec = perTrialSec },
                    ct).ConfigureAwait(false);

                var m = outcome.Measurement;
                if (m.Success)
                {
                    consecutiveStartupFailures = 0;
                    var measured = new Measured
                    {
                        DecodeTps = m.DecodeTps,
                        PrefillTps = m.PrefillTps,
                        TtftMs = m.TtftMs,
                        AcceptRate = m.AcceptRate,
                        PeakVramMb = m.PeakVramMb,
                    };

                    if (!bestByMode.TryGetValue(candidate.Mode, out var existing) ||
                        (m.DecodeTps ?? 0) > (existing.Measurement.DecodeTps ?? 0))
                        bestByMode[candidate.Mode] = (candidate, m);

                    if (globalBest is null || (m.DecodeTps ?? 0) > (globalBest.Value.Measurement.DecodeTps ?? 0))
                        globalBest = (candidate, m);

                    Update(s =>
                    {
                        s.Current!.DecodeTps = m.DecodeTps;
                        s.BestSoFar = new AutoTuneTrialDto
                        {
                            ProfileId = globalBest is { } b ? ProfileIdFor(model, b.Candidate.Mode) : profileId,
                            Mode = globalBest?.Candidate.Mode ?? candidate.Mode,
                            Description = globalBest?.Candidate.Description ?? candidate.Description,
                            DecodeTps = globalBest?.Measurement.DecodeTps,
                        };
                        AddLog(s,
                            $"  ok: decode {Fmt(m.DecodeTps)} t/s, prefill {Fmt(m.PrefillTps)} t/s, TTFT {Fmt(m.TtftMs)} ms, peak VRAM {m.PeakVramMb?.ToString() ?? "n/a"} MiB");
                    });
                }
                else
                {
                    if (m.StartupFailed) consecutiveStartupFailures++;
                    else consecutiveStartupFailures = 0;

                    Update(s =>
                    {
                        s.Current!.DecodeTps = null;
                        AddLog(s, $"  rejected ({m.Stage}): {m.Error}");
                    });

                    if (consecutiveStartupFailures >= 2)
                    {
                        Update(s => AddLog(s, "Aborting run after 2 consecutive startup failures."));
                        throw new InvalidOperationException("Two consecutive trials failed to start llama-server.");
                    }
                }
            }

            ct.ThrowIfCancellationRequested();

            Update(s =>
            {
                s.Phase = "saving";
                AddLog(s, $"Saving {bestByMode.Count} measured profile(s).");
            });

            foreach (var (mode, value) in bestByMode)
            {
                var m = value.Measurement;
                var profile = new Profile
                {
                    Id = ProfileIdFor(model, mode),
                    Name = Capitalize(mode),
                    ModelId = model.Id,
                    Mode = mode,
                    Args = value.Candidate.Args,
                    Measured = new Measured
                    {
                        DecodeTps = m.DecodeTps,
                        PrefillTps = m.PrefillTps,
                        TtftMs = m.TtftMs,
                        AcceptRate = m.AcceptRate,
                        PeakVramMb = m.PeakVramMb,
                    },
                    CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
                    AutoTuned = true,
                };
                _profiles.Upsert(profile);
                Update(s => AddLog(s, $"  profile '{profile.Id}' saved ({Fmt(m.DecodeTps)} t/s)."));
            }

            Update(s =>
            {
                s.Phase = "done";
                s.Running = false;
                AddLog(s, "AutoTune finished.");
            });
            _log.Info("backend", "AutoTune finished.");
        }
        catch (OperationCanceledException)
        {
            Update(s =>
            {
                s.Phase = "cancelled";
                s.Running = false;
                AddLog(s, "AutoTune cancelled.");
            });
            _log.Warn("backend", "AutoTune cancelled.");
        }
        catch (Exception ex)
        {
            Update(s =>
            {
                s.Phase = "error";
                s.Running = false;
                s.Error = ex.Message;
                AddLog(s, $"Error: {ex.Message}");
            });
            _log.Error("backend", $"AutoTune failed: {ex.Message}");
        }
        finally
        {
            _supervisor.SetBusy(false);
            try { await _supervisor.StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            CancellationTokenSource? toDispose;
            lock (_lock)
            {
                _running = false;
                _starting = false;
                if (_status.Phase is not ("done" or "cancelled" or "error"))
                    _status.Phase = "idle";
                toDispose = _cts;
                _cts = null;
            }
            try { toDispose?.Dispose(); } catch { }
        }
    }

    private ModelInfo? FindDraftModel(ModelInfo target)
    {
        return _models.Models
            .Where(m => !string.Equals(m.Path, target.Path, StringComparison.OrdinalIgnoreCase))
            .Where(m => Path.GetFileName(m.Path).Contains("draft", StringComparison.OrdinalIgnoreCase)
                        || Path.GetFileName(m.Path).Contains("dflash", StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.SizeBytes)
            .FirstOrDefault();
    }

    private static string ProfileIdFor(ModelInfo model, string mode) => $"{model.Id}-{mode}";

    private static string Capitalize(string value) =>
        value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..];

    private static string Fmt(double? value) => value is { } v ? v.ToString("0.0") : "n/a";

    private void Update(Action<AutoTuneStatusDto> action)
    {
        lock (_lock) action(_status);
    }

    private static void AddLog(AutoTuneStatusDto status, string message)
    {
        status.Log.Add($"{DateTime.Now:HH:mm:ss} {message}");
        while (status.Log.Count > 240) status.Log.RemoveAt(0);
    }

    private AutoTuneStatusDto Snapshot()
    {
        lock (_lock)
        {
            var snapshot = Clone(_status);
            snapshot.ElapsedSec = Math.Round((DateTime.UtcNow - _startedAt).TotalSeconds, 1);
            return snapshot;
        }
    }

    private static AutoTuneStatusDto Clone(AutoTuneStatusDto source) =>
        System.Text.Json.JsonSerializer.Deserialize<AutoTuneStatusDto>(
            System.Text.Json.JsonSerializer.Serialize(source, JsonIo.Options), JsonIo.Options)!;
}
