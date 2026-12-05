#if DEBUG
using System.IO;
using System.Text;
using LolikStudio.Models;
using Microsoft.Data.Sqlite;

namespace LolikStudio.Services.Context;

public sealed class SelfTestCaseResult
{
    public string Name { get; init; } = "";
    public bool Passed { get; init; }
    public string Detail { get; init; } = "";
}

public sealed class SelfTestReport
{
    public List<SelfTestCaseResult> Results { get; } = new();
    public bool Passed => Results.All(r => r.Passed);
    public int PassedCount => Results.Count(r => r.Passed);
    public int FailedCount => Results.Count(r => !r.Passed);

    public string ToText()
    {
        var sb = new StringBuilder();
        foreach (var r in Results)
            sb.AppendLine($"[{(r.Passed ? "PASS" : "FAIL")}] {r.Name}{(r.Detail.Length > 0 ? " — " + r.Detail : "")}");
        sb.AppendLine($"{PassedCount}/{Results.Count} passed");
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Dependency-free, xUnit-free checks for the Context Engine. Call
/// <see cref="RunAll"/> from a debug build (or the temp host in
/// <c>tests/context/run_context_tests.ps1</c>). Never runs in Release.
/// </summary>
public static class ContextSelfTests
{
    public static SelfTestReport RunAll(string? workDirectory = null)
    {
        var report = new SelfTestReport();
        var root = workDirectory ?? Path.Combine(
            Path.GetTempPath(), "lolik-context-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var dbPath = Path.Combine(root, "context-test.db");
            var factory = SqliteContextConnectionFactory.FromPath(dbPath);
            var rawDir = Path.Combine(root, "raw");

            Run(report, "token-estimate-sanity", TokenEstimateSanity);
            Run(report, "compressor-duplicates-sensitive-ratio", () => CompressorTest(rawDir));
            Run(report, "chunking-never-splits-a-message", ChunkingTest);
            RunAsync(report, "section-caps-and-digest-fairness", () => SectionCapsTest(factory));
            RunAsync(report, "revision-monotonicity-and-apply-idempotency", () => RevisionTest(factory));
            RunAsync(report, "fts-isolation-between-two-chats", () => FtsIsolationTest(factory));
            RunAsync(report, "fts5-fallback-like-path", () => FtsFallbackTest(factory));
            RunAsync(report, "memory-digest-deterministic-and-revisioned", () => MemoryDigestTest(factory));
            Run(report, "assembler-deterministic-prefix", AssemblerDeterminismTest);
            Run(report, "budget-skip-rules", BudgetTest);
        }
        finally
        {
            try { SqliteConnection.ClearAllPools(); } catch { }
            try { Directory.Delete(root, recursive: true); } catch { }
        }

        return report;
    }

    // ---- checks ---------------------------------------------------------------------------

    private static void TokenEstimateSanity()
    {
        var sentence = "The quick brown fox jumps over the lazy dog while the engineer reviews the patch. ";
        var prose = new StringBuilder();
        while (prose.Length < 4000) prose.Append(sentence);
        var sample = prose.ToString(0, 4000);

        var estimate = TokenEstimator.EstimateTokens(sample);
        Check(estimate is >= 850 and <= 1150,
            $"4,000-char prose estimate {estimate} is outside the 15% band around 1000");
        Check(TokenEstimator.Label(false) == "~", "estimate label must be ~");
        Check(TokenEstimator.Label(true) == "exact", "exact label must be exact");

        var code = "public static int Add(int a, int b) { return a + b; }\n";
        var codeSample = new StringBuilder();
        while (codeSample.Length < 4000) codeSample.Append(code);
        Check(TokenEstimator.LooksLikeCode(codeSample.ToString()), "C# sample should be detected as code");
        Check(TokenEstimator.EstimateTokens(codeSample.ToString()) > 0, "code estimate must be positive");

        var cyrillic = "Этот текст написан по-русски и содержит достаточно слов для проверки оценки токенов. ";
        Check(TokenEstimator.EstimateTokens(cyrillic) > 0, "Cyrillic estimate must be positive");
    }

    private static void CompressorTest(string rawDir)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < 1500; i++)
            sb.Append("\u001b[32mDownloading chunk ").Append(i).Append("%\r\u001b[0m\n");
        for (var i = 0; i < 300; i++)
            sb.Append("compiling module ...\n");
        sb.Append("\u001b[31mERROR: failed to open file config.json\u001b[0m\n");
        for (var i = 0; i < 30; i++)
            sb.Append("    at Lolik.Module.Run(String path) in C:\\src\\Module.cs:42\n");
        for (var i = 0; i < 600; i++)
            sb.Append("normal log line ").Append(i).Append('\n');

        var original = sb.ToString();
        Check(original.Length > 40000, "synthetic log must be large");

        var compressor = new ToolOutputCompressor(rawDir);
        var result = compressor.Compress(original);

        Check(result.Applied, "compressor must report Applied");
        Check(result.CompressedText.Contains("ERROR: failed to open file config.json", StringComparison.Ordinal),
            "error line was dropped");
        Check(result.CompressedText.Contains("at Lolik.Module.Run", StringComparison.Ordinal),
            "stack-trace frame was dropped");
        Check(result.CompressedText.Contains("(x", StringComparison.Ordinal),
            "consecutive duplicates were not collapsed with (xN)");
        Check(result.CompressedChars < original.Length * 0.25,
            $"compressed output is {result.CompressedChars}/{original.Length} chars, expected < 25%");
        Check(result.RawPath != null && File.Exists(result.RawPath), "raw reference file is missing");
        Check(File.ReadAllText(result.RawPath!).Length == original.Length, "raw file must contain the original text");
    }

    private static void ChunkingTest()
    {
        var messages = new List<ContextMessage>();
        for (var i = 1; i <= 25; i++)
        {
            var body = $"MESSAGE-{i}-START " + new string('x', 500) + $" MESSAGE-{i}-END";
            messages.Add(new ContextMessage("m" + i, i, i % 2 == 0 ? "assistant" : "user", body));
        }

        var chunks = CompactionService.BuildChunks(messages, 3000);
        Check(chunks.Count > 1, "expected more than one chunk");

        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var chunk in chunks)
        {
            Check(chunk.Messages.Count > 0, "empty chunk");
            if (chunk.Messages.Count > 1)
                Check(chunk.Tokens <= 3000, $"chunk exceeded limit with {chunk.Tokens} tokens");
            foreach (var m in chunk.Messages)
            {
                Check(chunk.Text.Contains(m.Content, StringComparison.Ordinal),
                    "message content was split across chunks");
                seen[m.Id] = seen.TryGetValue(m.Id, out var n) ? n + 1 : 1;
            }
        }

        Check(seen.Count == messages.Count, "not every message was chunked");
        Check(seen.Values.All(v => v == 1), "a message appeared in more than one chunk");
    }

    private static async Task SectionCapsTest(IContextConnectionFactory factory)
    {
        var store = new ProjectMemoryStore(factory);
        await store.EnsureProjectAsync("p-caps", "caps", null);

        foreach (var section in ContextSections.All)
            await store.PutSectionAsync("p-caps", section, new string('z', 5000));

        var sections = await store.GetSectionsAsync("p-caps");
        foreach (var section in sections.Where(s => ContextSections.IsKnown(s.Section)))
            Check(section.Content.Length <= ContextSections.MaxSectionChars,
                $"section '{section.Section}' exceeds {ContextSections.MaxSectionChars} chars");
        Check(sections.Count(s => ContextSections.IsKnown(s.Section)) == ContextSections.All.Count,
            "canonical section list is incomplete");

        var digest = await store.BuildDigestAsync("p-caps", 800);
        foreach (var section in ContextSections.All)
            Check(digest.Text.Contains("## " + section, StringComparison.Ordinal),
                $"digest silently dropped section '{section}'");
        Check(digest.Text.Contains("\u2026", StringComparison.Ordinal), "truncated digest should end with an ellipsis");
        Check(digest.Sections.Count == ContextSections.All.Count, "digest section count mismatch");
    }

    private static async Task RevisionTest(IContextConnectionFactory factory)
    {
        var store = new ProjectMemoryStore(factory);
        var first = await store.PutSectionAsync("p-rev", "Known Bugs", "one");
        var second = await store.PutSectionAsync("p-rev", "Known Bugs", "two");
        Check(first.Revision == 1 && second.Revision == 2,
            $"section revisions must increase: {first.Revision}, {second.Revision}");

        var svc = new CompactionService(new StubCompleter(), factory);
        var messages = BuildHistory(24);
        var plan1 = await svc.PreviewAsync(new CompactRequest
        {
            ChatId = "chat-rev",
            ProjectId = "p-rev",
            Messages = messages,
            KeepRecent = 6,
            ChunkTokens = 500
        });
        Check(plan1.CoveredToSeq > 0, "preview must cover a prefix");
        Check(!plan1.IsNoOp, "preview unexpectedly reported a no-op");
        Check(plan1.Summary.Contains("## Project Overview", StringComparison.Ordinal),
            "compaction summary is missing required sections");

        var apply1 = await svc.ApplyAsync(plan1);
        Check(apply1.Applied, "first apply must write state");
        Check(apply1.State?.Revision == 1, "first apply revision must be 1");

        var applyAgain = await svc.ApplyAsync(plan1);
        Check(applyAgain.AlreadyApplied, "re-applying the same covered_to_seq must be idempotent");
        Check((await store.GetContextStateAsync("chat-rev"))?.Revision == 1, "idempotent apply must not bump revision");

        var more = messages.Concat(BuildHistory(30).Select(m => new ContextMessage(
            "x" + m.Id, m.Seq + 30, m.Role, m.Content))).ToList();
        var plan2 = await svc.PreviewAsync(new CompactRequest
        {
            ChatId = "chat-rev",
            ProjectId = "p-rev",
            Messages = more,
            KeepRecent = 6,
            ChunkTokens = 500
        });
        Check(plan2.CoveredToSeq > plan1.CoveredToSeq, "second preview must advance coverage");
        var apply2 = await svc.ApplyAsync(plan2);
        Check(apply2.Applied && apply2.State?.Revision == 2, "second apply must bump the revision");

        var undo = await svc.UndoAsync("chat-rev");
        Check(undo.Restored, "undo must restore the previous state");
        Check(undo.State?.CoveredToSeq == plan1.CoveredToSeq,
            "undo must restore the previous covered_to_seq");
    }

    private static async Task FtsIsolationTest(IContextConnectionFactory factory)
    {
        var retrieval = new ContextRetrieval(factory);
        await retrieval.IndexMessagesAsync("chat-A", new[]
        {
            new ContextMessage("a1", 1, "user", "alpha beta shared-topic zebracorn")
        });
        await retrieval.IndexMessagesAsync("chat-B", new[]
        {
            new ContextMessage("b1", 1, "user", "alpha gamma shared-topic")
        });

        var hitsA = await retrieval.SearchAsync("chat-A", "alpha", 5);
        Check(hitsA.Count > 0 && hitsA.All(h => h.MessageId == "a1"),
            "chat-A search leaked messages from another chat");

        var hitsB = await retrieval.SearchAsync("chat-B", "alpha", 5);
        Check(hitsB.Count > 0 && hitsB.All(h => h.MessageId == "b1"),
            "chat-B search leaked messages from another chat");

        var betaInB = await retrieval.SearchAsync("chat-B", "zebracorn", 5);
        Check(betaInB.Count == 0, "per-chat isolation failed for a term unique to chat-A");
    }

    private static async Task FtsFallbackTest(IContextConnectionFactory factory)
    {
        var retrieval = new ContextRetrieval(factory, forceLike: true);
        await retrieval.IndexMessagesAsync("chat-C", new[]
        {
            new ContextMessage("c1", 1, "user", "delta epsilon fallback-only-token")
        });

        var hits = await retrieval.SearchAsync("chat-C", "fallback-only-token", 5);
        Check(!retrieval.FtsAvailable, "forced LIKE mode must not report FTS availability");
        Check(hits.Count == 1 && hits[0].MessageId == "c1", "LIKE fallback did not return the indexed message");
    }

    private static async Task MemoryDigestTest(IContextConnectionFactory factory)
    {
        var store = new ProjectMemoryStore(factory);
        await store.EnsureProjectAsync("p-digest", "digest", null);
        await store.PutSectionAsync("p-digest", "Project Overview", "alpha");
        await store.PutSectionAsync("p-digest", "Known Bugs", "beta");

        var d1 = await store.BuildDigestAsync("p-digest", 800);
        var d2 = await store.BuildDigestAsync("p-digest", 800);
        Check(string.Equals(d1.Text, d2.Text, StringComparison.Ordinal),
            "digest must be byte-identical for the same revision set");
        Check(d1.Revision == d2.Revision && d1.Revision > 0, "digest revision must be stable and positive");

        var rev1 = d1.Revision;
        await store.PutSectionAsync("p-digest", "Known Bugs", "gamma");
        var d3 = await store.BuildDigestAsync("p-digest", 800);
        Check(d3.Revision > rev1, "digest revision must advance only on a section write");
        Check(!string.Equals(d1.Text, d3.Text, StringComparison.Ordinal),
            "digest content must change when a section is written");

        var stable = ContextAssembler.Build(new ContextAssemblyRequest
        {
            SystemPrompt = "sys",
            MemoryDigest = d1.Text,
            MemoryRevision = d1.Revision,
            PreviousMemoryRevision = rev1,
            History = BuildHistory(3),
            KeepRecent = 3
        });
        Check(stable.MemoryRevision == d1.Revision && !stable.PrefixInvalidated,
            "same memory revision must not invalidate the prefix");
        Check(stable.Messages.Count > 1 && stable.Messages[1].Id == "ctx:memory",
            "memory digest must stay at the stable start of the system context");

        var changed = ContextAssembler.Build(new ContextAssemblyRequest
        {
            SystemPrompt = "sys",
            MemoryDigest = d3.Text,
            MemoryRevision = d3.Revision,
            PreviousMemoryRevision = d1.Revision,
            History = BuildHistory(3),
            KeepRecent = 3
        });
        Check(changed.PrefixInvalidated, "a changed memory revision must invalidate the prefix");
    }

    private static void AssemblerDeterminismTest()
    {
        var history = BuildHistory(10);
        var request = new ContextAssemblyRequest
        {
            SystemPrompt = "You are Lolik.",
            MemoryDigest = "## Project Overview\n- test",
            Summary = "## Current Project State\n- test",
            CoveredToSeq = 4,
            History = history,
            KeepRecent = 3,
            PendingTasks = "- ship it"
        };

        var a = ContextAssembler.Build(request);
        var b = ContextAssembler.Build(request);

        Check(a.Messages.Count == b.Messages.Count, "assembler output is not deterministic");
        for (var i = 0; i < a.Messages.Count; i++)
        {
            Check(a.Messages[i].Role == b.Messages[i].Role, "role order changed");
            Check(a.Messages[i].Content == b.Messages[i].Content, "message content changed between identical builds");
            Check(a.Messages[i].Id == b.Messages[i].Id, "message ids changed between identical builds");
        }
        Check(a.Messages[0].Role == "system" && a.Messages[0].Content == "You are Lolik.",
            "system prompt must stay first and stable");
        Check(a.Breakdown.Total == a.Segments.Sum(s => s.Tokens), "breakdown total must equal segment sum");
    }

    private static void BudgetTest()
    {
        // ok / auto-apply: 90% used, 34% freed, cheap re-prefill, cache not winning.
        var normal = ContextBudget.Evaluate(new ContextBudgetInput
        {
            EffectiveContext = 65536,
            UsedTokens = 59000,
            SessionTokens = 59000,
            EstimatedTokensFreed = 20000,
            EstimatedTokensAfter = 39000,
            ReusedTokens = 1000,
            UserTurnsSinceCompact = 10
        });
        Check(normal.Reason == "ok" && normal.Decision == "auto-apply", "auto-apply case failed");
        Check(normal.ShouldApply && normal.AutoApplyAllowed, "90% usage with good savings should auto-apply");
        Check(!normal.OverflowGuard && !normal.OverflowWarning, "normal case must not be an overflow");
        Check(normal.ManualAllowed, "manual compact must remain allowed");
        Check(normal.Reserve == Math.Max(1024, (int)Math.Ceiling(65536 * 0.08)), "reserve formula changed");
        Check(normal.EstimatedRePrefillSeconds > 0, "re-prefill estimate must be exposed");

        // Prefix cache winning: 84% used, 72% reused -> suggestion only, no auto compact.
        var cacheWinning = ContextBudget.Evaluate(new ContextBudgetInput
        {
            EffectiveContext = 65536,
            UsedTokens = 55000,
            SessionTokens = 55000,
            EstimatedTokensFreed = 20000,
            EstimatedTokensAfter = 35000,
            ReusedTokens = 40000,
            UserTurnsSinceCompact = 10
        });
        Check(cacheWinning.Reason == "prefix_reuse_winning", "cache-winning reason missing");
        Check(cacheWinning.ShouldSuggest && !cacheWinning.ShouldApply, "cache-winning must not auto-compact");
        Check(cacheWinning.Decision == "suggest", "cache-winning decision should be suggestion");

        // Cost too high: only 8.5% freed at 90% used -> suggestion stays visible, manual allowed.
        var cheap = ContextBudget.Evaluate(new ContextBudgetInput
        {
            EffectiveContext = 65536,
            UsedTokens = 59000,
            SessionTokens = 59000,
            EstimatedTokensFreed = 5000,
            EstimatedTokensAfter = 54000,
            ReusedTokens = 0,
            UserTurnsSinceCompact = 10
        });
        Check(cheap.Reason == "cost_too_high", "cost_too_high reason missing");
        Check(cheap.ShouldSuggest && !cheap.ShouldApply, "costly auto-compact must not run");
        Check(cheap.ManualAllowed, "manual compact must ignore cost guard");

        // Cooldown: a compact 2 minutes ago.
        var cooldown = ContextBudget.Evaluate(new ContextBudgetInput
        {
            EffectiveContext = 65536,
            UsedTokens = 59000,
            SessionTokens = 59000,
            EstimatedTokensFreed = 20000,
            EstimatedTokensAfter = 39000,
            ReusedTokens = 0,
            LastCompactAt = DateTime.UtcNow.AddMinutes(-2),
            UserTurnsSinceCompact = 10
        });
        Check(cooldown.Reason == "cooldown" && cooldown.IsBlocked, "cooldown guard failed");
        Check(!cooldown.ShouldApply, "cooldown must block auto-apply");

        // Hard-overflow override: 97.6% used would otherwise be cost_too_high.
        var overflow = ContextBudget.Evaluate(new ContextBudgetInput
        {
            EffectiveContext = 65536,
            UsedTokens = 64000,
            SessionTokens = 64000,
            EstimatedTokensFreed = 1000,
            EstimatedTokensAfter = 63000,
            ReusedTokens = 60000,
            UserTurnsSinceCompact = 10
        });
        Check(overflow.OverflowGuard && overflow.Reason == "overflow_guard", "overflow guard did not fire");
        Check(overflow.Decision == "auto-apply" && overflow.ShouldApply,
            "overflow guard must allow immediate auto-compact");

        // Same overflow with auto-compact disabled: loud warning, one-click manual action.
        var overflowDisabled = ContextBudget.Evaluate(new ContextBudgetInput
        {
            EffectiveContext = 65536,
            UsedTokens = 64000,
            SessionTokens = 64000,
            EstimatedTokensFreed = 1000,
            EstimatedTokensAfter = 63000,
            ReusedTokens = 60000,
            UserTurnsSinceCompact = 10,
            AutoCompactEnabled = false
        });
        Check(overflowDisabled.OverflowWarning && overflowDisabled.Reason == "overflow_guard",
            "disabled auto-compact must raise the overflow warning");
        Check(!overflowDisabled.ShouldApply && overflowDisabled.ManualAllowed,
            "disabled auto-compact must leave manual Compact available");

        // Reserve-margin overflow at only 91% used.
        var marginOverflow = ContextBudget.Evaluate(new ContextBudgetInput
        {
            EffectiveContext = 100000,
            UsedTokens = 91000,
            SessionTokens = 91000,
            EstimatedTokensFreed = 1000,
            EstimatedTokensAfter = 90000,
            ReusedTokens = 0,
            UserTurnsSinceCompact = 10
        });
        Check(marginOverflow.OverflowGuard, "reserve-margin overflow must be detected");

        // Below threshold.
        var low = ContextBudget.Evaluate(new ContextBudgetInput
        {
            EffectiveContext = 65536,
            UsedTokens = 30000,
            SessionTokens = 30000,
            ReusedTokens = 0,
            UserTurnsSinceCompact = 10
        });
        Check(low.Reason == "below_threshold" && !low.ShouldApply, "below_threshold case failed");

        // Re-prefill > 90 s at the measured 1000 t/s rate.
        var expensive = ContextBudget.Evaluate(new ContextBudgetInput
        {
            EffectiveContext = 262144,
            UsedTokens = 240000,
            SessionTokens = 240000,
            EstimatedTokensFreed = 80000,
            EstimatedTokensAfter = 160000,
            PrefillTps = 1000,
            UserTurnsSinceCompact = 10
        });
        Check(expensive.Reason == "cost_too_high", "slow re-prefill must be cost_too_high");
        Check(expensive.EstimatedRePrefillSeconds > 90, "slow re-prefill estimate is wrong");

        var shortSession = ContextBudget.Evaluate(new ContextBudgetInput
        {
            EffectiveContext = 65536,
            UsedTokens = 60000,
            SessionTokens = 4000
        });
        Check(shortSession.IsBlocked && shortSession.SkipReason == "session-below-8k",
            "session < 8k must be skipped");

        var streaming = ContextBudget.Evaluate(new ContextBudgetInput
        {
            EffectiveContext = 65536,
            UsedTokens = 60000,
            SessionTokens = 60000,
            IsStreaming = true
        });
        Check(streaming.IsBlocked && streaming.SkipReason == "streaming", "streaming must be skipped");
        Check(!streaming.ManualAllowed, "manual compact must also wait for streaming to stop");

        var covered = ContextBudget.Evaluate(new ContextBudgetInput
        {
            EffectiveContext = 65536,
            UsedTokens = 60000,
            SessionTokens = 60000,
            CurrentCoveredToSeq = 100,
            CandidateCoveredToSeq = 100,
            UserTurnsSinceCompact = 10
        });
        Check(covered.IsBlocked && covered.SkipReason == "already-covered", "covered_to_seq guard failed");
    }

    // ---- support --------------------------------------------------------------------------

    private static List<ContextMessage> BuildHistory(int count)
    {
        var list = new List<ContextMessage>();
        for (var i = 1; i <= count; i++)
        {
            var body = i % 2 == 0
                ? "assistant reply number " + i + " with some detail."
                : "user question number " + i + " with some detail.";
            list.Add(new ContextMessage("h" + i, i, i % 2 == 0 ? "assistant" : "user", body));
        }
        return list;
    }

    private static void Run(SelfTestReport report, string name, Action test)
    {
        try
        {
            test();
            report.Results.Add(new SelfTestCaseResult { Name = name, Passed = true });
        }
        catch (Exception ex)
        {
            report.Results.Add(new SelfTestCaseResult
            {
                Name = name,
                Passed = false,
                Detail = ex.Message
            });
        }
    }

    private static void RunAsync(SelfTestReport report, string name, Func<Task> test) =>
        Run(report, name, () => test().GetAwaiter().GetResult());

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class StubCompleter : ILocalCompleter
    {
        public Task<string> CompleteAsync(string system, string user, int maxTokens, CancellationToken ct)
        {
            var sb = new StringBuilder();
            foreach (var section in ContextSections.All)
                sb.Append(section).Append('\n').Append("- stub fact for ").Append(section).Append('\n');
            return Task.FromResult(sb.ToString());
        }
    }
}
#endif
