using System.Net;
using LolikBackend.Logging;
using LolikBackend.Storage;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace LolikBackend.Proxy;

public sealed record PublicApiState(bool Enabled, int Port, bool Lan, bool AuthRequired);

/// <summary>
/// The public OpenAI listener. It is created on demand as a second Kestrel host so it can be
/// started/stopped at runtime without restarting the control API (or dropping its state).
/// </summary>
public sealed class PublicApiHost : IAsyncDisposable
{
    private readonly ApiKeyStore _keys;
    private readonly SettingsStore _settings;
    private readonly LogHub _log;
    private readonly ProxyHandler _proxy;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private WebApplication? _app;
    private bool _enabled;
    private int _port;
    private bool _lan;

    public PublicApiHost(ApiKeyStore keys, SettingsStore settings, LogHub log, ProxyHandler proxy)
    {
        _keys = keys;
        _settings = settings;
        _log = log;
        _proxy = proxy;
    }

    public PublicApiState State
    {
        get
        {
            var s = _settings.Snapshot();
            return new PublicApiState(_enabled, _port == 0 ? s.PublicApiPort : _port, _lan, s.AuthRequired || _lan);
        }
    }

    public bool Enabled => _enabled;

    public async Task<PublicApiState> StartAsync(int port, bool lan, string? apiKey, CancellationToken ct = default)
    {
        if (port is <= 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), "Port must be 1..65535.");
        if (lan && !_keys.HasKey)
            throw new InvalidOperationException("LAN exposure requires an API key. Rotate a key first.");

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(apiKey)) _keys.Set(apiKey);

            _settings.Update(s =>
            {
                s.PublicApiPort = port;
                s.LanExposure = lan;
                if (lan) s.AuthRequired = true;
            });

            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                ApplicationName = "LolikBackend.Public",
                EnvironmentName = "Production",
                ContentRootPath = AppContext.BaseDirectory,
            });

            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Listen(lan ? IPAddress.Any : IPAddress.Loopback, port);
            });

            var app = builder.Build();
            app.Run(ctx => _proxy.HandleAsync(ctx));

            try
            {
                await app.StartAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await app.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            _app = app;
            _enabled = true;
            _port = port;
            _lan = lan;
            _log.Info("backend", $"Public OpenAI API listening on http://{(lan ? "0.0.0.0" : "127.0.0.1")}:{port}/v1");
            return State;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<PublicApiState> StopAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);
            return State;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task StopInternalAsync()
    {
        var app = _app;
        _app = null;
        if (app is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await app.StopAsync(cts.Token).ConfigureAwait(false);
            }
            catch { }
            try { await app.DisposeAsync().ConfigureAwait(false); } catch { }
            _log.Info("backend", "Public OpenAI API stopped.");
        }
        _enabled = false;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _lock.Dispose();
    }
}
