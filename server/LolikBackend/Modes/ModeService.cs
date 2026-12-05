using System.Text.Json;
using System.Text.RegularExpressions;
using LolikBackend.Contracts;
using LolikBackend.Logging;
using LolikBackend.Proxy;
using LolikBackend.Storage;
using LolikBackend.Supervisor;

namespace LolikBackend.Modes;

public sealed record ModeJobSnapshot(
    string? JobId,
    string? ModeId,
    string Phase,
    int Percent,
    string Message,
    string? Error,
    bool? Success,
    bool Running,
    string? PreviousModeId,
    bool RestoredPrevious,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt)
{
    /// <summary>Non-fatal observation (e.g. vram_pressure) attached to the last switch.</summary>
    public string? Warning { get; init; }

    /// <summary>The planner decision that guarded this switch, if any.</summary>
    public ModeFit? Fit { get; init; }

    public static ModeJobSnapshot Idle(string? modeId = null) => new(
        JobId: null,
        ModeId: modeId,
        Phase: "idle",
        Percent: 0,
        Message: "No mode switch is running.",
        Error: null,
        Success: null,
        Running: false,
        PreviousModeId: null,
        RestoredPrevious: false,
        StartedAt: null,
        FinishedAt: null);
}

public sealed class ModeView
{
    public string Id { get; set; } = "";
    public string Family { get; set; } = "";
    public string Title { get; set; } = "";
    public string ModelId { get; set; } = "";
    public string ApiModelId { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public string ModelPath { get; set; } = "";
    public bool ProfileExists { get; set; }
    public bool ProfileBuiltin { get; set; }
    public bool Loaded { get; set; }
    public bool Active { get; set; }
    public bool Enabled { get; set; }
    public bool Available { get; set; }
    public bool Experimental { get; set; }

    /// <summary>True for the mode a fresh profile starts with (turbo-balanced).</summary>
    public bool IsDefault { get; set; }

    /// <summary>True when runtime.autoAdapt can drop the draft model to make this mode fit.</summary>
    public bool AutoAdaptEligible { get; set; }

    public bool ModelExists { get; set; }

    /// <summary>Context the built-in profile launches with (turbo-9b-xxl: 131,072).</summary>
    public int ContextSize { get; set; }

    /// <summary>Largest context the definition supports (turbo-9b-xxl: 262,144).</summary>
    public int MaxContextSize { get; set; }

    public int SuggestedContext { get; set; }
    public string KvCacheType { get; set; } = "q8_0";
    public bool DraftEnabled { get; set; }
    public bool DraftAvailable { get; set; }
    public string? DraftModelPath { get; set; }

    /// <summary>Verified from the engine log after launch: speculation actually initialized.</summary>
    public bool DraftActive { get; set; }

    public bool DraftRequested { get; set; }
    public bool DraftFallback { get; set; }
    public string? DraftReason { get; set; }

    public Measured Measured { get; set; } = new();
    public ModeGenerationSettings Generation { get; set; } = new();
    public ModeFit Fit { get; set; } = ModeFit.Unknown("not_evaluated", 0);

    /// <summary>Fit at the built-in launch context (what actually starts when activated).</summary>
    public ModeFit LaunchFit { get; set; } = ModeFit.Unknown("not_evaluated", 0);

    public string? Warning { get; set; }
}

public sealed record ModelModesInfo(
    IReadOnlyList<string> Modes,
    string? RecommendedMode,
    string? ApiModelId,
    bool DraftAvailable,
    bool IsBuiltinModeModel,
    string? BuiltinModeId,
    string? DraftModelPath);

public sealed record ModeLoadOutcome(bool Ok, string? Error)
{
    public static readonly ModeLoadOutcome Success = new(true, null);
    public static ModeLoadOutcome Failed(string error) => new(false, error);
}

public sealed record ModeActivationStart(
    string JobId, string ModeId, string Phase, string StatusUrl, ModeFit Fit);

public sealed record LastFitDecision(string ModeId, ModeFit Fit, DateTimeOffset At);

/// <summary>Activation was refused because a generation is in flight (HTTP 409 <c>busy</c>).</summary>
public sealed class ModeBusyException : Exception
{
    public ModeBusyException(string message) : base(message) { }
}

/// <summary>
/// Activation cannot proceed without a user decision: the context must be reduced explicitly or
/// the experimental mode enabled (HTTP 409 <c>needs_user_choice</c>).
/// </summary>
public sealed class ModeNeedsChoiceException : Exception
{
    public ModeNeedsChoiceException(string modeId, ModeFit fit, string message) : base(message)
    {
        ModeId = modeId;
        Fit = fit;
    }

    public string ModeId { get; }
    public ModeFit Fit { get; }
}

internal sealed class ModeJobState
{
    public string JobId { get; } = "job-" + Guid.NewGuid().ToString("N")[..12];
    public string ModeId { get; init; } = "";
    public string Phase { get; set; } = "queued";
    public int Percent { get; set; }
    public string Message { get; set; } = "Queued.";
    public string? Error { get; set; }
    public string? Warning { get; set; }
    public ModeFit? Fit { get; set; }
    public bool? Success { get; set; }
    public string? PreviousModeId { get; set; }
    public bool RestoredPrevious { get; set; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAt { get; set; }

    public ModeJobSnapshot Snapshot() => new(
        JobId,
        ModeId,
        Phase,
        Math.Clamp(Percent, 0, 100),
        Message,
        Error,
        Success,
        FinishedAt is null,
        PreviousModeId,
        RestoredPrevious,
        StartedAt,
        FinishedAt)
    {
        Warning = Warning,
        Fit = Fit,
    };
}

/// <summary>
/// Single owner of the "which main model is loaded" state. The GUI control API and the
/// OpenAI-compatible /v1 proxy both go through this service, so they can never launch two
/// llama-server processes or disagree about the active mode.
/// </summary>
public sealed class ModeService
{
    private readonly SettingsStore _settings;
    private readonly ProfileStore _profiles;
    private readonly ModelCatalog _catalog;
    private readonly LlamaSupervisor _supervisor;
    private readonly VramProbe _vram;
    private readonly GenerationQueue _queue;
    private readonly LogHub _log;
    private readonly RuntimeOptions _runtime;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly object _jobLock = new();
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    private ModeJobState? _job;
    private CancellationTokenSource? _jobCts;
    private LastFitDecision? _lastFit;
    private string? _vramPressure;
    private string? _vramWarning;
    private bool _vramPressureActive;
    private bool _draftActive;
    private bool _draftRequested;
    private bool _draftFallback;
    private string? _draftReason;

    public ModeService(
        SettingsStore settings,
        ProfileStore profiles,
        ModelCatalog catalog,
        LlamaSupervisor supervisor,
        VramProbe vram,
        GenerationQueue queue,
        LogHub log,
        RuntimeOptions runtime,
        IHostApplicationLifetime lifetime)
    {
        _settings = settings;
        _profiles = profiles;
        _catalog = catalog;
        _supervisor = supervisor;
        _vram = vram;
        _queue = queue;
        _log = log;
        _runtime = runtime;
        _lifetime = lifetime;
    }

    public string ActiveModeId
    {
        get
        {
            var mode = ModeCatalog.Find(_settings.Snapshot().ActiveMode);
            return mode?.Id ?? ModeCatalog.DefaultModeId;
        }
    }

    /// <summary>Opt-in adaptive runtime (`runtime.autoAdapt`, default false).</summary>
    public bool AutoAdaptEnabled => _settings.Snapshot().Runtime?.AutoAdapt ?? false;

    public LastFitDecision? LastFit { get { lock (_jobLock) return _lastFit; } }

    public string? VramPressure { get { lock (_jobLock) return _vramPressure; } }

    /// <summary>True when the last post-load reading was below the 150 MiB hard floor.</summary>
    public bool VramPressureActive { get { lock (_jobLock) return _vramPressureActive; } }

    /// <summary>Draft speculation verified from the engine log (not from the requested args).</summary>
    public bool DraftActive { get { lock (_jobLock) return _draftActive; } }

    /// <summary>Whether the last explicit activation asked for a draft model.</summary>
    public bool DraftRequested { get { lock (_jobLock) return _draftRequested; } }

    /// <summary>True when the draft was requested but the mode was relaunched without it.</summary>
    public bool DraftFallback { get { lock (_jobLock) return _draftFallback; } }

    /// <summary>Exact engine log line (or reason) when the draft fallback happened.</summary>
    public string? DraftReason { get { lock (_jobLock) return _draftReason; } }

    /// <summary>
    /// Clears the draft verification of the previous mode. Called when an engine is started
    /// directly through the supervisor (model load / profile activate), where no draft is
    /// requested and the old mode's verification must never be served as current.
    /// </summary>
    public void ResetDraftState()
    {
        lock (_jobLock)
        {
            _draftActive = false;
            _draftRequested = false;
            _draftFallback = false;
            _draftReason = null;
        }
    }

    /// <summary>Latest post-launch memory warning (<c>vram_tight</c> or <c>vram_pressure</c>).</summary>
    public string? VramWarning { get { lock (_jobLock) return _vramWarning; } }

    /// <summary>Create missing builtin profiles and upgrade stale untouched revisions.</summary>
    public void EnsureBuiltinProfiles()
    {
        foreach (var definition in ModeCatalog.All)
        {
            var existing = _profiles.Get(definition.ProfileId);
            var modelId = ResolveModelId(definition, existing?.ModelId);

            if (existing is null)
            {
                _profiles.Upsert(new Profile
                {
                    Id = definition.ProfileId,
                    Name = definition.Title,
                    ModelId = modelId,
                    Mode = definition.ProfileMode,
                    Args = DefaultArgs(definition),
                    Measured = definition.MeasuredDefaults ?? new Measured(),
                    Builtin = true,
                    BuiltinRevision = definition.Revision,
                    ModeId = definition.Id,
                    DraftEnabled = definition.DefaultDraftEnabled,
                });
                _log.Info("backend", $"Created builtin profile '{definition.ProfileId}' for mode '{definition.Id}'.");
                continue;
            }

            if (!existing.Builtin)
                continue; // user-modified or user-created profile: never overwrite it

            if (existing.BuiltinRevision < definition.Revision)
            {
                var upgraded = Clone(existing);
                upgraded.Name = definition.Title;
                upgraded.ModelId = modelId;
                upgraded.Mode = definition.ProfileMode;
                upgraded.Args = DefaultArgs(definition);
                upgraded.ModeId = definition.Id;
                upgraded.BuiltinRevision = definition.Revision;
                upgraded.DraftEnabled = definition.DefaultDraftEnabled;
                // Only fill measurements the user has not overridden with a real reading.
                if (upgraded.Measured is null || upgraded.Measured.PeakVramMb is null)
                    upgraded.Measured = definition.MeasuredDefaults ?? upgraded.Measured ?? new Measured();
                _profiles.Upsert(upgraded);
                _log.Info("backend",
                    $"Upgraded builtin profile '{definition.ProfileId}' from revision {existing.BuiltinRevision} to {definition.Revision}.");
            }
            else if (string.IsNullOrWhiteSpace(existing.ModeId))
            {
                var linked = Clone(existing);
                linked.ModeId = definition.Id;
                _profiles.Upsert(linked);
            }
            else if (definition.MeasuredDefaults is not null &&
                     (existing.Measured is null || existing.Measured.PeakVramMb is null))
            {
                // Already-current revision but never received the measured table (e.g. written by
                // an intermediate build). Fill it in without touching any user argument changes.
                var measured = Clone(existing);
                measured.Measured = definition.MeasuredDefaults;
                _profiles.Upsert(measured);
            }
        }
    }

    public async Task<IReadOnlyList<ModeView>> ListModesAsync(CancellationToken ct = default)
    {
        var settings = _settings.Snapshot();
        var loaded = GetLoadedMode();
        var active = ActiveModeId;
        var vram = await _vram.GetAsync(refresh: false, ct).ConfigureAwait(false);

        return ModeCatalog.All.Select(definition =>
        {
            var profile = _profiles.Get(definition.ProfileId);
            var draftRequested = IsDraftRequested(profile, definition);
            // Fit is reported at the definition ceiling so a 262,144 XXL definition is honestly
            // shown as not fitting. LaunchFit is the context the built-in profile starts with.
            var fit = ModeFitPlanner.Plan(definition, profile, vram, draftRequested,
                definition.ContextSize);
            var launchFit = definition.DefaultContextSize == definition.ContextSize
                ? fit
                : ModeFitPlanner.Plan(definition, profile, vram, draftRequested,
                    definition.DefaultContextSize);
            var enabled = IsModeEnabled(definition);
            var exists = File.Exists(definition.ModelPath);

            return new ModeView
            {
                Id = definition.Id,
                Family = definition.Family,
                Title = definition.Title,
                ModelId = ResolveModelId(definition, profile?.ModelId),
                ApiModelId = definition.ModelId,
                ProfileId = definition.ProfileId,
                ModelPath = definition.ModelPath,
                ProfileExists = profile is not null,
                ProfileBuiltin = profile?.Builtin ?? false,
                Loaded = loaded?.Id == definition.Id && _supervisor.IsRunning,
                Active = string.Equals(active, definition.Id, StringComparison.OrdinalIgnoreCase),
                Enabled = enabled,
                Available = enabled && exists && launchFit.Fits != false,
                Experimental = definition.Experimental,
                IsDefault = string.Equals(definition.Id, ModeCatalog.DefaultModeId,
                    StringComparison.OrdinalIgnoreCase),
                AutoAdaptEligible = definition.DraftAllowed && definition.DraftAvailable,
                ModelExists = exists,
                ContextSize = definition.DefaultContextSize,
                MaxContextSize = definition.ContextSize,
                SuggestedContext = fit.SuggestedContext,
                KvCacheType = definition.KvCacheType,
                DraftEnabled = launchFit.DraftEnabled,
                DraftAvailable = definition.DraftAvailable,
                DraftModelPath = definition.DraftModelPath,
                DraftActive = loaded?.Id == definition.Id && DraftActive,
                DraftRequested = loaded?.Id == definition.Id && DraftRequested,
                DraftFallback = loaded?.Id == definition.Id && DraftFallback,
                DraftReason = loaded?.Id == definition.Id ? DraftReason : null,
                Measured = ResolveMeasured(profile, definition),
                Generation = GetGeneration(settings, definition),
                Fit = fit,
                LaunchFit = launchFit,
                Warning = loaded?.Id == definition.Id ? VramWarning : null,
            };
        }).ToList();
    }

    public ModelModesInfo DescribeModel(ModelInfo model)
    {
        var definitions = ModeCatalog.All
            .Where(d => string.Equals(d.ModelPath, model.Path, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var mode = definitions.FirstOrDefault();
        return new ModelModesInfo(
            Modes: definitions.Select(d => d.Id).ToList(),
            RecommendedMode: mode?.Id,
            ApiModelId: mode?.ModelId,
            DraftAvailable: mode?.DraftAvailable ?? false,
            IsBuiltinModeModel: mode is not null,
            BuiltinModeId: mode?.Id,
            DraftModelPath: mode?.DraftModelPath);
    }

    /// <summary>Whether OpenCode-style body model field selects a known mode (by mode id or gguf id).</summary>
    public ModeDefinition? ResolveModelName(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;

        var byName = ModeCatalog.Find(model);
        if (byName is not null) return byName;

        var info = _catalog.Find(model);
        return info is null ? null : ModeCatalog.ForPath(info.Path);
    }

    /// <summary>
    /// Experimental variants are opt-in. Normal modes are always enabled.
    /// </summary>
    public bool IsModeEnabled(ModeDefinition definition)
    {
        if (!definition.Experimental) return true;

        var enabled = _settings.Snapshot().ModeEnabled;
        if (enabled is not null)
        {
            foreach (var (key, value) in enabled)
            {
                if (string.Equals(key, definition.Id, StringComparison.OrdinalIgnoreCase))
                    return value;
            }
        }

        return false;
    }

    /// <summary>
    /// True when a mode may be selected right now: non-experimental modes are always listed,
    /// while experimental modes require both an explicit enable and a planner-confirmed fit.
    /// </summary>
    public async Task<bool> IsModeAvailableAsync(ModeDefinition definition, CancellationToken ct = default)
    {
        if (!IsModeEnabled(definition)) return false;
        if (!File.Exists(definition.ModelPath)) return false;

        var profile = _profiles.Get(definition.ProfileId);
        var vram = await _vram.GetAsync(refresh: false, ct).ConfigureAwait(false);
        var fit = ModeFitPlanner.Plan(definition, profile, vram, IsDraftRequested(profile, definition),
            definition.DefaultContextSize);
        return fit.Fits != false;
    }

    /// <summary>
    /// Resolves the loaded variant by profile id first (all Turbo variants share one GGUF),
    /// then falls back to the model path for profiles created outside the mode system.
    /// </summary>
    public ModeDefinition? GetLoadedMode()
    {
        var byProfile = ModeCatalog.ForProfile(_supervisor.ProfileId);
        if (byProfile is not null &&
            string.Equals(byProfile.ModelPath, _supervisor.ModelPath, StringComparison.OrdinalIgnoreCase))
            return byProfile;

        return ModeCatalog.ForPath(_supervisor.ModelPath);
    }

    public string? GetModeIdForProfile(string? profileId) => ModeCatalog.ForProfile(profileId)?.Id;

    public string? GetModeIdForPath(string? path) => ModeCatalog.ForPath(path)?.Id;

    public ModeJobSnapshot GetJob()
    {
        lock (_jobLock)
        {
            return _job?.Snapshot() ?? ModeJobSnapshot.Idle();
        }
    }

    public ModeJobSnapshot GetJobForMode(string modeId)
    {
        var definition = ModeCatalog.Find(modeId) ?? throw new KeyNotFoundException($"Mode '{modeId}' not found.");
        lock (_jobLock)
        {
            if (_job is not null && string.Equals(_job.ModeId, definition.Id, StringComparison.OrdinalIgnoreCase))
                return _job.Snapshot();
            return ModeJobSnapshot.Idle(definition.Id);
        }
    }

    /// <summary>
    /// Starts an explicit mode switch. A switch only ever replaces the model process; chat
    /// history is client-side and is never stored, cleared, reordered or mutated here.
    /// </summary>
    public async Task<ModeActivationStart> StartActivationAsync(
        string modeId, int? contextOverride = null, CancellationToken ct = default)
    {
        var definition = ModeCatalog.Find(modeId)
                         ?? throw new KeyNotFoundException($"Mode '{modeId}' not found.");

        if (_runtime.TestMode)
            throw new InvalidOperationException(
                "Mode switching is disabled in test mode (--test-mode).");

        if (!IsModeEnabled(definition))
            throw new InvalidOperationException(
                $"Mode '{definition.ModelId}' is experimental and disabled. Enable it in settings before activating it.");

        if (!File.Exists(definition.ModelPath))
            throw new FileNotFoundException(
                $"The {definition.Title} model file was not found at '{definition.ModelPath}'.", definition.ModelPath);

        var profile = _profiles.Get(definition.ProfileId);
        var draftRequested = IsDraftRequested(profile, definition);
        if (draftRequested && !definition.DraftAvailable)
            throw new InvalidOperationException(
                $"Draft model for {definition.Title} is not available at '{definition.DraftModelPath}'.");

        // An explicit GUI switch must not race an in-flight generation: the process is about to
        // be replaced, so refuse instead of cutting a stream. Re-activating the already loaded
        // mode is a harmless no-op and stays allowed.
        if (_queue.Stats.Active > 0 && !(IsReady(definition) && contextOverride is null))
            throw new ModeBusyException(
                "busy: a generation request is in flight. Retry the mode activation when idle; " +
                "the switch was not performed.");

        var vram = await PlanVramAsync(ct).ConfigureAwait(false);
        var fit = PlanLaunch(definition, profile, vram, draftRequested,
            contextOverride ?? definition.DefaultContextSize, AutoAdaptEnabled, out var forceDraftOff);

        lock (_jobLock) _lastFit = new LastFitDecision(definition.Id, fit, DateTimeOffset.UtcNow);

        if (fit.Fits == false)
            throw new ModeNeedsChoiceException(definition.Id, fit, FormatFitError(definition, fit));

        ModeJobState job;
        lock (_jobLock)
        {
            if (_job is { FinishedAt: null })
                throw new InvalidOperationException(
                    $"A mode switch to '{_job.ModeId}' is already in progress ({_job.Phase}, {_job.Percent}%).");

            job = new ModeJobState { ModeId = definition.Id, Fit = fit };
            _job = job;
            try { _jobCts?.Cancel(); } catch { }
            try { _jobCts?.Dispose(); } catch { }
            _jobCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);
        }

        var token = _jobCts!.Token;
        _ = Task.Run(
            () => RunActivationAsync(definition, job, token, publishJob: true, contextOverride, forceDraftOff),
            CancellationToken.None);

        return new ModeActivationStart(job.JobId, definition.Id, job.Phase, "/api/modes/job", fit);
    }

    /// <summary>
    /// Request-driven switch used by the /v1 proxy. Serialized with GUI activations through the
    /// same gate; when no GUI job is running it publishes progress into the same job state.
    /// </summary>
    public async Task<ModeLoadOutcome> EnsureModeLoadedAsync(ModeDefinition definition, CancellationToken ct)
    {
        if (!IsModeEnabled(definition))
            return ModeLoadOutcome.Failed(
                $"Mode '{definition.ModelId}' is experimental and disabled. Enable it before requesting it.");

        ModeJobState? job = null;
        try
        {
            await _loadGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ModeLoadOutcome.Failed("Timed out waiting for another model switch to finish.");
        }

        try
        {
            if (IsReady(definition))
                return ModeLoadOutcome.Success;

            job = BeginImplicitJob(definition.Id);
            return await LoadModeCoreAsync(definition, job, ct, restorePrevious: true,
                contextOverride: null, forceDraftOff: false, allowDraftFallback: true)
                .ConfigureAwait(false);
        }
        finally
        {
            FinishImplicitJob(job, success: job?.Success == true);
            _loadGate.Release();
        }
    }

    private async Task RunActivationAsync(
        ModeDefinition definition,
        ModeJobState job,
        CancellationToken ct,
        bool publishJob,
        int? contextOverride,
        bool forceDraftOff)
    {
        try
        {
            await _loadGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Update(job, "failed", 100, "Mode switch was cancelled.", publishJob);
            Finish(job, success: false, "Mode switch was cancelled.", publishJob);
            return;
        }

        try
        {
            if (IsReady(definition) && contextOverride is null)
            {
                _settings.Update(s =>
                {
                    s.ActiveMode = definition.Id;
                    s.ActiveModelId = ResolveModelId(definition, null);
                    s.ActiveProfileId = definition.ProfileId;
                });
                Update(job, "ready", 100, $"{definition.Title} is already loaded.", publishJob);
                Finish(job, success: true, null, publishJob);
                return;
            }

            var outcome = await LoadModeCoreAsync(definition, job, ct, restorePrevious: true,
                contextOverride, forceDraftOff, allowDraftFallback: true, publishJob)
                .ConfigureAwait(false);
            if (outcome.Ok)
            {
                Update(job, "ready", 100, $"{definition.Title} is ready.", publishJob);
                Finish(job, success: true, null, publishJob);
            }
            else
            {
                Update(job, "failed", 100, "Mode switch failed.", publishJob);
                Finish(job, success: false, outcome.Error, publishJob);
            }
        }
        catch (OperationCanceledException)
        {
            Update(job, "failed", 100, "Mode switch was cancelled.", publishJob);
            Finish(job, success: false, "Mode switch was cancelled.", publishJob);
        }
        catch (Exception ex)
        {
            _log.Error("backend", $"Mode switch to {definition.Id} failed: {ex.Message}");
            Update(job, "failed", 100, "Mode switch failed.", publishJob);
            Finish(job, success: false, ex.Message, publishJob);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    private async Task<ModeLoadOutcome> LoadModeCoreAsync(
        ModeDefinition definition,
        ModeJobState? job,
        CancellationToken ct,
        bool restorePrevious,
        int? contextOverride,
        bool forceDraftOff,
        bool allowDraftFallback,
        bool publishJob = false)
    {
        var previousModeId = GetLoadedMode()?.Id;

        try
        {
            if (job is not null)
            {
                job.PreviousModeId = previousModeId;
                Update(job, "loading", 8, $"Checking VRAM fit for {definition.Title}...", publishJob);
            }

            if (!File.Exists(definition.ModelPath))
                throw new FileNotFoundException(
                    $"The {definition.Title} model file was not found at '{definition.ModelPath}'.",
                    definition.ModelPath);

            var profile = _profiles.Get(definition.ProfileId);
            var vram = await PlanVramAsync(ct).ConfigureAwait(false);
            var draftRequested = !forceDraftOff && IsDraftRequested(profile, definition);
            var fit = PlanLaunch(definition, profile, vram, draftRequested,
                contextOverride ?? definition.DefaultContextSize,
                allowAutoAdapt: AutoAdaptEnabled && !forceDraftOff, out _);
            lock (_jobLock) _lastFit = new LastFitDecision(definition.Id, fit, DateTimeOffset.UtcNow);
            if (job is not null) job.Fit = fit;

            if (fit.Fits == false)
            {
                // Refuse before touching the running engine: a failed switch must leave the
                // previous mode loaded and serving.
                var error = FormatFitError(definition, fit);
                if (job is not null) Update(job, "failed", 100, error, publishJob);
                return ModeLoadOutcome.Failed(error);
            }

            if (job is not null)
            {
                if (previousModeId is not null && previousModeId != definition.Id)
                    Update(job, "stopping", 12, $"Stopping {previousModeId}...", publishJob);
                else
                    Update(job, "loading", 12, $"Preparing {definition.Title}...", publishJob);
            }

            if (_supervisor.IsRunning || _supervisor.State is "loading" or "error")
                await _supervisor.StopAsync(ct).ConfigureAwait(false);

            var modelId = ResolveModelId(definition, profile?.ModelId);
            var args = EffectiveArgs(profile, definition, fit.DraftEnabled);
            args.ContextSize = fit.EffectiveContext;

            if (job is not null) Update(job, "loading", 20, $"Starting {definition.Title}...", publishJob);

            Action<string, int, string>? progress = job is null
                ? null
                : (phase, percent, message) => Update(job, phase, percent, message, publishJob);

            await _supervisor.StartAsync(
                    definition.ModelPath,
                    args,
                    modelId,
                    profile?.Id ?? definition.ProfileId,
                    ct,
                    progress)
                .ConfigureAwait(false);

            // Verify the engine actually kept the Turbo model on the GPU. A silent CPU fallback is
            // worse than a failed switch: it looks ready but runs an order of magnitude slower.
            var gpuError = VerifyGpuOffload(definition);
            if (gpuError is not null)
            {
                await _supervisor.StopAsync(ct).ConfigureAwait(false);
                throw new InvalidOperationException(gpuError);
            }

            // Speculative decoding fails soft in llama-server: a bad --spec-type or an unusable
            // draft only logs an error and the engine keeps decoding WITHOUT the draft. Never
            // report acceleration unless the log proves it.
            // The planner can drop a requested draft to fit VRAM. That is a fallback too: the
            // user asked for acceleration and the launch runs without it.
            var plannerDroppedDraft = draftRequested && !fit.DraftEnabled;
            var draftWasRequested = fit.DraftEnabled;
            var draftFallback = plannerDroppedDraft;
            string? draftReason = plannerDroppedDraft ? fit.Message ?? fit.Reason : null;

            var draftCheck = await VerifyDraftAsync(definition, draftWasRequested, ct).ConfigureAwait(false);
            if (!draftCheck.Ok)
            {
                if (!allowDraftFallback)
                {
                    await _supervisor.StopAsync(ct).ConfigureAwait(false);
                    throw new InvalidOperationException(
                        $"draft_init_failed: {draftCheck.Reason}");
                }

                // Explicit user activation: relaunch the same mode exactly once without any draft
                // arguments (no --spec-type, no -md, no n-max). A failed draft is a warning, not
                // a blocked mode, because the model itself is fully usable.
                draftFallback = true;
                draftReason = draftCheck.Reason;
                _log.Warn("backend",
                    $"{definition.Title}: DFlash did not initialize ({draftReason}); relaunching without acceleration.");
                if (job is not null)
                    Update(job, "loading", 55,
                        $"{definition.Title}: DFlash inactive, relaunching without acceleration.",
                        publishJob);

                await _supervisor.StopAsync(ct).ConfigureAwait(false);

                fit = fit with
                {
                    DraftEnabled = false,
                    Reason = "draft_fallback",
                    Message = draftReason,
                };
                if (job is not null) job.Fit = fit;

                args = EffectiveArgs(profile, definition, draftEnabled: false);
                args.ContextSize = fit.EffectiveContext;

                try
                {
                    await _supervisor.StartAsync(
                            definition.ModelPath,
                            args,
                            modelId,
                            profile?.Id ?? definition.ProfileId,
                            ct,
                            progress)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.Warn("backend",
                        $"{definition.Title}: no-draft relaunch also failed: {ex.Message}");
                    throw;
                }

                gpuError = VerifyGpuOffload(definition);
                if (gpuError is not null)
                {
                    await _supervisor.StopAsync(ct).ConfigureAwait(false);
                    throw new InvalidOperationException(gpuError);
                }
            }

            lock (_jobLock)
            {
                _draftRequested = draftRequested;
                _draftActive = draftWasRequested && !draftFallback;
                _draftFallback = draftFallback;
                _draftReason = draftReason;
            }

            var after = await _vram.GetAsync(refresh: true, ct).ConfigureAwait(false);
            var warning = BuildVramWarning(after, fit);
            lock (_jobLock)
            {
                _vramWarning = warning;
                _vramPressure = warning;
                _vramPressureActive = after.FreeMb is > 0 and < ModeFitConstants.PressureFreeMb;
            }

            if (warning is not null)
            {
                _log.Warn("backend", warning);
                if (job is not null) job.Warning = warning;
            }

            _settings.Update(s =>
            {
                s.ActiveMode = definition.Id;
                s.ActiveModelId = modelId;
                s.ActiveProfileId = profile?.Id ?? definition.ProfileId;
            });

            _log.Info("backend",
                $"Mode '{definition.Id}' is active ({definition.ModelPath}, ctx {fit.EffectiveContext}, KV {definition.KvCacheType}).");
            return ModeLoadOutcome.Success;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error("backend", $"Mode '{definition.Id}' failed to load: {ex.Message}");

            var error = ex.Message;
            if (restorePrevious && previousModeId is not null &&
                !string.Equals(previousModeId, definition.Id, StringComparison.OrdinalIgnoreCase))
            {
                var previous = ModeCatalog.Find(previousModeId);
                if (previous is not null)
                {
                    if (job is not null)
                        Update(job, "loading", 45, $"Load failed; restoring {previous.Title}...", publishJob);

                    try
                    {
                        await _supervisor.StopAsync(ct).ConfigureAwait(false);
                        var previousProfile = _profiles.Get(previous.ProfileId);
                        var previousModelId = ResolveModelId(previous, previousProfile?.ModelId);
                        var previousFit = ModeFitPlanner.Plan(previous, previousProfile,
                            await _vram.GetAsync(refresh: true, ct).ConfigureAwait(false),
                            IsDraftRequested(previousProfile, previous), previous.DefaultContextSize);
                        var previousArgs = EffectiveArgs(previousProfile, previous, previousFit.DraftEnabled);
                        previousArgs.ContextSize = previousFit.EffectiveContext;
                        await _supervisor.StartAsync(
                                previous.ModelPath,
                                previousArgs,
                                previousModelId,
                                previousProfile?.Id ?? previous.ProfileId,
                                ct)
                            .ConfigureAwait(false);

                        var previousDraftRequested = IsDraftRequested(previousProfile, previous);
                        var previousDraftPlanned = previousFit.DraftEnabled;
                        var restoredDraft = previousDraftPlanned &&
                                            (await VerifyDraftAsync(previous, draftRequested: true, ct)
                                                .ConfigureAwait(false)).Ok;
                        lock (_jobLock)
                        {
                            _draftRequested = previousDraftRequested;
                            _draftActive = restoredDraft;
                            _draftFallback = previousDraftRequested && !restoredDraft;
                            _draftReason = !_draftFallback
                                ? null
                                : previousDraftPlanned
                                    ? "draft_init_failed"
                                    : previousFit.Message ?? previousFit.Reason;
                        }

                        _settings.Update(s =>
                        {
                            s.ActiveMode = previous.Id;
                            s.ActiveModelId = previousModelId;
                            s.ActiveProfileId = previousProfile?.Id ?? previous.ProfileId;
                        });

                        if (job is not null) job.RestoredPrevious = true;
                        error = $"{error} Restored the previous mode ({previous.Title}).";
                        return ModeLoadOutcome.Failed(error);
                    }
                    catch (Exception restoreEx)
                    {
                        _log.Error("backend", $"Restoring mode '{previous.Id}' failed: {restoreEx.Message}");
                        return ModeLoadOutcome.Failed(
                            $"{error} Restoring the previous mode also failed: {restoreEx.Message}");
                    }
                }
            }

            return ModeLoadOutcome.Failed(error);
        }
    }

    private bool IsReady(ModeDefinition definition) =>
        _supervisor.IsRunning &&
        string.Equals(_supervisor.State, "ready", StringComparison.OrdinalIgnoreCase) &&
        GetLoadedMode()?.Id == definition.Id;

    private static bool IsDraftRequested(Profile? profile, ModeDefinition definition)
    {
        if (!definition.DraftAllowed) return false;
        if (profile?.DraftEnabled == true) return true;
        return !string.IsNullOrWhiteSpace(profile?.Args.SpecType) &&
               !string.IsNullOrWhiteSpace(profile.Args.SpecDraftModelPath);
    }

    /// <summary>Built-in profile arguments: the verified launch table, never the raw definition.</summary>
    private static ProfileArgs DefaultArgs(ModeDefinition definition)
    {
        var args = Clone(definition.Args);
        args.ContextSize = definition.DefaultContextSize;

        if (definition.DefaultDraftEnabled && definition.DraftAvailable)
        {
            args.SpecType = "draft-dflash";
            args.SpecDraftModelPath = definition.DraftModelPath;
            args.SpecNMax = definition.DefaultDraftNMax ?? 3;
        }
        else
        {
            args.SpecType = null;
            args.SpecDraftModelPath = null;
            args.SpecNMax = null;
        }

        return args;
    }

    private static Measured ResolveMeasured(Profile? profile, ModeDefinition definition)
    {
        if (profile?.Measured is { PeakVramMb: not null } measured)
            return measured;
        return definition.MeasuredDefaults ?? profile?.Measured ?? new Measured();
    }

    /// <summary>
    /// Post-launch memory policy. Below 300 MiB free the GUI is told <c>vram_tight</c>; below
    /// 150 MiB it becomes <c>vram_pressure</c>, which means CUDA may spill into shared memory.
    /// </summary>
    private static string? BuildVramWarning(VramSnapshot after, ModeFit fit)
    {
        if (after.FreeMb is not { } free || free <= 0) return null;

        if (free < ModeFitConstants.PressureFreeMb)
            return $"vram_pressure: only {free} MiB of dedicated VRAM left after loading; " +
                   "CUDA may spill into Windows shared memory.";

        if (free < ModeFitConstants.TightFreeMb)
        {
            var draftNote = fit.DraftEnabled
                ? $" Dropping the draft model would free about " +
                  $"{ModeFitConstants.DraftWeightsMb + ModeFitConstants.DraftRuntimeMb:0} MiB."
                : "";
            return $"vram_tight: {free} MiB of dedicated VRAM left after loading.{draftNote}";
        }

        return null;
    }

    /// <summary>
    /// Plans a launch and, only when adaptive runtime is enabled, retries once without the draft
    /// model if the draft-enabled configuration does not fit. Context is never reduced here: a
    /// still-failing plan is returned to the caller so the GUI can show <c>needs_user_choice</c>.
    /// </summary>
    /// <summary>
    /// Free VRAM as it will be after the outgoing engine is stopped. The planner must judge the
    /// target against the memory the switch can actually use: on this box every mode fills the
    /// card, so a raw reading taken while the previous engine still runs would refuse every switch.
    /// </summary>
    private async Task<VramSnapshot> PlanVramAsync(CancellationToken ct)
    {
        var vram = await _vram.GetAsync(refresh: true, ct).ConfigureAwait(false);
        if (!_supervisor.IsRunning || vram.FreeMb is null) return vram;

        long reclaim = 0;
        if (_supervisor.Pid is > 0)
        {
            reclaim = await _vram.GetProcessUsedMbAsync(_supervisor.Pid.Value, ct).ConfigureAwait(false)
                      ?? 0;
        }

        if (reclaim == 0)
        {
            // No per-process telemetry: use the plan of the engine that is about to stop.
            lock (_jobLock) reclaim = (long)Math.Ceiling(_lastFit?.Fit.RequiredMb ?? 0);
        }
        else
        {
            // Windows often reports "N/A" per-process memory, so a partial figure must never be
            // trusted over the planned footprint of the engine that is about to be stopped.
            lock (_jobLock) reclaim = Math.Max(reclaim, (long)Math.Ceiling(_lastFit?.Fit.RequiredMb ?? 0));
        }

        if (reclaim <= 0) return vram;

        var ceiling = vram.TotalMb ?? long.MaxValue;
        var free = Math.Min(ceiling, vram.FreeMb.Value + reclaim);
        var used = vram.UsedMb is { } u ? Math.Max(0, u - reclaim) : (long?)null;
        return vram with { FreeMb = free, UsedMb = used };
    }

    private static ModeFit PlanLaunch(
        ModeDefinition definition,
        Profile? profile,
        VramSnapshot vram,
        bool draftRequested,
        int requestedContext,
        bool allowAutoAdapt,
        out bool forceDraftOff)
    {
        forceDraftOff = false;
        var fit = ModeFitPlanner.Plan(definition, profile, vram, draftRequested, requestedContext);
        if (fit.Fits != false || !allowAutoAdapt || !draftRequested || !definition.DraftAllowed)
            return fit;

        var withoutDraft = ModeFitPlanner.Plan(definition, profile, vram, draftRequested: false,
            requestedContext);
        if (withoutDraft.Fits != true)
            return fit;

        forceDraftOff = true;
        return withoutDraft with
        {
            Reason = "draft_disabled_auto_adapt",
            Message = "Draft model disabled automatically (runtime.autoAdapt) because it did not " +
                      "fit; context was not reduced.",
        };
    }

    private ProfileArgs EffectiveArgs(Profile? profile, ModeDefinition definition, bool draftEnabled)
    {
        var args = Clone(profile?.Args ?? definition.Args);

        // The mode owns the KV element type. This is what guarantees that only turbo-9b-xxl can
        // use q4_0 and every other mode explicitly launches with q8_0, even with a stale profile.
        args.CacheTypeK = definition.KvCacheType;
        args.CacheTypeV = definition.KvCacheType;

        if (!definition.DraftAllowed || !draftEnabled)
        {
            args.SpecType = null;
            args.SpecDraftModelPath = null;
            args.SpecNMax = null;
            return args;
        }

        if (string.IsNullOrWhiteSpace(definition.DraftModelPath) || !File.Exists(definition.DraftModelPath))
            throw new InvalidOperationException(
                $"Draft model for {definition.Title} is not available at '{definition.DraftModelPath}'.");

        args.SpecType = "draft-dflash";
        args.SpecDraftModelPath = definition.DraftModelPath;
        args.SpecNMax ??= definition.DefaultDraftNMax ?? 3;
        return args;
    }

    /// <summary>
    /// Reads the startup log and rejects a Turbo launch that fell back to CPU or hit an allocation
    /// failure. The caller stops the process after this returns a non-null reason.
    /// </summary>
    private string? VerifyGpuOffload(ModeDefinition definition)
    {
        if (definition.Family != ModeCatalog.Turbo) return null;

        var log = string.Join('\n', _supervisor.LogSnapshot(800));
        if (string.IsNullOrWhiteSpace(log)) return null;

        if (Regex.IsMatch(log, @"failed to allocate|out of memory", RegexOptions.IgnoreCase))
            return "gpu_fallback_detected: llama-server reported an allocation failure. " +
                   "The requested context/offload does not fit in dedicated VRAM.";

        if (Regex.IsMatch(log, @"using\s+CPU\s+buffer", RegexOptions.IgnoreCase))
            return "gpu_fallback_detected: llama-server is using a CPU buffer for model tensors " +
                   "instead of offloading them to the GPU.";

        var offload = Regex.Match(log, @"offloaded\s+(\d+)/(\d+)\s+layers to GPU", RegexOptions.IgnoreCase);
        if (offload.Success &&
            int.TryParse(offload.Groups[1].Value, out var offloaded) &&
            int.TryParse(offload.Groups[2].Value, out var total) &&
            offloaded < total)
        {
            return $"gpu_fallback_detected: only {offloaded}/{total} layers were offloaded to the GPU.";
        }

        foreach (Match match in Regex.Matches(
                     log, @"(?<name>[A-Za-z0-9_]+)\s+model buffer size\s*=\s*(?<mb>[0-9.]+)\s*MiB"))
        {
            if (!match.Groups["name"].Value.StartsWith("CPU", StringComparison.OrdinalIgnoreCase)) continue;
            if (!double.TryParse(match.Groups["mb"].Value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var mb)) continue;
            if (mb > 512)
                return $"gpu_fallback_detected: {mb:0} MiB of model weights were allocated in a CPU buffer.";
        }

        return null;
    }

    /// <summary>
    /// Verifies that speculative decoding really initialized. llama-server logs the failure and
    /// continues without the draft, so a missing implementation must never be reported as active.
    /// The DFlash target-features diagnostic is not an implementation line; only the explicit
    /// "adding speculative implementation 'draft-dflash'" line counts. Health can turn ready
    /// before the output pump has drained the log, so poll briefly instead of reading the tail
    /// once.
    /// </summary>
    private async Task<DraftCheck> VerifyDraftAsync(
        ModeDefinition definition, bool draftRequested, CancellationToken ct)
    {
        if (!draftRequested) return DraftCheck.Success;

        const long timeoutMs = 5_000;
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            var log = string.Join('\n', _supervisor.LogSnapshot(800));
            var failureLine = FindDraftFailureLine(log);
            var hasImpl = Regex.IsMatch(log,
                @"adding speculative implementation '", RegexOptions.IgnoreCase);

            if (failureLine is not null || hasImpl)
                return EvaluateDraft(definition, log, failureLine);

            if (Environment.TickCount64 >= deadline)
            {
                if (string.IsNullOrWhiteSpace(log))
                    return new DraftCheck(false,
                        "llama-server produced no startup log; the draft model could not be verified.");
                return EvaluateDraft(definition, log, failureLine);
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    private static DraftCheck EvaluateDraft(ModeDefinition definition, string log, string? failureLine)
    {
        if (failureLine is not null)
            return new DraftCheck(false, failureLine);

        var impl = Regex.Match(log,
            @"adding speculative implementation '(?<type>[^']+)'",
            RegexOptions.IgnoreCase);
        if (!impl.Success)
            return new DraftCheck(false,
                "the engine log has no \"adding speculative implementation\" line; speculation " +
                "was not enabled.");
        if (!string.Equals(impl.Groups["type"].Value, "draft-dflash", StringComparison.OrdinalIgnoreCase))
            return new DraftCheck(false,
                $"speculative implementation '{impl.Groups["type"].Value}' was added instead of " +
                "'draft-dflash'.");

        var draftPath = definition.DraftModelPath;
        if (!string.IsNullOrWhiteSpace(draftPath))
        {
            var fileName = Path.GetFileName(draftPath);
            var loadedDraft = log.Contains(draftPath, StringComparison.OrdinalIgnoreCase) ||
                              log.Contains(fileName, StringComparison.OrdinalIgnoreCase);
            if (!loadedDraft)
                return new DraftCheck(false,
                    "the engine log does not mention the draft model path " +
                    $"'{draftPath}'.");
        }

        return DraftCheck.Success;
    }

    /// <summary>Returns the exact engine log line that proves the draft failed to initialize.</summary>
    private static string? FindDraftFailureLine(string log)
    {
        foreach (var raw in log.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.Contains("failed to initialize speculative decoding context",
                    StringComparison.OrdinalIgnoreCase) ||
                line.Contains("failed to load draft model", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("does not match the draft model", StringComparison.OrdinalIgnoreCase))
                return line;
        }

        return null;
    }

    private readonly record struct DraftCheck(bool Ok, string? Reason)
    {
        public static DraftCheck Success => new(true, null);
    }

    private string ResolveModelId(ModeDefinition definition, string? fallback)
    {
        var model = _catalog.Find(definition.ModelPath);
        if (model is not null) return model.Id;
        if (!string.IsNullOrWhiteSpace(fallback)) return fallback;
        return Slug.From(Path.GetFileNameWithoutExtension(definition.ModelPath));
    }

    private static ModeGenerationSettings GetGeneration(AppSettings settings, ModeDefinition definition)
    {
        if (settings.ModeGeneration is not null)
        {
            foreach (var (key, value) in settings.ModeGeneration)
            {
                if (string.Equals(key, definition.Id, StringComparison.OrdinalIgnoreCase))
                    return ModeCatalog.NormalizeGeneration(definition.Id, value);
            }
        }

        return ModeCatalog.NormalizeGeneration(definition.Id, definition.Generation);
    }

    private ModeJobState? BeginImplicitJob(string modeId)
    {
        lock (_jobLock)
        {
            if (_job is { FinishedAt: null }) return null; // a GUI activation owns the visible job
            var job = new ModeJobState { ModeId = modeId, Message = "Switching mode for an API request." };
            _job = job;
            return job;
        }
    }

    private void FinishImplicitJob(ModeJobState? job, bool success)
    {
        if (job is null) return;
        lock (_jobLock)
        {
            if (!ReferenceEquals(_job, job)) return;
            job.Success ??= success;
            job.FinishedAt ??= DateTimeOffset.UtcNow;
            if (job.Success == true)
            {
                job.Phase = "ready";
                job.Percent = 100;
            }
            else
            {
                job.Phase = "failed";
                job.Percent = 100;
                job.Error ??= "Mode switch failed.";
            }
        }
    }

    private void Update(ModeJobState job, string phase, int percent, string message, bool publishJob)
    {
        if (!publishJob) return;
        lock (_jobLock)
        {
            if (!ReferenceEquals(_job, job)) return;
            job.Phase = phase;
            job.Percent = Math.Clamp(percent, 0, 100);
            job.Message = message;
        }
    }

    private void Finish(ModeJobState job, bool success, string? error, bool publishJob)
    {
        if (!publishJob) return;
        lock (_jobLock)
        {
            if (!ReferenceEquals(_job, job)) return;
            job.Success = success;
            job.Error = error;
            job.FinishedAt = DateTimeOffset.UtcNow;
            if (success)
            {
                job.Phase = "ready";
                job.Percent = 100;
            }
            else
            {
                job.Phase = "failed";
                job.Percent = 100;
                if (!string.IsNullOrWhiteSpace(error)) job.Message = "Mode switch failed.";
            }
        }
    }

    private static string FormatFitError(ModeDefinition definition, ModeFit fit)
    {
        var detail = fit.Message ?? "Not enough free VRAM.";
        if (fit.ContextReduced)
            return $"{definition.Title} does not fit: {detail} " +
                   $"Re-request it with context={fit.SuggestedContext} to accept that effective context.";
        return $"{definition.Title} does not fit: {detail}";
    }

    public void Cancel()
    {
        lock (_jobLock)
        {
            try { _jobCts?.Cancel(); } catch { }
        }
    }

    private static T Clone<T>(T value) =>
        JsonSerializer.Deserialize<T>(
            JsonSerializer.Serialize(value, JsonIo.Options), JsonIo.Options)!;
}
