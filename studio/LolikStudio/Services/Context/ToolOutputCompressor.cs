using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LolikStudio.Models;

namespace LolikStudio.Services.Context;

/// <summary>
/// Deterministic tool/log compression for the <em>working context only</em>. The original
/// message row is never modified; the raw text is written to
/// <c>%LOCALAPPDATA%\LolikLLM\context\raw\&lt;sha8&gt;.txt</c> and the compressed block
/// carries that reference.
///
/// Algorithm (from docs/CONTEXT_ENGINE.md):
///   1. drop ANSI escapes and carriage-return progress,
///   2. collapse consecutive duplicate lines with a <c>(xN)</c> counter,
///   3. keep every line matching error/warn/fail/exception/timeout/panic/traceback or
///      <c>at file:line</c>,
///   4. keep the first 30 and last 60 remaining lines,
///   5. insert an explicit omission marker for dropped ranges.
/// </summary>
public sealed class ToolOutputCompressor
{
    public const int DefaultThresholdChars = 4096;

    private const int HeadLines = 30;
    private const int TailLines = 60;

    // CSI/OSC/2-char ANSI escapes. Covers colour codes and window-title sequences.
    private static readonly Regex Ansi = new(
        @"\u001B\][^\u0007]*(?:\u0007|\u001B\\)|\u001B\[[0-?]*[ -/]*[@-~]|\u001B[@-Z\\-_]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Sensitive = new(
        @"\b(error|err|warn(?:ing)?|fail(?:ed|ure|ing)?|exception|timeout|timed out|panic|fatal|traceback|critical)\b|at\s+\S+.*:\d+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public ToolOutputCompressor(string? rawDirectory = null)
    {
        RawDirectory = rawDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LolikLLM", "context", "raw");
    }

    public string RawDirectory { get; }
    public int ThresholdChars { get; init; } = DefaultThresholdChars;

    public bool ShouldCompress(string? text) =>
        !string.IsNullOrEmpty(text) && text.Length > ThresholdChars;

    /// <summary>Compresses any non-empty text. Call <see cref="ShouldCompress"/> first in hot paths.</summary>
    public CompressionResult Compress(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new CompressionResult
            {
                Applied = false,
                CompressedText = text ?? "",
                OriginalChars = text?.Length ?? 0,
                CompressedChars = text?.Length ?? 0
            };
        }

        var sha = Sha256Hex(text);
        var path = SaveRaw(text, sha);

        var normalized = NormalizeLines(text);
        var collapsed = CollapseConsecutive(normalized);

        var keep = new bool[collapsed.Count];
        var total = collapsed.Count;
        for (var i = 0; i < total; i++)
        {
            if (i < HeadLines || i >= total - TailLines || IsSensitive(collapsed[i].Line))
                keep[i] = true;
        }

        var sb = new StringBuilder(text.Length / 4 + 256);
        var header = $"[log compressed: {text.Length:N0} -> pending chars; raw: {path}]";

        var omitted = 0;
        var keptLines = 0;
        for (var i = 0; i < total; i++)
        {
            if (!keep[i])
            {
                omitted++;
                continue;
            }

            if (omitted > 0)
            {
                sb.Append("... (").Append(omitted).Append(" lines omitted) ...\n");
                omitted = 0;
            }

            sb.Append(collapsed[i].Line);
            if (collapsed[i].Count > 1)
                sb.Append(" (x").Append(collapsed[i].Count).Append(')');
            sb.Append('\n');
            keptLines++;
        }
        if (omitted > 0)
            sb.Append("... (").Append(omitted).Append(" lines omitted) ...\n");

        var body = sb.ToString();
        header = $"[log compressed: {text.Length:N0} -> {body.Length:N0} chars; raw: {path}]";
        var compressed = header + "\n" + body;

        return new CompressionResult
        {
            Applied = true,
            CompressedText = compressed,
            RawPath = path,
            Sha256 = sha,
            OriginalChars = text.Length,
            CompressedChars = compressed.Length,
            OriginalLines = CountLines(text),
            CompressedLines = keptLines
        };
    }

    public static string StripAnsi(string text) => Ansi.Replace(text, "");

    /// <summary>
    /// Splits on <c>\n</c>, keeps the final CR-separated progress state of each line,
    /// strips ANSI, trims trailing whitespace and drops blank lines.
    /// </summary>
    public static List<string> NormalizeLines(string text)
    {
        var result = new List<string>();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine;
            var cr = line.LastIndexOf('\r');
            if (cr >= 0) line = line[(cr + 1)..];
            line = StripAnsi(line).TrimEnd();
            if (line.Length == 0) continue;
            result.Add(line);
        }
        return result;
    }

    public static List<LineCount> CollapseConsecutive(IReadOnlyList<string> lines)
    {
        var result = new List<LineCount>(lines.Count);
        foreach (var line in lines)
        {
            if (result.Count > 0 && string.Equals(result[^1].Line, line, StringComparison.Ordinal))
            {
                result[^1] = result[^1] with { Count = result[^1].Count + 1 };
            }
            else
            {
                result.Add(new LineCount(line, 1));
            }
        }
        return result;
    }

    public static bool IsSensitive(string line) => Sensitive.IsMatch(line);

    public readonly record struct LineCount(string Line, int Count);

    private string SaveRaw(string text, string sha)
    {
        var dir = RawDirectory;
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, sha[..8] + ".txt");
        if (!File.Exists(file))
        {
            File.WriteAllText(file, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        return file;
    }

    private static int CountLines(string text)
    {
        if (text.Length == 0) return 0;
        var n = 1;
        foreach (var c in text)
            if (c == '\n') n++;
        return n;
    }

    public static string Sha256Hex(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }
}
