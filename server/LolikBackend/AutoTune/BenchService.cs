using System.Globalization;
using System.Text;
using System.Text.Json;
using LolikBackend.Contracts;
using LolikBackend.Logging;
using LolikBackend.Metrics;
using LolikBackend.Storage;
using LolikBackend.Supervisor;

namespace LolikBackend.AutoTune;

public sealed class BenchResult
{
    public string ProfileId { get; set; } = "";
    public string Mode { get; set; } = "";
    public string PromptId { get; set; } = "";
    public string Prompt { get; set; } = "";
    public double? DecodeTps { get; set; }
    public double? PrefillTps { get; set; }
    public double? TtftMs { get; set; }
    public double? AcceptRate { get; set; }
    public long? PeakVramMb { get; set; }
    public long? PredictedTokens { get; set; }
    public double DurationMs { get; set; }
    public string? Error { get; set; }
}

public sealed class BenchRun
{
    public string Id { get; set; } = "";
    public string ModelId { get; set; } = "";
    public string PromptSet { get; set; } = "code";
    public int MaxTokens { get; set; } = 128;
    public List<int>? ContextTargets { get; set; }
    public string Status { get; set; } = "running";
    public string StartedAt { get; set; } = DateTimeOffset.UtcNow.ToString("O");
    public string? FinishedAt { get; set; }
    public string? Error { get; set; }
    public List<BenchResult> Results { get; set; } = new();

    public BenchRun Clone() => JsonSerializer.Deserialize<BenchRun>(
        JsonSerializer.Serialize(this, JsonIo.Options), JsonIo.Options)!;
}

public sealed class BenchService
{
    private readonly LlamaSupervisor _supervisor;
    private readonly TrialHarness _harness;
    private readonly MetricsCollector _metrics;
    private readonly ModelCatalog _models;
    private readonly ProfileStore _profiles;
    private readonly AutoTuneEngine _autoTune;
    private readonly LogHub _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, BenchRun> _runs = new(StringComparer.OrdinalIgnoreCase);
    private bool _running;

    public BenchService(
        LlamaSupervisor supervisor,
        TrialHarness harness,
        MetricsCollector metrics,
        ModelCatalog models,
        ProfileStore profiles,
        AutoTuneEngine autoTune,
        LogHub log)
    {
        _supervisor = supervisor;
        _harness = harness;
        _metrics = metrics;
        _models = models;
        _profiles = profiles;
        _autoTune = autoTune;
        _log = log;
        AppPaths.EnsureCreated();
        LoadExisting();
    }

    public string Start(BenchRunRequest request)
    {
        if (_autoTune.Status().Running)
            throw new InvalidOperationException("AutoTune is running; wait for it to finish before benchmarking.");

        var model = _models.Find(request.ModelId) ?? _models.FirstDownloaded()
                    ?? throw new InvalidOperationException("No GGUF models found.");
        if (!File.Exists(model.Path)) throw new FileNotFoundException($"Model not found: {model.Path}");

        List<Profile> chosen;
        if (request.Profiles is { Count: > 0 })
        {
            chosen = new List<Profile>();
            foreach (var profileId in request.Profiles)
            {
                var profile = _profiles.Get(profileId) ?? throw new InvalidOperationException($"Profile '{profileId}' not found.");
                chosen.Add(profile);
            }
        }
        else
        {
            chosen = _profiles.List().Where(p => p.ModelId == model.Id).ToList();
            if (chosen.Count == 0) throw new InvalidOperationException("No profiles available for this model.");
        }

        var promptSet = NormalizePromptSet(request.PromptSet);
        var prompts = Prompts(promptSet);
        var maxTokens = Math.Clamp(request.MaxTokens ?? 128, 16, 2048);
        var id = $"bench-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";

        var run = new BenchRun
        {
            Id = id,
            ModelId = model.Id,
            PromptSet = promptSet,
            MaxTokens = maxTokens,
            ContextTargets = request.ContextTargets,
            Status = "running",
            StartedAt = DateTimeOffset.UtcNow.ToString("O"),
        };

        lock (_lock)
        {
            if (_running) throw new InvalidOperationException("A benchmark is already running.");
            _running = true;
            _runs[id] = run;
        }

        Persist(run);
        _log.Info("backend", $"Benchmark {id} started: {chosen.Count} profile(s) x {prompts.Count} prompt(s).");
        _ = Task.Run(() => RunAsync(run, model, chosen, prompts, maxTokens), CancellationToken.None);
        return id;
    }

    public IReadOnlyList<object> List()
    {
        lock (_lock)
        {
            return _runs.Values
                .OrderByDescending(r => r.StartedAt, StringComparer.Ordinal)
                .Select(r => (object)new
                {
                    id = r.Id,
                    modelId = r.ModelId,
                    promptSet = r.PromptSet,
                    maxTokens = r.MaxTokens,
                    status = r.Status,
                    startedAt = r.StartedAt,
                    finishedAt = r.FinishedAt,
                    profileCount = r.Results.Select(x => x.ProfileId).Distinct().Count(),
                    resultCount = r.Results.Count,
                    error = r.Error,
                })
                .ToList();
        }
    }

    public object? Get(string id)
    {
        BenchRun? run;
        lock (_lock) _runs.TryGetValue(id, out run);
        if (run is null) return null;
        var clone = run.Clone();
        return new
        {
            id = clone.Id,
            modelId = clone.ModelId,
            promptSet = clone.PromptSet,
            maxTokens = clone.MaxTokens,
            contextTargets = clone.ContextTargets,
            status = clone.Status,
            startedAt = clone.StartedAt,
            finishedAt = clone.FinishedAt,
            error = clone.Error,
            results = clone.Results,
            csv = ToCsv(clone),
        };
    }

    public object Export(BenchExportRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Path)) throw new ArgumentException("path is required.");
        BenchRun? run;
        lock (_lock) _runs.TryGetValue(request.RunId, out run);
        if (run is null) throw new InvalidOperationException($"Run '{request.RunId}' not found.");

        var path = Path.GetFullPath(request.Path);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        if (string.Equals(request.Format, "csv", StringComparison.OrdinalIgnoreCase))
            File.WriteAllText(path, ToCsv(run), new UTF8Encoding(false));
        else
            File.WriteAllText(path, JsonSerializer.Serialize(run, JsonIo.Options), new UTF8Encoding(false));

        return new { ok = true, path, format = request.Format };
    }

    private async Task RunAsync(BenchRun run, ModelInfo model, List<Profile> profiles, List<(string Id, string Prompt)> prompts, int maxTokens)
    {
        _supervisor.SetBusy(true);
        try
        {
            foreach (var profile in profiles)
            {
                var args = profile.Args;
                _log.Info("backend", $"Benchmark {run.Id}: loading profile {profile.Id}.");
                _metrics.ResetPeakVram();

                try
                {
                    await _supervisor.StartAsync(model.Path, args, model.Id, profile.Id, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    foreach (var (promptId, prompt) in prompts)
                    {
                        AddResult(run, new BenchResult
                        {
                            ProfileId = profile.Id,
                            Mode = profile.Mode,
                            PromptId = promptId,
                            Prompt = prompt,
                            Error = $"startup failed: {ex.Message}",
                        });
                    }
                    Persist(run);
                    continue;
                }

                try
                {
                    foreach (var (promptId, prompt) in prompts)
                    {
                        _metrics.ResetPeakVram();
                        var m = await _harness.GenerateAsync(
                            new TrialOptions { MaxTokens = maxTokens, Prompt = prompt, TimeoutSec = 600 },
                            CancellationToken.None).ConfigureAwait(false);

                        AddResult(run, new BenchResult
                        {
                            ProfileId = profile.Id,
                            Mode = profile.Mode,
                            PromptId = promptId,
                            Prompt = prompt,
                            DecodeTps = m.DecodeTps,
                            PrefillTps = m.PrefillTps,
                            TtftMs = m.TtftMs,
                            AcceptRate = m.AcceptRate,
                            PeakVramMb = _metrics.ResetPeakVram(),
                            PredictedTokens = m.PredictedTokens,
                            DurationMs = m.DurationMs,
                            Error = m.Error,
                        });
                        Persist(run);
                    }
                }
                finally
                {
                    try { await _supervisor.StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                }
            }

            run.Status = "done";
            run.FinishedAt = DateTimeOffset.UtcNow.ToString("O");
            Persist(run);
            _log.Info("backend", $"Benchmark {run.Id} finished.");
        }
        catch (Exception ex)
        {
            run.Status = "error";
            run.Error = ex.Message;
            run.FinishedAt = DateTimeOffset.UtcNow.ToString("O");
            Persist(run);
            _log.Error("backend", $"Benchmark {run.Id} failed: {ex.Message}");
        }
        finally
        {
            _supervisor.SetBusy(false);
            try { await _supervisor.StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            lock (_lock) _running = false;
        }
    }

    private void AddResult(BenchRun run, BenchResult result)
    {
        lock (_lock) run.Results.Add(result);
    }

    private static string NormalizePromptSet(string? promptSet)
    {
        var value = (promptSet ?? "code").Trim().ToLowerInvariant();
        return value is "code" or "dialog" or "fix" ? value : "code";
    }

    private static List<(string Id, string Prompt)> Prompts(string promptSet) => promptSet switch
    {
        "dialog" => new()
        {
            ("d1", "You are a concise support engineer. A user reports that their GPU disappears after a driver update. Give a numbered troubleshooting sequence and one command to verify the driver."),
            ("d2", "Role-play a senior assistant. The user asks: 'Why does my model answer slower after I increased context length?' Explain the memory/compute tradeoff in under 150 words."),
            ("d3", "Summarize the following situation in three bullet points: a local LLM server uses one GPU with 8 GB, a 4 GB model, and a 16k context. Users complain about occasional 429 responses."),
        },
        "fix" => new()
        {
            ("f1", "This SQL returns duplicate customers: SELECT c.* FROM customers c JOIN orders o ON o.customer_id = c.id. Rewrite it to return each customer once, newest order first, and explain the change."),
            ("f2", "Fix this C# bug and explain the root cause: `var data = File.ReadAllText(path); using var reader = new StreamReader(path);` The second read fails."),
            ("f3", "A JSON API sometimes returns `null` for an array field that should be empty. Write a small defensive parser in Python that normalizes null to [] and rejects non-list values, with tests."),
        },
        _ => new()
        {
            ("c1", "Write a Python function that merges two sorted lists into one sorted list without calling sorted(). Include a short complexity analysis."),
            ("c2", "Implement a thread-safe bounded queue in C# with Add, TryTake, and a cancellation-aware TakeAsync. Include the invariants as comments."),
            ("c3", "Explain what this TypeScript does, then rewrite it without the nested ternary: `const label = user.isAdmin ? 'admin' : user.active ? 'member' : 'guest';`"),
        },
    };

    private void Persist(BenchRun run)
    {
        try
        {
            var clone = run.Clone();
            JsonIo.Save(Path.Combine(AppPaths.BenchDir, $"{run.Id}.json"), clone);
        }
        catch (Exception ex)
        {
            _log.Warn("backend", $"Could not persist bench run {run.Id}: {ex.Message}");
        }
    }

    private void LoadExisting()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(AppPaths.BenchDir, "bench-*.json"))
            {
                try
                {
                    var run = JsonSerializer.Deserialize<BenchRun>(File.ReadAllText(file), JsonIo.Options);
                    if (run is not null && !string.IsNullOrWhiteSpace(run.Id))
                    {
                        if (run.Status == "running")
                        {
                            run.Status = "error";
                            run.Error = "Backend restarted while the benchmark was running.";
                        }
                        _runs[run.Id] = run;
                    }
                }
                catch
                {
                    // ignore malformed history file
                }
            }
        }
        catch
        {
            // bench dir may not exist yet
        }
    }

    private static string ToCsv(BenchRun run)
    {
        var sb = new StringBuilder();
        sb.AppendLine("runId,profileId,mode,promptId,decodeTps,prefillTps,ttftMs,acceptRate,peakVramMb,predictedTokens,durationMs,error");
        foreach (var r in run.Results)
        {
            sb.AppendJoin(',',
                Escape(run.Id), Escape(r.ProfileId), Escape(r.Mode), Escape(r.PromptId),
                Num(r.DecodeTps), Num(r.PrefillTps), Num(r.TtftMs), Num(r.AcceptRate),
                r.PeakVramMb?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.PredictedTokens?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.DurationMs.ToString("0.0", CultureInfo.InvariantCulture),
                Escape(r.Error ?? ""));
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string Num(double? value) =>
        value?.ToString("0.0000", CultureInfo.InvariantCulture) ?? "";

    private static string Escape(string value)
    {
        if (!value.Contains(',') && !value.Contains('"') && !value.Contains('\n') && !value.Contains('\r'))
            return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
