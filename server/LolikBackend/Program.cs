using LolikBackend.Api;
using LolikBackend.AutoTune;
using LolikBackend.Logging;
using LolikBackend.Metrics;
using LolikBackend.Proxy;
using LolikBackend.Storage;
using LolikBackend.Supervisor;

var builder = WebApplication.CreateBuilder(args);

if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")) &&
    string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOTNET_URLS")))
{
    builder.WebHost.UseUrls("http://127.0.0.1:8090");
}

builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 256L * 1024 * 1024;
});

AppPaths.EnsureCreated();

builder.Services.AddSingleton<SettingsStore>();
builder.Services.AddSingleton<LogHub>();
builder.Services.AddSingleton<ApiKeyStore>();
builder.Services.AddSingleton<ProfileStore>();
builder.Services.AddSingleton<ModelCatalog>();
builder.Services.AddSingleton<GpuSampler>();
builder.Services.AddSingleton<SystemInfoProvider>();
builder.Services.AddSingleton<MetricsHub>();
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

var app = builder.Build();

var logHub = app.Services.GetRequiredService<LogHub>();
app.Services.GetRequiredService<SettingsStore>();
var settings = app.Services.GetRequiredService<SettingsStore>().Snapshot();
logHub.SetRedaction(settings.Privacy.RedactLogs);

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

app.MapGet("/", (SettingsStore s) =>
{
    var current = s.Snapshot();
    return Results.Ok(new
    {
        service = "LolikBackend",
        version = "0.1.0",
        control = $"http://127.0.0.1:{current.ControlPort}",
        publicApi = $"http://127.0.0.1:{current.PublicApiPort}/v1",
    });
});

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

var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
var supervisor = app.Services.GetRequiredService<LlamaSupervisor>();
var publicHost = app.Services.GetRequiredService<PublicApiHost>();
var autoTune = app.Services.GetRequiredService<AutoTuneEngine>();
var downloads = app.Services.GetRequiredService<DownloadManager>();

lifetime.ApplicationStopping.Register(() =>
{
    try { autoTune.Cancel(); } catch { }
    try { publicHost.StopAsync().GetAwaiter().GetResult(); } catch { }
    try { supervisor.Shutdown(); } catch { }
    try { downloads.Dispose(); } catch { }
});

AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    try { supervisor.Shutdown(); } catch { }
};

logHub.Info("backend", "LolikBackend started.");

app.Run();
