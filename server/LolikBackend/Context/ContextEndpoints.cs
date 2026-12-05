using Microsoft.AspNetCore.Builder;

namespace LolikBackend.Context;

public sealed class ContextCompactApiRequest
{
    public List<string> Chunks { get; set; } = new();
    public string? Summary { get; set; }
    public int MaxTokens { get; set; } = ContextCompactor.DefaultMaxSummaryTokens;
}

/// <summary>
/// Optional opt-in endpoints from docs/CONTEXT_ENGINE.md. Registration is one line in
/// Program.cs (the Lead owns that edit):
/// <code>app.MapContextEndpoints(app.Services.GetRequiredService&lt;ContextStatsTracker&gt;());</code>
/// </summary>
public static class ContextEndpoints
{
    public static WebApplication MapContextEndpoints(
        this WebApplication app,
        ContextStatsTracker tracker,
        ContextCompactor? compactor = null)
    {
        if (app is null) throw new ArgumentNullException(nameof(app));
        if (tracker is null) throw new ArgumentNullException(nameof(tracker));

        app.MapGet("/api/context/stats", () => Results.Ok(new
        {
            latest = tracker.Latest(),
            recent = tracker.Snapshot()
        }));

        if (compactor != null)
        {
            app.MapPost("/api/context/compact/preview", async (
                ContextCompactApiRequest request,
                CancellationToken ct) =>
            {
                var chunks = request.Chunks ?? new List<string>();
                var summary = await compactor.SummarizeAsync(
                    chunks,
                    request.Summary,
                    request.MaxTokens <= 0 ? ContextCompactor.DefaultMaxSummaryTokens : request.MaxTokens,
                    ct);
                return Results.Ok(new { summary });
            });
        }

        return app;
    }
}
