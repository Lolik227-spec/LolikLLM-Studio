using System.Text;
using System.Text.RegularExpressions;

namespace LolikStudio.Markdown;

public abstract record MdBlock;
public sealed record MdHeading(int Level, string Text) : MdBlock;
public sealed record MdParagraph(string Text) : MdBlock;
public sealed record MdCodeBlock(string Language, string Code) : MdBlock;
public sealed record MdQuote(string Text) : MdBlock;
public sealed record MdRule : MdBlock;
public sealed record MdListItem(int Level, bool Ordered, int Number, string Text);
public sealed record MdList(IReadOnlyList<MdListItem> Items) : MdBlock;
public sealed record MdTable(IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string>> Rows) : MdBlock;

public enum MdSpanStyle
{
    Plain,
    Bold,
    Italic,
    BoldItalic,
    Code,
    Strike,
    Link
}

public sealed record MdSpan(string Text, MdSpanStyle Style, string? Href = null);

public static class MarkdownParser
{
    private static readonly Regex HeadingRx = new(@"^(#{1,6})\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex HrRx = new(@"^\s{0,3}((\*\s*){3,}|(-\s*){3,}|(_\s*){3,})$", RegexOptions.Compiled);
    private static readonly Regex ListRx = new(@"^(\s*)([-*+]|\d{1,3}[.)])\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex TableSepRx = new(@"^\s*\|?[\s:\-|]+\|?\s*$", RegexOptions.Compiled);

    public static List<MdBlock> Parse(string? markdown)
    {
        var blocks = new List<MdBlock>();
        if (string.IsNullOrEmpty(markdown)) return blocks;

        var text = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ");
        var lines = text.Split('\n');
        var i = 0;

        while (i < lines.Length)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();

            if (string.IsNullOrWhiteSpace(line)) { i++; continue; }

            // Fenced code
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                var fence = trimmed[..3];
                var info = trimmed[3..].Trim();
                var lang = info.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                var sb = new StringBuilder();
                i++;
                while (i < lines.Length && !lines[i].TrimStart().StartsWith(fence, StringComparison.Ordinal))
                {
                    sb.AppendLine(lines[i]);
                    i++;
                }
                if (i < lines.Length) i++; // closing fence
                blocks.Add(new MdCodeBlock(lang, sb.ToString().TrimEnd('\n')));
                continue;
            }

            // Heading
            var hm = HeadingRx.Match(line);
            if (hm.Success)
            {
                blocks.Add(new MdHeading(hm.Groups[1].Value.Length, hm.Groups[2].Value.Trim()));
                i++;
                continue;
            }

            // Horizontal rule
            if (HrRx.IsMatch(line))
            {
                blocks.Add(new MdRule());
                i++;
                continue;
            }

            // Table: current line has a pipe and next line is a separator
            if (line.Contains('|') && i + 1 < lines.Length && TableSepRx.IsMatch(lines[i + 1]) && lines[i + 1].Contains('-'))
            {
                var headers = SplitCells(line);
                var rows = new List<IReadOnlyList<string>>();
                i += 2;
                while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]) && lines[i].Contains('|'))
                {
                    rows.Add(SplitCells(lines[i]));
                    i++;
                }
                if (headers.Count > 0)
                    blocks.Add(new MdTable(headers, rows));
                continue;
            }

            // Blockquote
            if (trimmed.StartsWith('>'))
            {
                var sb = new StringBuilder();
                while (i < lines.Length)
                {
                    var q = lines[i].TrimStart();
                    if (!q.StartsWith('>')) break;
                    var content = q.Length > 1 ? q[1..] : "";
                    if (content.StartsWith(' ')) content = content[1..];
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(content);
                    i++;
                }
                blocks.Add(new MdQuote(sb.ToString()));
                continue;
            }

            // Lists
            var lm = ListRx.Match(line);
            if (lm.Success)
            {
                var items = new List<MdListItem>();
                while (i < lines.Length)
                {
                    var m = ListRx.Match(lines[i]);
                    if (!m.Success) break;
                    int indent = m.Groups[1].Value.Length;
                    int level = Math.Min(4, indent / 2);
                    var marker = m.Groups[2].Value;
                    bool ordered = char.IsDigit(marker[0]);
                    int number = ordered ? int.Parse(marker.TrimEnd('.', ')')) : 0;
                    var itemText = m.Groups[3].Value.Trim();

                    // continuation lines (indented, not a new block)
                    i++;
                    while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]) &&
                           !ListRx.IsMatch(lines[i]) && !HeadingRx.IsMatch(lines[i]) &&
                           !lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal) &&
                           (lines[i].StartsWith("  ") || lines[i].StartsWith("\t")))
                    {
                        itemText += " " + lines[i].Trim();
                        i++;
                    }
                    items.Add(new MdListItem(level, ordered, number, itemText));
                }
                blocks.Add(new MdList(items));
                continue;
            }

            // Paragraph: collect until blank or a new block starts
            {
                var sb = new StringBuilder();
                while (i < lines.Length)
                {
                    var l = lines[i];
                    if (string.IsNullOrWhiteSpace(l)) break;
                    var t = l.TrimStart();
                    if (sb.Length > 0 && (t.StartsWith("```", StringComparison.Ordinal) || HeadingRx.IsMatch(l) ||
                                          lm.Success || t.StartsWith('>') || HrRx.IsMatch(l))) break;
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(l.TrimEnd());
                    i++;
                }
                if (sb.Length > 0) blocks.Add(new MdParagraph(sb.ToString()));
            }
        }

        return blocks;
    }

    private static List<string> SplitCells(string line)
    {
        var s = line.Trim();
        if (s.StartsWith('|')) s = s[1..];
        if (s.EndsWith('|')) s = s[..^1];
        var cells = new List<string>();
        var sb = new StringBuilder();
        for (int k = 0; k < s.Length; k++)
        {
            var c = s[k];
            if (c == '\\' && k + 1 < s.Length && s[k + 1] == '|') { sb.Append('|'); k++; continue; }
            if (c == '|') { cells.Add(sb.ToString().Trim()); sb.Clear(); continue; }
            sb.Append(c);
        }
        cells.Add(sb.ToString().Trim());
        return cells;
    }

    /// <summary>Parses inline markdown into styled spans (no HTML).</summary>
    public static List<MdSpan> ParseInline(string? text)
    {
        var spans = new List<MdSpan>();
        if (string.IsNullOrEmpty(text)) return spans;

        int i = 0;
        var plain = new StringBuilder();

        void FlushPlain()
        {
            if (plain.Length == 0) return;
            spans.Add(new MdSpan(plain.ToString(), MdSpanStyle.Plain));
            plain.Clear();
        }

        while (i < text.Length)
        {
            char c = text[i];

            // Escaped character
            if (c == '\\' && i + 1 < text.Length && IsMarkdownSpecial(text[i + 1]))
            {
                plain.Append(text[i + 1]);
                i += 2;
                continue;
            }

            // Inline code
            if (c == '`')
            {
                int end = text.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    FlushPlain();
                    spans.Add(new MdSpan(text[(i + 1)..end], MdSpanStyle.Code));
                    i = end + 1;
                    continue;
                }
            }

            // Links [text](url)
            if (c == '[')
            {
                int close = text.IndexOf(']', i + 1);
                if (close > i && close + 1 < text.Length && text[close + 1] == '(')
                {
                    int paren = text.IndexOf(')', close + 2);
                    if (paren > close)
                    {
                        FlushPlain();
                        var label = text[(i + 1)..close];
                        var href = text[(close + 2)..paren].Trim();
                        spans.Add(new MdSpan(label, MdSpanStyle.Link, href));
                        i = paren + 1;
                        continue;
                    }
                }
            }

            // Bold
            if (c == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                int end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushPlain();
                    spans.Add(new MdSpan(text[(i + 2)..end], MdSpanStyle.Bold));
                    i = end + 2;
                    continue;
                }
            }
            if (c == '_' && i + 1 < text.Length && text[i + 1] == '_')
            {
                int end = text.IndexOf("__", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushPlain();
                    spans.Add(new MdSpan(text[(i + 2)..end], MdSpanStyle.Bold));
                    i = end + 2;
                    continue;
                }
            }

            // Strike
            if (c == '~' && i + 1 < text.Length && text[i + 1] == '~')
            {
                int end = text.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushPlain();
                    spans.Add(new MdSpan(text[(i + 2)..end], MdSpanStyle.Strike));
                    i = end + 2;
                    continue;
                }
            }

            // Italic (single marker)
            if ((c == '*' || c == '_') && !(i + 1 < text.Length && text[i + 1] == c))
            {
                int end = text.IndexOf(c, i + 1);
                if (end > i + 1 && end > i + 2)
                {
                    FlushPlain();
                    spans.Add(new MdSpan(text[(i + 1)..end], MdSpanStyle.Italic));
                    i = end + 1;
                    continue;
                }
            }

            plain.Append(c);
            i++;
        }

        FlushPlain();
        return spans;
    }

    private static bool IsMarkdownSpecial(char c)
        => c is '*' or '_' or '`' or '[' or ']' or '(' or ')' or '#' or '>' or '~' or '\\' or '|';
}
