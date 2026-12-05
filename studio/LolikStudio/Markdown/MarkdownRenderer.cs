using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using LolikStudio.Infrastructure;
using LolikStudio.Services;

namespace LolikStudio.Markdown;

public static class MarkdownRenderer
{
    private static readonly FontFamily BodyFont = new("Segoe UI Variable Text, Segoe UI");
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Courier New");

    public static FrameworkElement Render(string? markdown)
    {
        var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
        var blocks = MarkdownParser.Parse(markdown);
        foreach (var block in blocks)
        {
            try
            {
                var element = RenderBlock(block);
                if (element != null) panel.Children.Add(element);
            }
            catch (Exception ex)
            {
                Log.Warn("Markdown block failed: " + ex.Message);
            }
        }
        return panel;
    }

    private static FrameworkElement? RenderBlock(MdBlock block)
    {
        var textBrush = UiTheme.Get("Brush.Text", "#E6F0E9");
        var dimBrush = UiTheme.Get("Brush.TextDim", "#8FA39A");
        var accent = UiTheme.Get("Brush.Accent", "#3DDC84");

        switch (block)
        {
            case MdHeading h:
                {
                    double size = h.Level switch { 1 => 23, 2 => 19.5, 3 => 17, 4 => 15.5, 5 => 14.5, _ => 13.5 };
                    var tb = InlineTextBlock(h.Text, textBrush, size, FontWeights.SemiBold);
                    tb.Margin = new Thickness(0, h.Level <= 2 ? 14 : 10, 0, 6);
                    tb.LineHeight = size * 1.35;
                    return tb;
                }

            case MdParagraph p:
                {
                    var tb = InlineTextBlock(p.Text, textBrush, 14, FontWeights.Normal);
                    tb.LineHeight = 21.5;
                    tb.Margin = new Thickness(0, 0, 0, 8);
                    return tb;
                }

            case MdRule:
                return new Border
                {
                    Height = 1,
                    Background = UiTheme.Get("Brush.Border", "#233229"),
                    Margin = new Thickness(0, 10, 0, 10)
                };

            case MdQuote q:
                {
                    var tb = InlineTextBlock(q.Text, dimBrush, 13.5, FontWeights.Normal);
                    tb.LineHeight = 20;
                    tb.Margin = new Thickness(11, 6, 10, 6);
                    return new Border
                    {
                        Background = UiTheme.Get("Brush.QuoteBg", "#13201A"),
                        BorderBrush = accent,
                        BorderThickness = new Thickness(3, 0, 0, 0),
                        CornerRadius = new CornerRadius(0, 6, 6, 0),
                        Margin = new Thickness(0, 2, 0, 9),
                        Child = tb
                    };
                }

            case MdCodeBlock code:
                return RenderCodeBlock(code, dimBrush, accent);

            case MdList list:
                {
                    var panel = new StackPanel { Margin = new Thickness(0, 2, 0, 8) };
                    foreach (var item in list.Items)
                    {
                        var row = new Grid { Margin = new Thickness(item.Level * 16, 1, 0, 1) };
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                        var bullet = new TextBlock
                        {
                            Text = item.Ordered ? (item.Number > 0 ? item.Number + "." : "•") : "•",
                            Foreground = accent,
                            FontSize = 14,
                            FontFamily = BodyFont,
                            FontWeight = FontWeights.SemiBold,
                            HorizontalAlignment = HorizontalAlignment.Right,
                            Margin = new Thickness(0, 0, 7, 0),
                            LineHeight = 21
                        };
                        Grid.SetColumn(bullet, 0);
                        row.Children.Add(bullet);

                        var body = InlineTextBlock(item.Text, textBrush, 14, FontWeights.Normal);
                        body.LineHeight = 21;
                        body.TextWrapping = TextWrapping.Wrap;
                        Grid.SetColumn(body, 1);
                        row.Children.Add(body);
                        panel.Children.Add(row);
                    }
                    return panel;
                }

            case MdTable table:
                return RenderTable(table, textBrush, dimBrush);

            default:
                return null;
        }
    }

    private static FrameworkElement RenderCodeBlock(MdCodeBlock code, Brush dimBrush, Brush accent)
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new Border
        {
            Background = UiTheme.Get("Brush.CodeHeaderBg", "#101A14"),
            Padding = new Thickness(12, 6, 8, 6),
            CornerRadius = new CornerRadius(8, 8, 0, 0)
        };
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var langText = string.IsNullOrWhiteSpace(code.Language)
            ? L.T("code_block")
            : code.Language.Trim().ToUpperInvariant();
        var langLabel = new TextBlock
        {
            Text = langText,
            Foreground = dimBrush,
            FontSize = 11,
            FontFamily = BodyFont,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold
        };
        headerGrid.Children.Add(langLabel);

        var copyButton = new Button
        {
            Content = L.T("copy"),
            Padding = new Thickness(9, 3, 9, 3),
            FontSize = 11,
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = L.T("copy_code_tooltip")
        };
        copyButton.SetResourceReference(FrameworkElement.StyleProperty, "CodeCopyButton");
        copyButton.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(code.Code);
                copyButton.Content = "✓ " + L.T("copied");
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
                timer.Tick += (_, _) => { timer.Stop(); copyButton.Content = L.T("copy"); };
                timer.Start();
            }
            catch (Exception ex) { Log.Warn("Clipboard copy failed: " + ex.Message); }
        };
        Grid.SetColumn(copyButton, 1);
        headerGrid.Children.Add(copyButton);
        header.Child = headerGrid;
        Grid.SetRow(header, 0);
        grid.Children.Add(header);

        var body = new Border
        {
            Background = UiTheme.Get("Brush.CodeBg", "#0B110E"),
            CornerRadius = new CornerRadius(0, 0, 8, 8),
            Padding = new Thickness(14, 10, 12, 12),
            BorderBrush = UiTheme.Get("Brush.Border", "#233229"),
            BorderThickness = new Thickness(1, 0, 1, 1)
        };

        var tb = new TextBlock
        {
            FontFamily = MonoFont,
            FontSize = 12.5,
            TextWrapping = TextWrapping.NoWrap,
            LineHeight = 18.5
        };
        foreach (var token in SyntaxHighlighter.Highlight(code.Code, code.Language))
        {
            tb.Inlines.Add(new Run(token.Text) { Foreground = TokenBrush(token.Kind) });
        }
        if (tb.Inlines.Count == 0) tb.Inlines.Add(new Run("") { Foreground = dimBrush });

        var scroll = new ScrollViewer
        {
            Content = tb,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = 520
        };
        body.Child = scroll;
        Grid.SetRow(body, 1);
        grid.Children.Add(body);

        var outer = new Border
        {
            BorderBrush = UiTheme.Get("Brush.Border", "#233229"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 3, 0, 10),
            Child = grid
        };
        return outer;
    }

    private static Brush TokenBrush(CodeTokenKind kind) => kind switch
    {
        CodeTokenKind.Keyword => UiTheme.Get("Brush.CodeKeyword", "#C792EA"),
        CodeTokenKind.String => UiTheme.Get("Brush.CodeString", "#9ECE6A"),
        CodeTokenKind.Comment => UiTheme.Get("Brush.CodeComment", "#6C7F74"),
        CodeTokenKind.Number => UiTheme.Get("Brush.CodeNumber", "#F0A868"),
        CodeTokenKind.Type => UiTheme.Get("Brush.CodeString", "#9ECE6A"),
        _ => UiTheme.Get("Brush.CodeText", "#D5E4DA")
    };

    private static FrameworkElement RenderTable(MdTable table, Brush textBrush, Brush dimBrush)
    {
        int cols = table.Headers.Count;
        foreach (var row in table.Rows) cols = Math.Max(cols, row.Count);
        if (cols == 0) return new Border();

        var grid = new Grid();
        for (int c = 0; c < cols; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var headerBg = UiTheme.Get("Brush.BgElevated", "#18241D");
        var altBg = UiTheme.Get("Brush.TableAlt", "#121B16");
        var borderBrush = UiTheme.Get("Brush.Border", "#233229");

        for (int c = 0; c < cols; c++)
        {
            var text = c < table.Headers.Count ? table.Headers[c] : "";
            var cell = new Border
            {
                Background = headerBg,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(0, 0, c < cols - 1 ? 1 : 0, 1),
                Padding = new Thickness(10, 6, 10, 6),
                Child = InlineTextBlock(text, textBrush, 12.5, FontWeights.SemiBold)
            };
            Grid.SetRow(cell, 0);
            Grid.SetColumn(cell, c);
            grid.Children.Add(cell);
        }

        for (int r = 0; r < table.Rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var row = table.Rows[r];
            for (int c = 0; c < cols; c++)
            {
                var text = c < row.Count ? row[c] : "";
                var cell = new Border
                {
                    Background = r % 2 == 1 ? altBg : Brushes.Transparent,
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(0, 0, c < cols - 1 ? 1 : 0, 1),
                    Padding = new Thickness(10, 6, 10, 6),
                    Child = InlineTextBlock(text, textBrush, 12.5, FontWeights.Normal)
                };
                Grid.SetRow(cell, r + 1);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }

        return new Border
        {
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 3, 0, 10),
            ClipToBounds = true,
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = grid
            }
        };
    }

    public static TextBlock InlineTextBlock(string text, Brush foreground, double size, FontWeight weight)
    {
        var tb = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontFamily = BodyFont,
            FontSize = size,
            Foreground = foreground,
            FontWeight = weight,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight
        };
        AddInlines(tb, text, foreground, size, weight);
        return tb;
    }

    private static void AddInlines(TextBlock tb, string text, Brush foreground, double size, FontWeight weight)
    {
        foreach (var span in MarkdownParser.ParseInline(text))
        {
            switch (span.Style)
            {
                case MdSpanStyle.Bold:
                    tb.Inlines.Add(new Bold(new Run(span.Text)) { Foreground = foreground });
                    break;
                case MdSpanStyle.Italic:
                    tb.Inlines.Add(new Italic(new Run(span.Text)) { Foreground = foreground });
                    break;
                case MdSpanStyle.BoldItalic:
                    tb.Inlines.Add(new Bold(new Italic(new Run(span.Text)) { Foreground = foreground }));
                    break;
                case MdSpanStyle.Code:
                    tb.Inlines.Add(new Run(span.Text)
                    {
                        FontFamily = MonoFont,
                        FontSize = Math.Max(10, size - 1),
                        Background = UiTheme.Get("Brush.InlineCodeBg", "#1B2A22"),
                        Foreground = UiTheme.Get("Brush.CodeString", "#9ECE6A")
                    });
                    break;
                case MdSpanStyle.Strike:
                    tb.Inlines.Add(new Run(span.Text) { TextDecorations = TextDecorations.Strikethrough, Foreground = foreground });
                    break;
                case MdSpanStyle.Link:
                    {
                        var link = new Hyperlink(new Run(span.Text))
                        {
                            Foreground = UiTheme.Get("Brush.Accent", "#3DDC84"),
                            Cursor = System.Windows.Input.Cursors.Hand
                        };
                        var href = span.Href;
                        link.Click += (_, _) => OpenLink(href);
                        tb.Inlines.Add(link);
                        break;
                    }
                default:
                    AddMultilineRun(tb, span.Text, foreground);
                    break;
            }
        }
    }

    private static void AddMultilineRun(TextBlock tb, string text, Brush foreground)
    {
        var parts = text.Split('\n');
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0) tb.Inlines.Add(new LineBreak());
            if (parts[i].Length > 0) tb.Inlines.Add(new Run(parts[i]) { Foreground = foreground });
        }
    }

    private static void OpenLink(string? href)
    {
        if (string.IsNullOrWhiteSpace(href)) return;
        if (!href.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !href.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            Process.Start(new ProcessStartInfo(href) { UseShellExecute = true });
        }
        catch (Exception ex) { Log.Warn("Failed to open link: " + ex.Message); }
    }
}
