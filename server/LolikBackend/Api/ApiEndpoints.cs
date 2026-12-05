using System.Text.Json;
using System.Text.Json.Nodes;
using LolikBackend.AutoTune;
using LolikBackend.Contracts;
using LolikBackend.Logging;
using LolikBackend.Metrics;
using LolikBackend.Modes;
using LolikBackend.Proxy;
using LolikBackend.Storage;
using LolikBackend.Supervisor;

namespace LolikBackend.Api;

public static class ApiEndpoints
{
    private const string Version = "1.0.1";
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
        app.MapGet("/api/models", (ModelCatalog catalog, ModeService modes) =>
            Results.Ok(new { models = catalog.Models.Select(m => DecorateModel(m, modes)).ToList() }));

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
            ModeService modes,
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
            // The engine now runs outside ModeService: never serve the previous mode's draft
            // verification for it.
            modes.ResetDraftState();
            var modeId = modes.GetModeIdForProfile(profile?.Id) ?? modes.GetModeIdForPath(model.Path);
            settings.Update(s =>
            {
                s.ActiveModelId = model.Id;
                if (profile is not null) s.ActiveProfileId = profile.Id;
                if (modeId is not null) s.ActiveMode = modeId;
            });
            return Results.Ok(new
            {
                pid = result.Pid,
                port = result.Port,
                contextSize = result.ContextSize,
                modelId = model.Id,
                profileId = profile?.Id,
                modeId,
            });
        });

        app.MapPost("/api/model/unload", async (LlamaSupervisor supervisor, CancellationToken ct) =>
        {
            await supervisor.StopAsync(ct);
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/model/import", (ImportModelRequest request, ModelCatalog catalog) =>
            Results.Ok(catalog.Import(request.Path)));

        // ---- Main modes (Smart / Turbo variants) ---------------------------
        app.MapGet("/api/modes", async (ModeService modes, VramProbe vram, CancellationToken ct) =>
        {
            var activeDefinition = ModeCatalog.Find(modes.ActiveModeId);
            var snapshot = await vram.GetAsync(refresh: false, ct);
            return Results.Ok(new
            {
                activeMode = modes.ActiveModeId,
                activeFamily = activeDefinition?.Family,
                defaultMode = ModeCatalog.DefaultModeId,
                autoAdapt = modes.AutoAdaptEnabled,
                vramPressure = modes.VramPressureActive,
                vramWarning = modes.VramWarning,
                draftActive = modes.DraftActive,
                draftRequested = modes.DraftRequested,
                draftFallback = modes.DraftFallback,
                draftReason = modes.DraftReason,
                modes = await modes.ListModesAsync(ct),
                job = modes.GetJob(),
                vram = snapshot,
                lastFit = modes.LastFit,
            });
        });

        app.MapPost("/api/modes/{id}/activate", async (
            string id, int? context, ModeService modes, CancellationToken ct) =>
        {
            try
            {
                var started = await modes.StartActivationAsync(id, context, ct);
                return Results.Accepted(started.StatusUrl, started);
            }
            catch (ModeBusyException ex)
            {
                return Results.Json(new
                {
                    error = new { message = ex.Message, type = "busy", code = "busy" },
                }, statusCode: StatusCodes.Status409Conflict);
            }
            catch (ModeNeedsChoiceException ex)
            {
                return Results.Json(new
                {
                    error = new
                    {
                        message = ex.Message,
                        type = "needs_user_choice",
                        code = "needs_user_choice",
                    },
                    modeId = ex.ModeId,
                    fit = ex.Fit,
                    suggestedContext = ex.Fit.SuggestedContext,
                    suggestedDraft = ex.Fit.SuggestedDraft,
                }, statusCode: StatusCodes.Status409Conflict);
            }
        });

        app.MapGet("/api/modes/job", (ModeService modes) => Results.Ok(modes.GetJob()));

        app.MapGet("/api/modes/{id}/status", (string id, ModeService modes) =>
            Results.Ok(modes.GetJobForMode(id)));

        // Dedicated VRAM view: the raw probe reading plus the planner's last decision.
        app.MapGet("/api/vram", async (VramProbe vram, ModeService modes, CancellationToken ct) =>
        {
            var snapshot = await vram.GetAsync(refresh: true, ct);
            return Results.Ok(new
            {
                available = snapshot.Available,
                source = snapshot.Source,
                timedOut = snapshot.TimedOut,
                sampledAt = snapshot.SampledAt,
                totalMb = snapshot.TotalMb,
                usedMb = snapshot.UsedMb,
                freeMb = snapshot.FreeMb,
                dedicated = new
                {
                    totalMb = snapshot.TotalMb,
                    usedMb = snapshot.UsedMb,
                    freeMb = snapshot.FreeMb,
                },
                pressure = modes.VramPressure,
                pressureActive = modes.VramPressureActive,
                lastDecision = modes.LastFit,
            });
        });

        // Runtime strip: the last request's real engine numbers plus live mode/VRAM state.
        app.MapGet("/api/runtime", async (
            RuntimeStats runtime, ModeService modes, VramProbe vram,
            LlamaSupervisor supervisor, CancellationToken ct) =>
        {
            var sample = runtime.Last;
            var snapshot = await vram.GetAsync(refresh: false, ct);
            var mode = ModeCatalog.Find(modes.ActiveModeId);
            return Results.Ok(new
            {
                activeMode = modes.ActiveModeId,
                pipeline = sample?.Pipeline ?? "proxy",
                last = sample,
                history = runtime.History,
                stale = sample?.Stale ?? true,
                promptPerSecond = sample?.PromptPerSecond,
                predictedPerSecond = sample?.PredictedPerSecond,
                cacheN = sample?.CacheN,
                promptN = sample?.PromptN,
                reusedTokens = sample?.ReusedTokens,
                contextTokens = sample?.ContextTokens,
                contextSize = supervisor.ContextSize > 0
                    ? supervisor.ContextSize
                    : mode?.DefaultContextSize,
                freeVramMb = snapshot.FreeMb,
                vramPressure = modes.VramPressureActive || snapshot.FreeMb is > 0 and < 150,
                vramWarning = modes.VramWarning,
                autoAdapt = modes.AutoAdaptEnabled,
                draftActive = modes.DraftActive,
                draftRequested = modes.DraftRequested,
                draftFallback = modes.DraftFallback,
                draftReason = modes.DraftReason,
                updatedAt = sample?.At,
            });
        });

        // Header summary for the GUI: selected mode, actually loaded mode, port and context.
        app.MapGet("/api/active", (ModeService modes, LlamaSupervisor supervisor, SettingsStore settings) =>
        {
            var snapshot = settings.Snapshot();
            var loaded = modes.GetLoadedMode();
            var selected = ModeCatalog.Find(snapshot.ActiveMode) ?? ModeCatalog.Find(modes.ActiveModeId);
            var effective = loaded ?? selected;
            var modelId = loaded is null
                ? snapshot.ActiveModelId
                : (modes.ResolveModelName(loaded.ModelPath)?.ModelId ?? loaded.ModelId);

            return Results.Ok(new
            {
                activeMode = effective?.Id ?? modes.ActiveModeId,
                activeFamily = effective?.Family,
                selectedMode = selected?.Id,
                loadedMode = loaded?.Id,
                mode = effective is null ? null : new
                {
                    id = effective.Id,
                    title = effective.Title,
                    family = effective.Family,
                    experimental = effective.Experimental,
                },
                loaded = supervisor.IsRunning,
                state = supervisor.State,
                modelId,
                modelPath = supervisor.ModelPath ?? loaded?.ModelPath,
                apiModelId = effective?.ModelId,
                kvCacheType = effective?.KvCacheType,
                profileId = supervisor.ProfileId ?? loaded?.ProfileId,
                port = supervisor.Port > 0 ? supervisor.Port : snapshot.LlamaPort,
                contextSize = supervisor.ContextSize > 0
                    ? supervisor.ContextSize
                    : effective?.DefaultContextSize,
                effectiveContext = supervisor.ContextSize > 0
                    ? supervisor.ContextSize
                    : effective?.DefaultContextSize,
                maxContext = effective?.ContextSize,
                suggestedContext = modes.LastFit?.Fit.SuggestedContext,
                fit = modes.LastFit?.Fit,
                warning = modes.VramWarning,
                vramPressure = modes.VramPressureActive,
                autoAdapt = modes.AutoAdaptEnabled,
                draftActive = modes.DraftActive,
                draftRequested = modes.DraftRequested,
                draftFallback = modes.DraftFallback,
                draftReason = modes.DraftReason,
                loadedAt = supervisor.LoadedAt?.ToString("O"),
                generation = effective is null ? null : snapshot.ModeGeneration?
                    .FirstOrDefault(kv => string.Equals(kv.Key, effective.Id, StringComparison.OrdinalIgnoreCase)).Value,
            });
        });

        // ---- Profiles -----------------------------------------------------
        app.MapGet("/api/profiles", (ProfileStore profiles) =>
            Results.Ok(new { profiles = profiles.List() }));

        app.MapPost("/api/profiles", (Profile profile, ProfileStore profiles) =>
        {
            var existing = profiles.Get(profile.Id);
            NormalizeProfile(profile, existing);
            MarkUserModified(profile, existing);
            return Results.Ok(profiles.Upsert(profile));
        });

        app.MapPut("/api/profiles/{id}", (string id, Profile profile, ProfileStore profiles) =>
        {
            var existing = profiles.Get(id);
            profile.Id = id;
            NormalizeProfile(profile, existing);
            MarkUserModified(profile, existing);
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
            ModeService modes,
            CancellationToken ct) =>
        {
            var profile = profiles.Get(id) ?? throw new KeyNotFoundException($"Profile '{id}' not found.");
            var model = catalog.Find(profile.ModelId)
                        ?? throw new KeyNotFoundException($"Model '{profile.ModelId}' for this profile was not found.");
            var result = await supervisor.StartAsync(model.Path, profile.Args, model.Id, profile.Id, ct);
            modes.ResetDraftState();
            var modeId = modes.GetModeIdForProfile(profile.Id) ?? modes.GetModeIdForPath(model.Path);
            settings.Update(s =>
            {
                s.ActiveProfileId = profile.Id;
                s.ActiveModelId = model.Id;
                if (modeId is not null) s.ActiveMode = modeId;
            });
            return Results.Ok(new { ok = true, pid = result.Pid, port = result.Port, profileId = profile.Id, modeId });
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

    /// <summary>Adds mode metadata to the legacy model shape without removing any existing field.</summary>
    private static JsonObject DecorateModel(ModelInfo model, ModeService modes)
    {
        var node = JsonSerializer.SerializeToNode(model, JsonIo.Options)?.AsObject() ?? new JsonObject();
        var info = modes.DescribeModel(model);
        node["modes"] = new JsonArray(info.Modes.Select(m => (JsonNode)JsonValue.Create(m)!).ToArray());
        node["recommendedMode"] = info.RecommendedMode;
        node["apiModelId"] = info.ApiModelId;
        node["draftAvailable"] = info.DraftAvailable;
        node["draftModelPath"] = info.DraftModelPath;
        node["isBuiltinModeModel"] = info.IsBuiltinModeModel;
        node["builtinModeId"] = info.BuiltinModeId;
        return node;
    }

    /// <summary>Any user edit detaches a builtin profile from future automatic upgrades.</summary>
    private static void MarkUserModified(Profile profile, Profile? existing)
    {
        if (existing is null) return;
        if (existing.Builtin)
        {
            profile.Builtin = false;
            profile.BuiltinRevision = existing.BuiltinRevision;
        }

        profile.ModeId ??= existing.ModeId;
        profile.DraftEnabled ??= existing.DraftEnabled;
    }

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

        // Mode fields are nullable so a PUT from a 1.0 GUI (which does not know about modes)
        // leaves the current selection and per-mode defaults intact.
        if (!string.IsNullOrWhiteSpace(from.ActiveMode))
        {
            var mode = ModeCatalog.Find(from.ActiveMode)
                       ?? throw new ArgumentException(
                           $"activeMode '{from.ActiveMode}' is not valid. Allowed: " +
                           string.Join(", ", ModeCatalog.All.Select(m => m.Id)) + ".");
            to.ActiveMode = mode.Id;
        }

        if (from.ModeGeneration is not null)
        {
            to.ModeGeneration ??= new Dictionary<string, ModeGenerationSettings>();
            foreach (var (key, value) in from.ModeGeneration)
            {
                var mode = ModeCatalog.Find(key)
                           ?? throw new ArgumentException($"modeGeneration key '{key}' is not valid.");
                to.ModeGeneration[mode.Id] = ModeCatalog.NormalizeGeneration(mode.Id, value);
            }
        }

        if (from.ModeEnabled is not null)
        {
            to.ModeEnabled ??= new Dictionary<string, bool>();
            foreach (var (key, value) in from.ModeEnabled)
            {
                var mode = ModeCatalog.Find(key)
                           ?? throw new ArgumentException($"modeEnabled key '{key}' is not valid.");
                to.ModeEnabled[mode.Id] = value;
            }
        }

        // Adaptive runtime is opt-in. A PUT without the block keeps the existing policy.
        if (from.Runtime is not null)
            to.Runtime = new RuntimeSettings { AutoAdapt = from.Runtime.AutoAdapt };
    }
}

public sealed class ImportModelRequest
{
    public string Path { get; set; } = "";
}

