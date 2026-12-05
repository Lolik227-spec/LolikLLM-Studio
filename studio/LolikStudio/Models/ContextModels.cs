using System.Text.Json.Serialization;
using LolikStudio.Services.Context;

namespace LolikStudio.Models;

/// <summary>
/// One message as seen by the context engine. This is deliberately decoupled from
/// <see cref="StoredMessage"/> so compaction/assembly can be unit-tested without the
/// chat repository and so the UI can build a working list without mutating history.
/// </summary>
public sealed class ContextMessage
{
    public string Id { get; init; } = "";
    public long Seq { get; init; }
    public string Role { get; init; } = "user";
    public string Content { get; init; } = "";
    public string? Name { get; init; }

    /// <summary>True when this assistant message issued a tool call that has no result yet.</summary>
    public bool HasUnresolvedToolCall { get; init; }

    /// <summary>Tool call ids issued by an assistant message (OpenAI <c>tool_calls[].id</c>).</summary>
    public IReadOnlyList<string> ToolCallIds { get; init; } = Array.Empty<string>();

    /// <summary>For a <c>role=tool</c> message: the id of the call it answers.</summary>
    public string? ToolResultOfId { get; init; }

    public bool IsToolResult => string.Equals(Role, "tool", StringComparison.OrdinalIgnoreCase);
    public bool IsToolCall => ToolCallIds.Count > 0;

    public ContextMessage() { }

    public ContextMessage(string id, long seq, string role, string content)
    {
        Id = id;
        Seq = seq;
        Role = role;
        Content = content;
    }

    public static ContextMessage FromStored(StoredMessage message) => new()
    {
        Id = message.Id,
        Seq = message.Seq,
        Role = message.Role,
        Content = message.Content ?? "",
        Name = message.Model
    };
}

/// <summary>One hit from message FTS or the in-memory attached-file index.</summary>
public sealed class RetrievedSnippet
{
    public string MessageId { get; init; } = "";
    public string ChatId { get; init; } = "";
    public string? FileName { get; init; }
    public long Seq { get; init; }
    public double Score { get; init; }
    public string Text { get; init; } = "";
    public string Role { get; init; } = "";
    public bool FromFile => !string.IsNullOrEmpty(FileName);
}

public enum ContextSegmentKind
{
    System,
    Memory,
    Retrieved,
    Summary,
    History,
    Tools,
    Tasks
}

/// <summary>Per-block accounting for the Context panel breakdown.</summary>
public sealed class ContextSegment
{
    public ContextSegmentKind Kind { get; init; }
    public string Content { get; init; } = "";
    public int Tokens { get; init; }
    public string Label { get; init; } = TokenEstimator.ApproxLabel;
    public int MessageCount { get; init; }
}

/// <summary>UI breakdown: system / history / files / tools, plus the finer-grained blocks.</summary>
public sealed class TokenBreakdown
{
    public int System { get; init; }
    public int History { get; init; }
    public int Files { get; init; }
    public int Tools { get; init; }
    public int Memory { get; init; }
    public int Summary { get; init; }
    public int Tasks { get; init; }
    public int Total { get; init; }
    public string Label { get; init; } = TokenEstimator.ApproxLabel;
}

public sealed class AssembledContext
{
    public IReadOnlyList<ContextMessage> Messages { get; init; } = Array.Empty<ContextMessage>();
    public IReadOnlyList<ContextSegment> Segments { get; init; } = Array.Empty<ContextSegment>();
    public TokenBreakdown Breakdown { get; init; } = new();
    public int TotalTokens { get; init; }
    public string Label { get; init; } = TokenEstimator.ApproxLabel;
    public bool IsEstimate { get; init; } = true;

    /// <summary>The project-memory revision used to build the system prefix.</summary>
    public long MemoryRevision { get; init; }

    /// <summary>True when <see cref="MemoryRevision"/> differs from the previous request.</summary>
    public bool PrefixInvalidated { get; init; }
}

/// <summary>Outcome of <c>ContextBudget.Evaluate</c>.</summary>
public sealed class ContextBudgetResult
{
    public int EffectiveContext { get; init; }
    public int Reserve { get; init; }
    public int Used { get; init; }
    public int Remaining { get; init; }
    public int SessionTokens { get; init; }
    public double Percent { get; init; }
    public double SuggestedAt { get; init; } = 0.70;
    public double PrepareAt { get; init; } = 0.80;
    public double ApplyAt { get; init; } = 0.90;
    public bool ShouldSuggest { get; init; }
    public bool ShouldPrepare { get; init; }

    /// <summary>True only when the automatic prefix-cache policy allows applying.</summary>
    public bool ShouldApply { get; init; }

    /// <summary>Manual Compact is never blocked by the cache/cost guards, only by streaming.</summary>
    public bool ManualAllowed { get; init; }

    public bool AutoApplyAllowed { get; init; }
    public bool IsBlocked { get; init; }
    public string? SkipReason { get; init; }

    /// <summary>True when the hard-overflow override ran automatic compaction.</summary>
    public bool OverflowGuard { get; init; }

    /// <summary>True when the context is about to overflow and no automatic action ran.</summary>
    public bool OverflowWarning { get; init; }

    public bool AutoCompactEnabled { get; init; } = true;

    /// <summary>One of: none, suggest, prepare, auto-apply.</summary>
    public string Decision { get; init; } = "none";

    /// <summary>One of: ok, prefix_reuse_winning, cost_too_high, cooldown, below_threshold.</summary>
    public string Reason { get; init; } = "below_threshold";

    public double PrefillTps { get; init; } = ContextBudget.DefaultPrefillTps;
    public double EstimatedRePrefillSeconds { get; init; }

    /// <summary>Fraction of the last prompt served from the slot cache (0..1).</summary>
    public double ReusedShare { get; init; }

    public DateTime EvaluatedAt { get; init; }
}

/// <summary>Result of compressing a tool/log output for the working context only.</summary>
public sealed class CompressionResult
{
    public bool Applied { get; init; }
    public string CompressedText { get; init; } = "";
    public string? RawPath { get; init; }
    public string Sha256 { get; init; } = "";
    public int OriginalChars { get; init; }
    public int CompressedChars { get; init; }
    public int OriginalLines { get; init; }
    public int CompressedLines { get; init; }
}

/// <summary>A persisted compaction plan; preview and apply use the same object.</summary>
public sealed class CompactPlan
{
    public string ChatId { get; init; } = "";
    public string ProjectId { get; init; } = "";
    public string? ModelName { get; init; }
    public bool Auto { get; init; }
    public bool Busy { get; init; }

    public long CoveredFromSeq { get; init; }
    public long CoveredToSeq { get; init; }
    public int CoveredMessages { get; init; }
    public int KeptMessages { get; init; }

    public int TokensBefore { get; init; }
    public int TokensAfter { get; init; }
    public int Freed { get; init; }
    public int SummaryTokens { get; init; }
    public int ChunkCount { get; init; }

    public string Summary { get; init; } = "";
    public IReadOnlyDictionary<string, string> Sections { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    public double RePrefillEstimateSeconds { get; init; }
    public string Preview { get; init; } = "";

    public bool IsNoOp { get; init; }
    public string? NoOpReason { get; init; }
}

public sealed class CompactApplyResult
{
    public bool Applied { get; init; }
    public bool AlreadyApplied { get; init; }
    public string? OpId { get; init; }
    public ContextStateSnapshot? State { get; init; }
}

public sealed class CompactUndoResult
{
    public bool Restored { get; init; }
    public ContextStateSnapshot? State { get; init; }
}

public sealed class ContextStateSnapshot
{
    public string ChatId { get; init; } = "";
    public string Summary { get; init; } = "";
    public long CoveredFromSeq { get; init; }
    public long CoveredToSeq { get; init; }
    public int SummaryTokens { get; init; }
    public DateTime? LastCompactAt { get; init; }
    public int LastUsedTokens { get; init; }
    public int Revision { get; init; }
}

public sealed class ContextOpRecord
{
    public string Id { get; init; } = "";
    public string ChatId { get; init; } = "";
    public string Kind { get; init; } = "manual";
    public DateTime CreatedAt { get; init; }
    public int TokensBefore { get; init; }
    public int TokensAfter { get; init; }
    public int Freed { get; init; }
    public string Summary { get; init; } = "";
    public string? Model { get; init; }
    public bool Undoable { get; init; }
}

public sealed class ProjectMemorySection
{
    public string ProjectId { get; init; } = "";
    public string Section { get; init; } = "";
    public string Content { get; init; } = "";
    public int Revision { get; init; }
    public DateTime UpdatedAt { get; init; }
    public IReadOnlyList<string> SourceRefs { get; init; } = Array.Empty<string>();
}

public sealed class ProjectMemoryDigest
{
    public string Text { get; init; } = "";
    public int Tokens { get; init; }
    public IReadOnlyList<string> Sections { get; init; } = Array.Empty<string>();

    /// <summary>Stable sum of section revisions; changes only when a section is written.</summary>
    public long Revision { get; init; }
}

/// <summary>Input to <c>CompactionService.PreviewAsync</c>.</summary>
public sealed class CompactRequest
{
    public string ChatId { get; init; } = "";
    public string ProjectId { get; init; } = "";
    public string? ModelName { get; init; }
    public int EffectiveContext { get; init; } = 65536;
    public int KeepRecent { get; init; } = 6;
    public int ChunkTokens { get; init; } = 12000;
    public int MaxSummaryTokens { get; init; } = 1200;

    /// <summary>Measured prefill rate, tokens/second. Defaults to 1000 when unknown.</summary>
    public double PrefillTps { get; init; } = 1000;

    public bool Busy { get; init; }
    public bool Auto { get; init; }
    public IReadOnlyList<ContextMessage> Messages { get; init; } = Array.Empty<ContextMessage>();

    /// <summary>Optional override of the persisted covered_to_seq (useful for previews/tests).</summary>
    public long? CurrentCoveredToSeq { get; init; }

    /// <summary>Optional pre-loaded state; when null the store is consulted.</summary>
    public ContextStateSnapshot? State { get; init; }
}

/// <summary>Canonical compaction / project-memory section headings.</summary>
public static class ContextSections
{
    public const int MaxSectionChars = 1200;

    public static readonly IReadOnlyList<string> All = new[]
    {
        "Project Overview",
        "Architecture",
        "User Requirements",
        "Technical Decisions",
        "Current Tasks",
        "Completed Tasks",
        "Known Bugs",
        "Important Files",
        "Test Results",
        "Performance Results",
        "Pending Questions",
        "Recent Important Messages",
        "Current Project State",
        "Changed Files",
        "Identifiers"
    };

    /// <summary>Canonicalises a heading (case-insensitive, markdown and numbering tolerant).</summary>
    public static string Normalize(string section)
    {
        var cleaned = CleanHeading(section);
        foreach (var known in All)
        {
            if (string.Equals(known, cleaned, StringComparison.OrdinalIgnoreCase))
                return known;
        }
        return cleaned;
    }

    public static string CleanHeading(string line)
    {
        var s = (line ?? "").Trim();
        s = s.TrimStart('#').Trim();
        s = s.Trim('*', '_', '`', ' ');
        // Strip a leading "1." / "1)" / "- " marker.
        var dot = s.IndexOfAny(new[] { '.', ')' });
        if (dot > 0 && dot <= 3 && s[..dot].All(char.IsDigit))
            s = s[(dot + 1)..].Trim();
        if (s.StartsWith("- ", StringComparison.Ordinal)) s = s[2..].Trim();
        return s.TrimEnd(':').Trim();
    }

    public static bool IsKnown(string section) =>
        All.Any(known => string.Equals(known, CleanHeading(section), StringComparison.OrdinalIgnoreCase));
}

/// <summary>Metadata for a raw tool output saved on disk.</summary>
public sealed class ToolOutputRecord
{
    public string Id { get; init; } = "";
    public string ChatId { get; init; } = "";
    public string? MessageId { get; init; }
    public string RawPath { get; init; } = "";
    public int OriginalChars { get; init; }
    public int CompressedChars { get; init; }
    public string Sha256 { get; init; } = "";
    public DateTime CreatedAt { get; init; }
}
