using System.Globalization;
using System.Text;
using LolikStudio.Models;

namespace LolikStudio.Services.Context;

public sealed class ContextAssemblyRequest
{
    public string SystemPrompt { get; init; } = "";
    public string? MemoryDigest { get; init; }
    public IReadOnlyList<RetrievedSnippet> Retrieved { get; init; } = Array.Empty<RetrievedSnippet>();
    public string? Summary { get; init; }
    public long? CoveredToSeq { get; init; }
    public IReadOnlyList<ContextMessage> History { get; init; } = Array.Empty<ContextMessage>();
    public int KeepRecent { get; init; } = 12;
    public string? PendingTasks { get; init; }
    public bool RetrievalEnabled { get; init; } = true;
    public bool IncludeSystemPrompt { get; init; } = true;
    public bool CompressToolOutputs { get; init; } = true;

    /// <summary>Project-memory revision used to build the digest.</summary>
    public long MemoryRevision { get; init; }

    /// <summary>Revision from the previous request; drives <c>PrefixInvalidated</c>.</summary>
    public long? PreviousMemoryRevision { get; init; }
}

/// <summary>
/// Builds the working message list in the contract order:
/// system prompt -> project-memory digest -> retrieved snippets -> summary ->
/// recent history -> pending tasks.
///
/// Determinism is a hard requirement: identical inputs must yield byte-identical
/// system messages and ordering, so no timestamps, GUIDs or dictionary enumeration
/// order may leak into the output.
/// </summary>
public static class ContextAssembler
{
    public const int DefaultKeepRecent = 12;

    public static AssembledContext Build(
        ContextAssemblyRequest request,
        ToolOutputCompressor? compressor = null)
    {
        var messages = new List<ContextMessage>();
        var segments = new List<ContextSegment>();

        var systemContent = (request.SystemPrompt ?? "").Trim();
        if (request.IncludeSystemPrompt && systemContent.Length > 0)
        {
            messages.Add(new ContextMessage("ctx:system", long.MinValue, "system", systemContent));
            segments.Add(new ContextSegment
            {
                Kind = ContextSegmentKind.System,
                Content = systemContent,
                Tokens = TokenEstimator.EstimateWithOverhead(systemContent),
                MessageCount = 1
            });
        }

        var memory = (request.MemoryDigest ?? "").Trim();
        if (memory.Length > 0)
        {
            var block = BuildBlock("Project memory", memory);
            messages.Add(new ContextMessage("ctx:memory", long.MinValue + 1, "system", block));
            segments.Add(new ContextSegment
            {
                Kind = ContextSegmentKind.Memory,
                Content = block,
                Tokens = TokenEstimator.EstimateWithOverhead(block),
                MessageCount = 1
            });
        }

        var retrieved = request.RetrievalEnabled ? request.Retrieved : Array.Empty<RetrievedSnippet>();
        var retrievedText = BuildRetrievedBlock(retrieved);
        if (retrievedText.Length > 0)
        {
            messages.Add(new ContextMessage("ctx:retrieved", long.MinValue + 2, "system", retrievedText));
            segments.Add(new ContextSegment
            {
                Kind = ContextSegmentKind.Retrieved,
                Content = retrievedText,
                Tokens = TokenEstimator.EstimateWithOverhead(retrievedText),
                MessageCount = retrieved.Count
            });
        }

        var summary = (request.Summary ?? "").Trim();
        if (summary.Length > 0)
        {
            var block = BuildBlock("Conversation summary", summary);
            messages.Add(new ContextMessage("ctx:summary", long.MinValue + 3, "system", block));
            segments.Add(new ContextSegment
            {
                Kind = ContextSegmentKind.Summary,
                Content = block,
                Tokens = TokenEstimator.EstimateWithOverhead(block),
                MessageCount = 1
            });
        }

        var ordered = request.History
            .OrderBy(m => m.Seq)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .ToList();
        var selected = SelectHistory(ordered, request.CoveredToSeq, request.KeepRecent);

        var historyTokens = 0;
        var toolTokens = 0;
        var historyText = new StringBuilder();
        var toolText = new StringBuilder();
        var toolCount = 0;

        var effectiveCompressor = request.CompressToolOutputs
            ? compressor ?? new ToolOutputCompressor()
            : null;

        foreach (var message in selected)
        {
            var working = message;
            if (effectiveCompressor != null && ToolMessageHelpers.IsToolLike(message))
            {
                var compressed = ToolMessageHelpers.CompressForWorkingContext(message, effectiveCompressor);
                if (compressed is { Applied: true })
                {
                    working = new ContextMessage
                    {
                        Id = message.Id,
                        Seq = message.Seq,
                        Role = message.Role,
                        Name = message.Name,
                        Content = compressed.CompressedText,
                        HasUnresolvedToolCall = message.HasUnresolvedToolCall,
                        ToolCallIds = message.ToolCallIds,
                        ToolResultOfId = message.ToolResultOfId
                    };
                }
            }

            var tokens = TokenEstimator.EstimateWithOverhead(working.Content);
            messages.Add(working);

            if (string.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase))
            {
                toolTokens += tokens;
                toolCount++;
                toolText.Append(working.Content).Append('\n');
            }
            else
            {
                historyTokens += tokens;
                historyText.Append(working.Content).Append('\n');
            }
        }

        if (selected.Count > 0)
        {
            segments.Add(new ContextSegment
            {
                Kind = ContextSegmentKind.History,
                Content = historyText.ToString(),
                Tokens = historyTokens,
                MessageCount = selected.Count - toolCount
            });
        }
        if (toolCount > 0)
        {
            segments.Add(new ContextSegment
            {
                Kind = ContextSegmentKind.Tools,
                Content = toolText.ToString(),
                Tokens = toolTokens,
                MessageCount = toolCount
            });
        }

        var tasks = (request.PendingTasks ?? "").Trim();
        if (tasks.Length > 0)
        {
            var block = BuildBlock("Pending tasks", tasks);
            messages.Add(new ContextMessage("ctx:tasks", long.MaxValue, "system", block));
            segments.Add(new ContextSegment
            {
                Kind = ContextSegmentKind.Tasks,
                Content = block,
                Tokens = TokenEstimator.EstimateWithOverhead(block),
                MessageCount = 1
            });
        }

        var system = SegmentTokens(segments, ContextSegmentKind.System);
        var memoryTokens = SegmentTokens(segments, ContextSegmentKind.Memory);
        var summaryTokens = SegmentTokens(segments, ContextSegmentKind.Summary);
        var taskTokens = SegmentTokens(segments, ContextSegmentKind.Tasks);
        var fileTokens = SegmentTokens(segments, ContextSegmentKind.Retrieved);
        var total = segments.Sum(s => s.Tokens);

        return new AssembledContext
        {
            Messages = messages,
            Segments = segments,
            TotalTokens = total,
            Label = TokenEstimator.ApproxLabel,
            IsEstimate = true,
            MemoryRevision = request.MemoryRevision,
            PrefixInvalidated = request.PreviousMemoryRevision is { } previous &&
                                previous != request.MemoryRevision,
            Breakdown = new TokenBreakdown
            {
                System = system + memoryTokens + summaryTokens + taskTokens,
                History = historyTokens,
                Files = fileTokens,
                Tools = toolTokens,
                Memory = memoryTokens,
                Summary = summaryTokens,
                Tasks = taskTokens,
                Total = total,
                Label = TokenEstimator.ApproxLabel
            }
        };
    }

    /// <summary>
    /// Messages after the covered prefix, plus the last <paramref name="keepRecent"/>
    /// verbatim messages, preserving original order.
    /// </summary>
    public static IReadOnlyList<ContextMessage> SelectHistory(
        IReadOnlyList<ContextMessage> ordered,
        long? coveredToSeq,
        int keepRecent)
    {
        if (ordered.Count == 0) return Array.Empty<ContextMessage>();
        var keep = Math.Max(0, keepRecent);
        var lastNStart = Math.Max(0, ordered.Count - keep);
        var result = new List<ContextMessage>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var m = ordered[i];
            if (coveredToSeq is null || m.Seq > coveredToSeq.Value || i >= lastNStart)
                result.Add(m);
        }
        return result;
    }

    public static string BuildBlock(string title, string content) =>
        new StringBuilder()
            .Append('[').Append(title).Append(']').Append('\n')
            .Append(content)
            .Append('\n').Append("[/").Append(title).Append(']')
            .ToString();

    private static string BuildRetrievedBlock(IReadOnlyList<RetrievedSnippet> snippets)
    {
        if (snippets.Count == 0) return "";
        var ordered = snippets
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.Seq)
            .ThenBy(s => s.MessageId, StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();
        sb.Append("[Retrieved context]\n");
        for (var i = 0; i < ordered.Count; i++)
        {
            var s = ordered[i];
            sb.Append(i + 1).Append(". ");
            if (s.FromFile) sb.Append("file=").Append(s.FileName ?? "").Append(' ');
            else sb.Append("seq=").Append(s.Seq).Append(' ');
            sb.Append("score=").Append(s.Score.ToString("0.0000", CultureInfo.InvariantCulture));
            sb.Append('\n').Append(s.Text).Append('\n');
        }
        sb.Append("[/Retrieved context]");
        return sb.ToString();
    }

    private static int SegmentTokens(IEnumerable<ContextSegment> segments, ContextSegmentKind kind) =>
        segments.Where(s => s.Kind == kind).Sum(s => s.Tokens);
}
