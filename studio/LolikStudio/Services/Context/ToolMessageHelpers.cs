using System.Text.RegularExpressions;
using LolikStudio.Models;

namespace LolikStudio.Services.Context;

/// <summary>Detection and compression of tool/log-like messages for the working context.</summary>
public static class ToolMessageHelpers
{
    public const int DefaultThresholdChars = 4096;
    public const double MarkerRatioThreshold = 0.30;

    private static readonly Regex Marker = new(
        @"\b(error|warn(?:ing)?|fail(?:ed|ure|ing)?|exception|timeout|timed out|panic|fatal|traceback|critical)\b"
        + @"|at\s+\S+.*:\d+"
        + @"|^\s*\d+%\s*$|\d{1,3}%"
        + @"|^\s*\[[#=>\.\-\s]+\]\s*\d*"
        + @"|\b(iter|iteration|step|epoch|batch|chunk|progress|downloading|eta|remaining|bytes|tokens?/s)\b"
        + @"|\b\d+\s*/\s*\d+\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline);

    public static bool IsToolLike(ContextMessage message) =>
        IsToolLike(message.Role, message.Content);

    public static bool IsToolLike(string? role, string? content)
    {
        if (string.Equals(role, "tool", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.IsNullOrEmpty(content) || content.Length <= DefaultThresholdChars) return false;
        return MarkerRatio(content) >= MarkerRatioThreshold;
    }

    /// <summary>Fraction of non-empty lines that look like progress or error telemetry.</summary>
    public static double MarkerRatio(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var lines = text.Split('\n');
        var nonEmpty = 0;
        var marked = 0;
        foreach (var line in lines)
        {
            if (line.Length == 0 || (line.Length == 1 && line[0] == '\r')) continue;
            nonEmpty++;
            if (Marker.IsMatch(line) || line.Contains('\r')) marked++;
        }
        return nonEmpty == 0 ? 0 : marked / (double)nonEmpty;
    }

    /// <summary>
    /// Returns the compressed working-context form for a tool-like oversized message,
    /// or <c>null</c> when the message should be passed through unchanged.
    /// </summary>
    public static CompressionResult? CompressForWorkingContext(
        ContextMessage message,
        ToolOutputCompressor compressor,
        int thresholdChars = DefaultThresholdChars)
    {
        if (!IsToolLike(message)) return null;
        if (string.IsNullOrEmpty(message.Content) || message.Content.Length <= thresholdChars) return null;
        return compressor.Compress(message.Content);
    }
}
