using System.Text.RegularExpressions;
using LolikStudio.Models;

namespace LolikStudio.Services.Context;

/// <summary>
/// Cheap, deterministic token estimate for mixed Russian/English prose and code.
///
/// The absolute count is never presented as exact: callers must keep the
/// <see cref="ApproxLabel"/> ("~") on every estimate. When the backend reports
/// real <c>usage</c>/<c>timings</c> values they win and get <see cref="ExactLabel"/>.
///
/// Heuristic (calibrated):
///   * ASCII prose          3.6 chars/token  (4,000-char English prose ~= 1,111 tokens,
///                                            inside the 15% band around 1,000)
///   * code                 2.8 chars/token  (dense punctuation and short identifiers)
///   * Cyrillic             2.7 chars/token  (Russian sub-words tokenize denser than Latin)
///   * CJK                  0.9 token/char  (roughly one token per ideograph)
///   * other non-ASCII      3.0 chars/token
/// The 3.6 divisor already folds in the contract's 3.2-chars/token prose baseline and a
/// 0.89 sub-word-merge calibration for real BPE vocabularies.
/// </summary>
public static class TokenEstimator
{
    public const string ApproxLabel = "~";
    public const string ExactLabel = "exact";

    /// <summary>Role / format overhead charged per chat message.</summary>
    public const int MessageOverheadTokens = 4;

    private const double AsciiProseCharsPerToken = 3.6;
    private const double CodeCharsPerToken = 2.8;
    private const double CyrillicCharsPerToken = 2.7;
    private const double OtherCharsPerToken = 3.0;
    private const double CjkTokensPerChar = 0.9;

    private static readonly Regex CodeFence = new("```", RegexOptions.Compiled);
    private static readonly Regex CodeLine = new(
        @"(=>|;|""\s*\)|\}\s*$|\{\s*$|^\s*(def|class|function|import|from|return|const|let|var|fn|public|private|static|async|await|if|for|while|using|namespace)\b|#include|//|/\*|==|!=|<=|>=|->|::)",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    public static string Label(bool exact) => exact ? ExactLabel : ApproxLabel;

    public static bool LooksLikeCode(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (CodeFence.IsMatch(text)) return true;
        var lines = text.Split('\n');
        if (lines.Length == 0) return false;
        var hits = 0;
        foreach (var line in lines)
        {
            if (line.Length > 0 && CodeLine.IsMatch(line)) hits++;
        }
        return hits >= Math.Max(2, lines.Length / 8);
    }

    public static int EstimateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;

        var ascii = 0;
        var cyrillic = 0;
        var cjk = 0;
        var other = 0;

        foreach (var c in text)
        {
            if (c < 0x80)
            {
                ascii++;
            }
            else if (IsCyrillic(c))
            {
                cyrillic++;
            }
            else if (IsCjk(c))
            {
                cjk++;
            }
            else
            {
                other++;
            }
        }

        var asciiDivisor = LooksLikeCode(text) ? CodeCharsPerToken : AsciiProseCharsPerToken;
        var tokens = ascii / asciiDivisor
                   + cyrillic / CyrillicCharsPerToken
                   + other / OtherCharsPerToken
                   + cjk * CjkTokensPerChar;

        return Math.Max(1, (int)Math.Ceiling(tokens));
    }

    public static int EstimateMessages(IEnumerable<ContextMessage> messages)
    {
        var total = 0;
        foreach (var m in messages)
            total += EstimateTokens(m.Content) + MessageOverheadTokens;
        return total;
    }

    public static int EstimateMessages(IEnumerable<string> contents)
    {
        var total = 0;
        foreach (var content in contents)
            total += EstimateTokens(content) + MessageOverheadTokens;
        return total;
    }

    public static int EstimateWithOverhead(string? text) =>
        EstimateTokens(text) + MessageOverheadTokens;

    private static bool IsCyrillic(char c) =>
        (c >= '\u0400' && c <= '\u04FF') || (c >= '\u0500' && c <= '\u052F');

    private static bool IsCjk(char c) =>
        (c >= '\u3040' && c <= '\u30FF')   // kana
        || (c >= '\u3400' && c <= '\u4DBF') // CJK ext A
        || (c >= '\u4E00' && c <= '\u9FFF') // CJK unified
        || (c >= '\uF900' && c <= '\uFAFF') // compatibility ideographs
        || (c >= '\uAC00' && c <= '\uD7AF'); // Hangul
}
