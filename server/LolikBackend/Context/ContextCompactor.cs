using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace LolikBackend.Context;

/// <summary>Minimal abstraction over the loaded local model. No network beyond this client.</summary>
public interface ILlamaChatClient
{
    Task<string> CompleteAsync(string system, string user, int maxTokens, CancellationToken ct);
}

/// <summary>
/// OpenAI-compatible client for the local llama-server. The studio never calls this directly;
/// the backend owns it and the Lead can replace it with a queue-aware adapter later.
/// </summary>
public sealed class LlamaChatClient : ILlamaChatClient, IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _url;
    private readonly string _modelId;
    private readonly string? _bearer;

    public LlamaChatClient(
        string baseUrl,
        string modelId,
        string? bearer = null,
        HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) throw new ArgumentException("baseUrl is required", nameof(baseUrl));
        if (string.IsNullOrWhiteSpace(modelId)) throw new ArgumentException("modelId is required", nameof(modelId));

        _url = baseUrl.TrimEnd('/') + "/v1/chat/completions";
        _modelId = modelId;
        _bearer = string.IsNullOrWhiteSpace(bearer) ? null : bearer;
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
    }

    public async Task<string> CompleteAsync(
        string system,
        string user,
        int maxTokens,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _url);
        if (_bearer != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearer);

        request.Content = JsonContent.Create(new
        {
            model = _modelId,
            messages = new object[]
            {
                new { role = "system", content = system },
                new { role = "user", content = user }
            },
            max_tokens = maxTokens,
            temperature = 0.15,
            stream = false
        });

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

        if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
            return "";

        var message = choices[0].GetProperty("message");
        return message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
            ? content.GetString() ?? ""
            : "";
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}

/// <summary>
/// Prompt text intentionally duplicated from
/// <c>studio/LolikStudio/Services/Context/CompactionService.cs</c> (CompactionPrompts).
/// The backend must not reference the WPF assembly.
/// </summary>
public static class ContextCompactionPrompts
{
    public const string System = """
        You are Lolik's context compactor. You turn a conversation into a compact, durable project memory for another assistant that will continue the work.
        Rules:
        - Write in the same language as the conversation.
        - Be factual, specific and terse. Keep exact file paths, commands, versions, class/function/variable names, error text and numbers.
        - Never invent facts. If something is unknown, omit it.
        - Return ONLY the section blocks below, in this exact order. Use the headers verbatim, each on its own line, with 1-6 short bullet points under each.
        - Keep the running summary unless the new chunk corrects it. Only rewrite sections that change.

        Project Overview
        Architecture
        User Requirements
        Technical Decisions
        Current Tasks
        Completed Tasks
        Known Bugs
        Important Files
        Test Results
        Performance Results
        Pending Questions
        Recent Important Messages
        Current Project State
        Changed Files
        Identifiers
        """;

    public static string BuildChunkPrompt(string? runningSummary, string chunkText, int index, int count)
    {
        var running = string.IsNullOrWhiteSpace(runningSummary) ? "(empty)" : runningSummary;
        return $"""
            Update the running project memory with this conversation chunk.
            Keep existing facts unless the chunk corrects them. Rewrite only sections that change.
            Return the complete updated section block (all headers in the canonical order).

            ## Running summary
            {running}

            ## New chunk {index + 1}/{count}
            {chunkText}
            """;
    }
}

/// <summary>Map-reduce compaction against the local model.</summary>
public sealed class ContextCompactor
{
    public const int DefaultChunkTokens = 12000;
    public const int DefaultMaxSummaryTokens = 1200;

    private readonly ILlamaChatClient _client;

    public ContextCompactor(ILlamaChatClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public async Task<string> SummarizeAsync(
        IReadOnlyList<string> chunkTexts,
        string? initialSummary = null,
        int maxSummaryTokens = DefaultMaxSummaryTokens,
        CancellationToken ct = default)
    {
        if (chunkTexts is null) throw new ArgumentNullException(nameof(chunkTexts));
        if (chunkTexts.Count == 0) return initialSummary ?? "";

        var running = string.IsNullOrWhiteSpace(initialSummary) ? "" : initialSummary;
        for (var i = 0; i < chunkTexts.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var user = ContextCompactionPrompts.BuildChunkPrompt(running, chunkTexts[i], i, chunkTexts.Count);
            running = await _client.CompleteAsync(
                ContextCompactionPrompts.System,
                user,
                maxSummaryTokens <= 0 ? DefaultMaxSummaryTokens : maxSummaryTokens,
                ct);
        }
        return running;
    }
}
