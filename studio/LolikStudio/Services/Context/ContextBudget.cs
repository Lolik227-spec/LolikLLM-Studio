using LolikStudio.Models;

namespace LolikStudio.Services.Context;

/// <summary>Inputs for <see cref="ContextBudget.Evaluate"/>.</summary>
public sealed class ContextBudgetInput
{
    public int EffectiveContext { get; init; }
    public int UsedTokens { get; init; }

    /// <summary>Estimated size of the whole session (used for the &lt; 8k skip rule).</summary>
    public int SessionTokens { get; init; }

    public bool IsStreaming { get; init; }
    public bool PreviousFailed { get; init; }
    public DateTime? LastCompactAt { get; init; }
    public int UserTurnsSinceCompact { get; init; }

    /// <summary>Coverage already persisted in context_state.</summary>
    public long CurrentCoveredToSeq { get; init; }

    /// <summary>Coverage the candidate compaction would write; guards double compaction.</summary>
    public long? CandidateCoveredToSeq { get; init; }

    /// <summary>Estimated tokens the candidate compaction would free.</summary>
    public int EstimatedTokensFreed { get; init; }

    /// <summary>Estimated prompt tokens after the candidate compaction (summary + kept tail).</summary>
    public int EstimatedTokensAfter { get; init; }

    /// <summary>Tokens served from the slot cache on the last request.</summary>
    public int ReusedTokens { get; init; }

    /// <summary>Prompt tokens of the last request; the reuse denominator when known.</summary>
    public int PromptTokens { get; init; }

    /// <summary>Measured prefill rate; injected, defaults to 1200 t/s.</summary>
    public double PrefillTps { get; init; } = ContextBudget.DefaultPrefillTps;

    /// <summary>User's auto-compact toggle. Disabling never truncates; it raises a warning.</summary>
    public bool AutoCompactEnabled { get; init; } = true;

    public DateTime? Now { get; init; }
    public double SuggestThreshold { get; init; } = 0.70;
    public double PrepareThreshold { get; init; } = 0.80;
    public double ApplyThreshold { get; init; } = 0.90;
}

/// <summary>
/// Computes context pressure and the 0.70 / 0.80 / 0.90 decisions from
/// <c>docs/CONTEXT_ENGINE.md</c>, plus the auto-compact prefix-cache policy.
///
/// Compaction rewrites the prompt prefix, so the hybrid GDN model must re-prefill the whole
/// new prompt at roughly 1000–2000 t/s. Automatic compaction is therefore only allowed when
/// the saved prefix-reuse cost clearly outweighs that re-prefill. Manual Compact is never
/// blocked by these guards (only by streaming), and the result always carries a one-line
/// reason for the UI.
/// </summary>
public static class ContextBudget
{
    public const double DefaultSuggestThreshold = 0.70;
    public const double DefaultPrepareThreshold = 0.80;
    public const double DefaultApplyThreshold = 0.90;
    public const int MinSessionTokens = 8000;
    public static readonly TimeSpan MinCompactAge = TimeSpan.FromMinutes(10);
    public const int MinUserTurnsSinceCompact = 6;

    /// <summary>Measured long-prefill rate for the hybrid model (tokens/second).</summary>
    public const double DefaultPrefillTps = 1200;

    /// <summary>A compaction must free at least this share of the prompt to be auto-applied.</summary>
    public const double MinFreedShare = 0.25;

    /// <summary>Re-prefill above this bound is never auto-charged.</summary>
    public const double MaxAutoRePrefillSeconds = 90.0;

    /// <summary>When the slot cache already serves at least this share, the cache is winning.</summary>
    public const double CacheWinningReuseShare = 0.60;

    /// <summary>Hard-overflow override: remaining &lt;= reserve + this margin.</summary>
    public const int OverflowReserveMargin = 1024;

    /// <summary>Hard-overflow override: used &gt;= this fraction of the effective context.</summary>
    public const double HardOverflowFraction = 0.95;

    public const string ReasonOk = "ok";
    public const string ReasonPrefixReuseWinning = "prefix_reuse_winning";
    public const string ReasonCostTooHigh = "cost_too_high";
    public const string ReasonCooldown = "cooldown";
    public const string ReasonBelowThreshold = "below_threshold";
    public const string ReasonOverflowGuard = "overflow_guard";

    public const string DecisionNone = "none";
    public const string DecisionSuggest = "suggest";
    public const string DecisionPrepare = "prepare";
    public const string DecisionAutoApply = "auto-apply";

    /// <summary>Reserve = max(1024, 8% of the effective context).</summary>
    public static int ReserveFor(int effectiveContext) =>
        Math.Max(1024, (int)Math.Ceiling(Math.Max(0, effectiveContext) * 0.08));

    /// <summary>Estimated seconds to re-prefill <paramref name="estimatedTokens"/>.</summary>
    public static double RePrefillCostSeconds(int estimatedTokens, double prefillTps = DefaultPrefillTps)
    {
        var rate = prefillTps <= 0 ? DefaultPrefillTps : prefillTps;
        return Math.Max(0, estimatedTokens) / rate;
    }

    public static ContextBudgetResult Evaluate(ContextBudgetInput input)
    {
        var effective = Math.Max(1, input.EffectiveContext);
        var reserve = ReserveFor(effective);
        var used = Math.Max(0, input.UsedTokens);
        var remaining = Math.Max(0, effective - used);
        var percent = used * 100.0 / effective;
        var ratio = used / (double)effective;
        var now = input.Now ?? DateTime.UtcNow;

        var hardReason = SkipReason(input, effective, now);
        var hardBlocked = hardReason != null;

        // Reuse only covers the prompt; dividing by prompt+completion would understate it.
        var reuseDenominator = input.PromptTokens > 0 ? input.PromptTokens : used;
        var reusedShare = reuseDenominator > 0
            ? Math.Clamp(input.ReusedTokens / (double)reuseDenominator, 0, 1)
            : 0;
        var after = input.EstimatedTokensAfter > 0
            ? input.EstimatedTokensAfter
            : Math.Max(0, used - Math.Max(0, input.EstimatedTokensFreed));
        var rePrefill = RePrefillCostSeconds(after, input.PrefillTps);
        var freedShare = used > 0 ? Math.Max(0, input.EstimatedTokensFreed) / (double)used : 0;

        var reason = PolicyReason(input, ratio, freedShare, rePrefill, reusedShare, now);

        // Hard-overflow override: session continuity beats cache. Streaming/too-short/already
        // covered still cannot be auto-compacted, but a disabled toggle gets a loud warning.
        var overflow = remaining <= reserve + OverflowReserveMargin
                       || used >= effective * HardOverflowFraction;
        var overflowBlocking = hardReason is "streaming" or "session-below-8k" or "already-covered";
        var overflowGuard = false;
        var overflowWarning = false;
        var autoAllowed = false;
        var decision = DecisionNone;

        if (overflow && !overflowBlocking)
        {
            reason = ReasonOverflowGuard;
            if (input.AutoCompactEnabled)
            {
                autoAllowed = true;
                overflowGuard = true;
                decision = DecisionAutoApply;
            }
            else
            {
                overflowWarning = true;
                decision = DecisionSuggest;
            }
        }
        else if (overflow)
        {
            overflowWarning = true;
        }

        if (!autoAllowed && !overflowGuard)
        {
            autoAllowed = !hardBlocked && ratio >= input.ApplyThreshold &&
                          reason == ReasonOk && remaining > 0;
            if (!hardBlocked && ratio >= input.SuggestThreshold)
            {
                if (autoAllowed) decision = DecisionAutoApply;
                else if (ratio >= input.PrepareThreshold && reason == ReasonOk) decision = DecisionPrepare;
                else decision = DecisionSuggest;
            }
        }
        if (overflow && !overflowGuard) overflowWarning = true;

        // The overflow guard overrides the hard skip (e.g. "cooldown"); the panel must not
        // keep showing a stale reason after the guard actually ran.
        var skipReason = overflowGuard ? null : hardReason;

        // The 0.90 suggestion (or a hard-overflow warning) stays visible when not automatic.
        var suggestVisible = overflow || (!hardBlocked && ratio >= input.SuggestThreshold);

        return new ContextBudgetResult
        {
            EffectiveContext = effective,
            Reserve = reserve,
            Used = used,
            Remaining = remaining,
            SessionTokens = Math.Max(0, input.SessionTokens),
            Percent = Math.Round(percent, 1),
            SuggestedAt = input.SuggestThreshold,
            PrepareAt = input.PrepareThreshold,
            ApplyAt = input.ApplyThreshold,
            IsBlocked = hardBlocked,
            SkipReason = skipReason,
            ShouldSuggest = suggestVisible,
            ShouldPrepare = !hardBlocked && ratio >= input.PrepareThreshold && reason == ReasonOk,
            ShouldApply = autoAllowed,
            AutoApplyAllowed = autoAllowed,
            ManualAllowed = !input.IsStreaming,
            Decision = decision,
            Reason = reason,
            OverflowGuard = overflowGuard,
            OverflowWarning = overflowWarning,
            AutoCompactEnabled = input.AutoCompactEnabled,
            PrefillTps = input.PrefillTps <= 0 ? DefaultPrefillTps : input.PrefillTps,
            EstimatedRePrefillSeconds = Math.Round(rePrefill, 2),
            ReusedShare = Math.Round(reusedShare, 3),
            EvaluatedAt = now
        };
    }

    private static string PolicyReason(
        ContextBudgetInput input,
        double ratio,
        double freedShare,
        double rePrefillSeconds,
        double reusedShare,
        DateTime now)
    {
        if (input.LastCompactAt is { } last && now - last < MinCompactAge)
            return ReasonCooldown;
        if (input.LastCompactAt != null && input.UserTurnsSinceCompact < MinUserTurnsSinceCompact)
            return ReasonCooldown;

        // Below the hard threshold the cache is still winning: don't churn the prefix.
        if (ratio < input.ApplyThreshold && reusedShare >= CacheWinningReuseShare)
            return ReasonPrefixReuseWinning;

        if (ratio < input.ApplyThreshold)
            return ReasonBelowThreshold;

        if (freedShare < MinFreedShare || rePrefillSeconds > MaxAutoRePrefillSeconds)
            return ReasonCostTooHigh;

        return ReasonOk;
    }

    private static string? SkipReason(ContextBudgetInput input, int effective, DateTime now)
    {
        // Contract skip rules; order is deliberate so the most actionable reason surfaces.
        if (effective < MinSessionTokens)
            return "session-below-8k";
        if (input.SessionTokens > 0 && input.SessionTokens < MinSessionTokens)
            return "session-below-8k";
        if (input.IsStreaming)
            return "streaming";
        if (input.PreviousFailed)
            return "previous-compact-failed";

        if (input.LastCompactAt is { } last)
        {
            if (now - last < MinCompactAge)
                return "recent-compact-time";
            if (input.UserTurnsSinceCompact < MinUserTurnsSinceCompact)
                return "recent-compact-turns";
        }

        if (input.CandidateCoveredToSeq is { } candidate &&
            candidate <= input.CurrentCoveredToSeq)
            return "already-covered";

        return null;
    }
}
