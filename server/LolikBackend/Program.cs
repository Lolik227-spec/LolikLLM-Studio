using System.Net;
using LolikBackend;
using LolikBackend.Api;
using LolikBackend.AutoTune;
using LolikBackend.Logging;
using LolikBackend.Metrics;
using LolikBackend.Modes;
using LolikBackend.Proxy;
using LolikBackend.Storage;
using LolikBackend.Supervisor;

var runtime = new RuntimeOptions(args);

var builder = WebApplication.CreateBuilder(args);

// The control API is a local management surface: it is always bound to loopback, regardless
// of ASPNETCORE_URLS or any other ambient configuration. The port may be overridden for
// tests via --control-port / LOLIK_CONTROL_PORT, otherwise it comes from settings.json.
AppPaths.EnsureCreated();
var settingsStore = new SettingsStore();
var controlPort = runtime.ControlPort ?? settingsStore.Snapshot().ControlPort;
if (controlPort is < 1 or > 65535) controlPort = 8090;

builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 256L * 1024 * 1024;
    options.Listen(IPAddress.Loopback, controlPort);
});

builder.Services.AddSingleton(runtime);
builder.Services.AddSingleton(settingsStore);
builder.Services.AddSingleton<LogHub>();
builder.Services.AddSingleton<ApiKeyStore>();
builder.Services.AddSingleton<ProfileStore>();
builder.Services.AddSingleton<ModelCatalog>();
builder.Services.AddSingleton<GpuSampler>();
builder.Services.AddSingleton<VramProbe>();
builder.Services.AddSingleton<SystemInfoProvider>();
builder.Services.AddSingleton<MetricsHub>();
builder.Services.AddSingleton<RuntimeStats>();
builder.Services.AddSingleton<LlamaSupervisor>();
builder.Services.AddSingleton<MetricsCollector>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MetricsCollector>());
builder.Services.AddSingleton<GenerationQueue>();
builder.Services.AddSingleton<ProxyHandler>();
builder.Services.AddSingleton<PublicApiHost>();
builder.Services.AddSingleton<TrialHarness>();
builder.Services.AddSingleton<AutoTuneEngine>();
builder.Services.AddSingleton<BenchService>();
builder.Services.AddSingleton<DownloadManager>();
builder.Services.AddSingleton<ModeService>();

var app = builder.Build();

var logHub = app.Services.GetRequiredService<LogHub>();
var settings = settingsStore.Snapshot();
logHub.SetRedaction(settings.Privacy.RedactLogs);

// Builtin main-mode profiles are part of the product: create/reconcile them before the
// control API and public /v1 listener start serving. A failure here must not stop the app.
try
{
    app.Services.GetRequiredService<ModeService>().EnsureBuiltinProfiles();
}
catch (Exception ex)
{
    logHub.Warn("backend", $"Builtin mode profile setup failed: {ex.Message}");
}

app.Use(async (ctx, next) =>
{
    try
    {
        await next();
    }
    catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
    {
        // client disconnected
    }
    catch (Exception ex)
    {
        if (ctx.Response.HasStarted)
        {
            ctx.Abort();
            return;
        }

        var status = ex switch
        {
            ArgumentException => StatusCodes.Status400BadRequest,
            FileNotFoundException => StatusCodes.Status404NotFound,
            DirectoryNotFoundException => StatusCodes.Status404NotFound,
            KeyNotFoundException => StatusCodes.Status404NotFound,
            InvalidOperationException => StatusCodes.Status409Conflict,
            TimeoutException => StatusCodes.Status504GatewayTimeout,
            _ => StatusCodes.Status500InternalServerError,
        };

        logHub.Error("backend", $"{ctx.Request.Method} {ctx.Request.Path}: {ex.Message}");
        ctx.Response.Clear();
        ctx.Response.StatusCode = status;
        await ctx.Response.WriteAsJsonAsync(new
        {
            error = new
            {
                message = ex.Message,
                type = status >= 500 ? "server_error" : "invalid_request_error",
            },
        });
    }
});

ApiEndpoints.Map(app);

app.MapGet("/", () =>
{
    var current = settingsStore.Snapshot();
    return Results.Ok(new
    {
        service = "LolikBackend",
        version = "1.0.1",
        testMode = runtime.TestMode,
        control = $"http://127.0.0.1:{controlPort}",
        publicApi = $"http://127.0.0.1:{current.PublicApiPort}/v1",
    });
});

if (runtime.TestMode)
{
    logHub.Warn("backend", "Test mode: llama-server launches and GPU sampling are disabled.");
}
else
{
    // Background catalog refresh so the UI has data immediately after startup.
    var catalog = app.Services.GetRequiredService<ModelCatalog>();
    _ = Task.Run(() =>
    {
        try
        {
            var models = catalog.Scan();
            logHub.Info("backend", $"Startup model scan: {models.Count} GGUF file(s).");
        }
        catch (Exception ex)
        {
            logHub.Warn("backend", $"Startup model scan failed: {ex.Message}");
        }
    });
}

var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
var supervisor = app.Services.GetRequiredService<LlamaSupervisor>();
var publicHost = app.Services.GetRequiredService<PublicApiHost>();
var autoTune = app.Services.GetRequiredService<AutoTuneEngine>();
var downloads = app.Services.GetRequiredService<DownloadManager>();
var modeService = app.Services.GetRequiredService<ModeService>();

lifetime.ApplicationStopping.Register(() =>
{
    try { modeService.Cancel(); } catch { }
    try { autoTune.Cancel(); } catch { }
    try { publicHost.StopAsync().GetAwaiter().GetResult(); } catch { }
    try { supervisor.Shutdown(); } catch { }
    try { downloads.Dispose(); } catch { }
});

AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    try { supervisor.Shutdown(); } catch { }
};

logHub.Info("backend", $"LolikBackend started on http://127.0.0.1:{controlPort}.");

app.Run();

