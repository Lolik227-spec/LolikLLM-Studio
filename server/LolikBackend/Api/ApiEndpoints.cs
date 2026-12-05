using System.Text.Json;
using LolikBackend.AutoTune;
using LolikBackend.Contracts;
using LolikBackend.Logging;
using LolikBackend.Metrics;
using LolikBackend.Proxy;
using LolikBackend.Storage;
using LolikBackend.Supervisor;

namespace LolikBackend.Api;

public static class ApiEndpoints
{
    private const string Version = "1.0.0";
    private static readonly DateTime StartedAt = DateTime.UtcNow;

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/health", (
            LlamaSupervisor supervisor,
            GenerationQueue queue,
            PublicApiHost publicApi,
            SettingsStore settings) =>
        {
            var q = queue.Stats;
            var api = publicApi.State;
            var llamaPort = supervisor.Port > 0 ? supervisor.Port : settings.Snapshot().LlamaPort;
            return Results.Ok(new
            {
                version = Version,
                uptimeSec = Math.Round((DateTime.UtcNow - StartedAt).TotalSeconds, 1),
                llama = new
                {
                    running = supervisor.IsRunning,
                    pid = supervisor.Pid,
                    port = llamaPort,
                    modelPath = supervisor.ModelPath,
                    modelId = supervisor.ModelId,
                    profileId = supervisor.ProfileId,
                    contextSize = supervisor.ContextSize,
                    loadedAt = supervisor.LoadedAt?.ToString("O"),
                    state = supervisor.State,
                    lastError = supervisor.LastError,
                },
                queue = new { active = q.Active, waiting = q.Waiting, limit = q.Limit },
                publicApi = new { enabled = api.Enabled, port = api.Port, lan = api.Lan, authRequired = api.AuthRequired },
            });
        });

        app.MapGet("/api/system", async (SystemInfoProvider system, CancellationToken ct) =>
            Results.Ok(await system.GetAsync(ct)));

        // ---- Models -------------------------------------------------------
        app.MapGet("/api/models", (ModelCatalog catalog) =>
            Results.Ok(new { models = catalog.Models }));

        app.MapPost("/api/models/scan", async (ModelCatalog catalog, LogHub log) =>
        {
            var models = await Task.Run(catalog.Scan);
            log.Info("backend", $"Model scan found {models.Count} GGUF file(s).");
            return Results.Ok(new { models });
        });

        app.MapPost("/api/model/load", async (
            LoadModelRequest request,
            ModelCatalog catalog,
            ProfileStore profiles,
            SettingsStore settings,
            LlamaSupervisor supervisor,
            CancellationToken ct) =>
        {
            ModelInfo? model;
            if (!string.IsNullOrWhiteSpace(request.ModelId))
            {
                model = catalog.Find(request.ModelId)
                        ?? throw new KeyNotFoundException($"Model '{request.ModelId}' was not found.");
            }
            else
            {
                model = catalog.Find(settings.Snapshot().ActiveModelId)
                        ?? catalog.FirstDownloaded()
                        ?? throw new InvalidOperationException("No model found. Scan or import a GGUF first.");
            }

            Profile? profile = null;
            if (!string.IsNullOrWhiteSpace(request.ProfileId))
                profile = profiles.Get(request.ProfileId!)
                          ?? throw new KeyNotFoundException($"Profile '{request.ProfileId}' not found.");
            else
                profile = profiles.List().FirstOrDefault(p => p.ModelId == model.Id);

            var args = profile?.Args ?? DefaultArgs(model);
            var result = await supervisor.StartAsync(model.Path, args, model.Id, profile?.Id, ct);
            settings.Update(s =>
            {
                s.ActiveModelId = model.Id;
                if (profile is not null) s.ActiveProfileId = profile.Id;
            });
            return Results.Ok(new
            {
                pid = result.Pid,
                port = result.Port,
                contextSize = result.ContextSize,
                modelId = model.Id,
                profileId = profile?.Id,
            });
        });

        app.MapPost("/api/model/unload", async (LlamaSupervisor supervisor, CancellationToken ct) =>
        {
            await supervisor.StopAsync(ct);
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/model/import", (ImportModelRequest request, ModelCatalog catalog) =>
            Results.Ok(catalog.Import(request.Path)));

        // ---- Profiles -----------------------------------------------------
        app.MapGet("/api/profiles", (ProfileStore profiles) =>
            Results.Ok(new { profiles = profiles.List() }));

        app.MapPost("/api/profiles", (Profile profile, ProfileStore profiles) =>
        {
            NormalizeProfile(profile, null);
            return Results.Ok(profiles.Upsert(profile));
        });

        app.MapPut("/api/profiles/{id}", (string id, Profile profile, ProfileStore profiles) =>
        {
            var existing = profiles.Get(id);
            profile.Id = id;
            NormalizeProfile(profile, existing);
            return Results.Ok(profiles.Upsert(profile));
        });

        app.MapDelete("/api/profiles/{id}", (string id, ProfileStore profiles) =>
        {
            var removed = profiles.Delete(id);
            return removed ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = $"Profile '{id}' not found." });
        });

        app.MapPost("/api/profiles/{id}/activate", async (
            string id,
            ProfileStore profiles,
            ModelCatalog catalog,
            SettingsStore settings,
            LlamaSupervisor supervisor,
            CancellationToken ct) =>
        {
            var profile = profiles.Get(id) ?? throw new KeyNotFoundException($"Profile '{id}' not found.");
            var model = catalog.Find(profile.ModelId)
                        ?? throw new KeyNotFoundException($"Model '{profile.ModelId}' for this profile was not found.");
            var result = await supervisor.StartAsync(model.Path, profile.Args, model.Id, profile.Id, ct);
            settings.Update(s =>
            {
                s.ActiveProfileId = profile.Id;
                s.ActiveModelId = model.Id;
            });
            return Results.Ok(new { ok = true, pid = result.Pid, port = result.Port, profileId = profile.Id });
        });

        // ---- AutoTune -----------------------------------------------------
        app.MapPost("/api/autotune/start", async (
            AutoTuneStartRequest request,
            AutoTuneEngine engine,
            CancellationToken ct) => Results.Ok(await engine.StartAsync(request, ct)));

        app.MapGet("/api/autotune/status", (AutoTuneEngine engine) => Results.Ok(engine.Status()));

        app.MapPost("/api/autotune/cancel", (AutoTuneEngine engine) =>
            Results.Ok(new { ok = engine.Cancel() }));

        // ---- Metrics ------------------------------------------------------
        app.MapGet("/api/metrics", (MetricsHub hub) => Results.Ok(hub.Latest));

        app.MapGet("/api/metrics/stream", async (HttpContext ctx, MetricsHub hub, CancellationToken ct) =>
        {
            await Sse.PrepareAsync(ctx, ct);
            var (id, reader) = hub.Subscribe();
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var readTask = reader.WaitToReadAsync(ct).AsTask();
                    var pingTask = Task.Delay(TimeSpan.FromSeconds(15), ct);
                    var winner = await Task.WhenAny(readTask, pingTask);
                    if (winner == pingTask)
                    {
                        await Sse.PingAsync(ctx, ct);
                        continue;
                    }
                    if (!await readTask) break;
                    while (reader.TryRead(out var sample))
                        await Sse.DataAsync(ctx, sample, ct);
                }
            }
            catch (OperationCanceledException) { }
            finally { hub.Unsubscribe(id); }
        });

        // ---- Public server ------------------------------------------------
        app.MapPost("/api/server/start", async (
            StartServerRequest body,
            SettingsStore settings,
            PublicApiHost host,
            CancellationToken ct) =>
        {
            var current = settings.Snapshot();
            var port = body.Port ?? current.PublicApiPort;
            var lan = body.Lan ?? current.LanExposure;
            if (port == current.ControlPort)
                throw new ArgumentException("The public API cannot share the control API port.");
            var state = await host.StartAsync(port, lan, body.ApiKey, ct);
            return Results.Ok(new { enabled = state.Enabled, port = state.Port, lan = state.Lan, authRequired = state.AuthRequired });
        });

        app.MapPost("/api/server/stop", async (PublicApiHost host, CancellationToken ct) =>
        {
            var state = await host.StopAsync(ct);
            return Results.Ok(new { enabled = state.Enabled, port = state.Port, lan = state.Lan, authRequired = state.AuthRequired });
        });

        app.MapGet("/api/server/status", (PublicApiHost host) =>
        {
            var state = host.State;
            return Results.Ok(new { enabled = state.Enabled, port = state.Port, lan = state.Lan, authRequired = state.AuthRequired });
        });

        // ---- API key ------------------------------------------------------
        app.MapPost("/api/apikey/rotate", (ApiKeyStore keys) =>
            Results.Ok(new { apiKey = keys.Rotate() }));

        app.MapGet("/api/apikey", (ApiKeyStore keys) =>
            Results.Ok(new { masked = keys.Masked }));

        // ---- Downloads ----------------------------------------------------
        app.MapPost("/api/download", (DownloadRequest request, DownloadManager downloads) =>
            Results.Ok(new { id = downloads.Start(request).Id }));

        app.MapGet("/api/download", (DownloadManager downloads) =>
            Results.Ok(new { items = downloads.List() }));

        app.MapPost("/api/download/{id}/pause", (string id, DownloadManager downloads) =>
        {
            var item = downloads.Pause(id);
            return item is null ? Results.NotFound(new { error = $"Download '{id}' not found." }) : Results.Ok(new { ok = true, item });
        });

        app.MapPost("/api/download/{id}/resume", (string id, DownloadManager downloads) =>
        {
            var item = downloads.Resume(id);
            return item is null ? Results.NotFound(new { error = $"Download '{id}' not found." }) : Results.Ok(new { ok = true, item });
        });

        app.MapPost("/api/download/{id}/cancel", (string id, DownloadManager downloads) =>
        {
            var item = downloads.Cancel(id);
            return item is null ? Results.NotFound(new { error = $"Download '{id}' not found." }) : Results.Ok(new { ok = true, item });
        });

        // ---- Logs ---------------------------------------------------------
        app.MapGet("/api/logs", (LogHub log, int? limit) =>
            Results.Ok(new { entries = log.Snapshot(Math.Clamp(limit ?? 200, 1, 2000)) }));

        app.MapGet("/api/logs/stream", async (HttpContext ctx, LogHub log, string? level, CancellationToken ct) =>
        {
            await Sse.PrepareAsync(ctx, ct);
            var minRank = LogHub.LevelRank(level);
            var (id, reader) = log.Subscribe(level);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var readTask = reader.WaitToReadAsync(ct).AsTask();
                    var pingTask = Task.Delay(TimeSpan.FromSeconds(15), ct);
                    var winner = await Task.WhenAny(readTask, pingTask);
                    if (winner == pingTask)
                    {
                        await Sse.PingAsync(ctx, ct);
                        continue;
                    }
                    if (!await readTask) break;
                    while (reader.TryRead(out var entry))
                    {
                        if (LogHub.LevelRank(entry.Level) >= minRank)
                            await Sse.DataAsync(ctx, entry, ct);
                    }
                }
            }
            catch (OperationCanceledException) { }
            finally { log.Unsubscribe(id); }
        });

        // ---- Benchmarks ---------------------------------------------------
        app.MapPost("/api/bench/run", (BenchRunRequest request, BenchService bench) =>
            Results.Ok(new { runId = bench.Start(request) }));

        app.MapGet("/api/bench/runs", (BenchService bench) =>
            Results.Ok(new { runs = bench.List() }));

        app.MapGet("/api/bench/runs/{id}", (string id, BenchService bench) =>
        {
            var run = bench.Get(id);
            return run is null ? Results.NotFound(new { error = $"Bench run '{id}' not found." }) : Results.Ok(run);
        });

        app.MapPost("/api/bench/export", (BenchExportRequest request, BenchService bench) =>
            Results.Ok(bench.Export(request)));

        // ---- Settings -----------------------------------------------------
        app.MapGet("/api/settings", (SettingsStore settings) => Results.Ok(settings.Snapshot()));

        app.MapPut("/api/settings", (AppSettings body, SettingsStore settings, LogHub log) =>
        {
            if (body.ControlPort is < 1 or > 65535 || body.PublicApiPort is < 1 or > 65535 || body.LlamaPort is < 1 or > 65535)
                throw new ArgumentException("Ports must be in 1..65535.");
            if (body.ControlPort == body.PublicApiPort)
                throw new ArgumentException("Control and public ports must differ.");
            if (string.IsNullOrWhiteSpace(body.ModelDir)) throw new ArgumentException("modelDir is required.");
            if (string.IsNullOrWhiteSpace(body.LlamaPath)) body.LlamaPath = AppPaths.DefaultLlamaPath;
            body.IdleUnloadMinutes = Math.Clamp(body.IdleUnloadMinutes, 0, 24 * 60);
            body.HealthTimeoutSec = Math.Clamp(body.HealthTimeoutSec, 5, 1800);
            body.TrialRequestTimeoutSec = Math.Clamp(body.TrialRequestTimeoutSec, 10, 900);
            var updated = settings.Update(s => CopySettings(body, s));
            log.SetRedaction(updated.Privacy.RedactLogs);
            return Results.Ok(updated);
        });

        // ---- Loopback /v1 convenience -------------------------------------
        // The GUI and local tools use the same control host for OpenAI calls. The proxy applies
        // exactly the same API-key check and single-generation queue as the public listener.
        app.Map("/v1", (HttpContext ctx, ProxyHandler proxy) => proxy.HandleAsync(ctx));
        app.Map("/v1/{**rest}", (HttpContext ctx, ProxyHandler proxy) => proxy.HandleAsync(ctx));
    }

    private static readonly HashSet<string> AllowedProfileModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "stable", "balanced", "turbo", "experimental", "lowmem",
    };

    private static void NormalizeProfile(Profile profile, Profile? existing)
    {
        if (string.IsNullOrWhiteSpace(profile.ModelId))
            throw new ArgumentException("modelId is required.");

        profile.Mode = string.IsNullOrWhiteSpace(profile.Mode)
            ? "balanced"
            : profile.Mode.Trim().ToLowerInvariant();
        if (!AllowedProfileModes.Contains(profile.Mode))
            throw new ArgumentException(
                $"mode '{profile.Mode}' is not valid. Allowed: stable, balanced, turbo, experimental, lowmem.");

        profile.Name = string.IsNullOrWhiteSpace(profile.Name)
            ? char.ToUpperInvariant(profile.Mode[0]) + profile.Mode[1..]
            : profile.Name.Trim();

        if (string.IsNullOrWhiteSpace(profile.Id))
            profile.Id = Slug.From($"{profile.ModelId}-{profile.Name}");
        if (string.IsNullOrWhiteSpace(profile.CreatedAt))
            profile.CreatedAt = existing?.CreatedAt ?? DateTimeOffset.UtcNow.ToString("O");

        profile.Args ??= new ProfileArgs();
        // Reuse the launcher's validator so an invalid profile is rejected at save time.
        ProfileArgsBuilder.Build("model.gguf", profile.Args, 8081);
    }

    private static ProfileArgs DefaultArgs(ModelInfo model)
    {
        // Product default measured on this box: 64k context costs only ~2 t/s versus 8k,
        // and the layer split is chosen from the VRAM that is actually free right now.
        var context = Math.Min(model.ContextLength ?? 65536, 65536);
        var blocks = int.TryParse(model.BlockCount, out var parsed) && parsed > 0 ? parsed : 41;
        return new ProfileArgs
        {
            NGpuLayers = 99,
            // measured on 6C/12T: 10 threads beats 6 and 12
            Threads = Math.Max(2, Environment.ProcessorCount - 2),
            NCpuMoe = VramBudget.SuggestNCpuMoe(blocks, context),
            Batch = 2048,
            Ubatch = 512,
            ContextSize = context,
            CacheTypeK = "q8_0",
            CacheTypeV = "q8_0",
            FlashAttn = "on",
            Mmap = true,
        };
    }

    private static void CopySettings(AppSettings from, AppSettings to)
    {
        to.Version = Math.Max(1, from.Version);
        to.Language = from.Language;
        to.Theme = from.Theme;
        to.ModelDir = from.ModelDir;
        to.LlamaPath = from.LlamaPath;
        to.ControlPort = from.ControlPort;
        to.PublicApiPort = from.PublicApiPort;
        to.LlamaPort = from.LlamaPort;
        to.LanExposure = from.LanExposure;
        to.AuthRequired = from.AuthRequired || from.LanExposure;
        to.AutoGenerateApiKey = from.AutoGenerateApiKey;
        to.IdleUnloadMinutes = from.IdleUnloadMinutes;
        to.Privacy = from.Privacy ?? new PrivacySettings();
        to.DefaultPorts = from.DefaultPorts ?? new DefaultPorts();
        to.ActiveProfileId = from.ActiveProfileId;
        to.ActiveModelId = from.ActiveModelId;
        to.HealthTimeoutSec = from.HealthTimeoutSec;
        to.TrialRequestTimeoutSec = from.TrialRequestTimeoutSec;
    }
}

public sealed class ImportModelRequest
{
    public string Path { get; set; } = "";
}
