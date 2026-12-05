using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace LolikBackend.Api;

/// <summary>Small helper for writing Server-Sent-Events without buffering.</summary>
public static class Sse
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task PrepareAsync(HttpContext ctx, CancellationToken ct)
    {
        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-cache, no-transform";
        ctx.Response.Headers.Connection = "keep-alive";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        await ctx.Response.Body.FlushAsync(ct);
    }

    public static async Task DataAsync(HttpContext ctx, object payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, Json);
        await ctx.Response.WriteAsync("data: ", ct);
        await ctx.Response.WriteAsync(json, ct);
        await ctx.Response.WriteAsync("\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);
    }

    public static async Task PingAsync(HttpContext ctx, CancellationToken ct)
    {
        await ctx.Response.WriteAsync(": ping\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);
    }

    /// <summary>Terminates an OpenAI-style SSE stream so clients that wait for [DONE] can stop.</summary>
    public static async Task DoneAsync(HttpContext ctx, CancellationToken ct)
    {
        await ctx.Response.WriteAsync("data: [DONE]\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);
    }
}
