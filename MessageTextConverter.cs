using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using LocalAiServer.Services;

namespace LocalAiServer;

/// <summary>
/// Converts a chat message's plain text to inlines for a TextBlock with clickable links:
/// markdown links <c>[label](https://…)</c>, bare http(s) URLs and www.… addresses become
/// <see cref="Hyperlink"/>s (navigation is handled by the ChatView's RequestNavigate
/// handler, which decides browser vs viewer vs download). Everything else stays literal
/// text, no other markdown is interpreted. Paragraphs (blank-line separated) are joined
/// by a single line break - no empty lines - and alternate white/gray per paragraph, so
/// successive agent updates stay easy to tell apart while streaming. (A RichTextBox was
/// tried first, but inside the bubble's StackPanel its layout recurses until
/// StackOverflowException in PresentationCore.)
/// </summary>
public sealed class MessageTextConverter : IValueConverter
{
    private static readonly Regex LinkRegex = new(
        @"\[(?<label>[^\]]+)\]\((?<md>https?://[^\s)]+)\)" +
        @"|(?<bare>https?://[^\s<>]+)" +
        @"|\b(?<www>www\.[^\s<>]+)",
        RegexOptions.Compiled);

    // Alternating paragraph colors: each successive response paragraph flips shade
    // instead of being set off by a blank line. The brushes are looked up from the
    // active theme resources on every build so switching themes recolours chat text.
    private static Brush ThemeBrush(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key) is Brush brush) return brush;
        var solid = new SolidColorBrush(fallback);
        solid.Freeze();
        return solid;
    }

    private static Brush ParagraphBrush(int paragraphIndex) =>
        paragraphIndex % 2 == 0
            ? ThemeBrush("TextBrush", Color.FromRgb(0xFF, 0xFF, 0xFF))
            : ThemeBrush("LabelBrush", Color.FromRgb(0x9E, 0x9E, 0x9E));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        BuildInlines(value as string ?? "");

    /// <summary>Builds the linkified inlines for <paramref name="text"/> as a Span (used by <see cref="MessageInlinesBehavior"/>).</summary>
    public static Span BuildInlines(string text)
    {
        var span = new Span();
        var inlines = span.Inlines;

        try
        {
            var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            var paragraphs = normalized.Split("\n\n", StringSplitOptions.None);
            var emitted = 0;
            foreach (var rawParagraph in paragraphs)
            {
                // Blank-line runs (and the streaming separator) collapse away: paragraphs
                // are separated by one line break and distinguished by alternating color.
                // Edge newlines are trimmed too, or a leftover "\n" from a "\n\n\n" split
                // would render as a second consecutive line break (an empty line).
                var paragraph = rawParagraph.Trim('\n');
                if (string.IsNullOrWhiteSpace(paragraph)) continue;
                if (emitted > 0) inlines.Add(new LineBreak());
                AppendLinked(inlines, paragraph, ParagraphBrush(emitted));
                emitted++;
            }
        }
        catch
        {
            // Never let rendering fail a chat bubble: fall back to the raw text.
            inlines.Clear();
            AppendPlain(inlines, text.Replace("\r\n", "\n").Replace('\r', '\n'), ParagraphBrush(0));
        }

        return span;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException("Chat text is one-way.");

    private static void AppendLinked(InlineCollection inlines, string text, Brush brush)
    {
        var position = 0;
        foreach (Match match in LinkRegex.Matches(text))
        {
            if (match.Index > position)
            {
                AppendPlain(inlines, text[position..match.Index], brush);
            }

            string label;
            string url;
            string suffix = "";
            if (match.Groups["label"].Success)
            {
                label = match.Groups["label"].Value;
                url = match.Groups["md"].Value;
            }
            else
            {
                var raw = match.Groups["bare"].Success ? match.Groups["bare"].Value : match.Groups["www"].Value;
                var cleaned = TrimBareUrl(raw);
                suffix = raw[cleaned.Length..];
                label = cleaned;
                url = match.Groups["bare"].Success ? cleaned : "https://" + cleaned;
            }

            if (LinkOpener.IsHttpUrl(url))
            {
                var link = new Hyperlink(new Run(label))
                {
                    NavigateUri = new Uri(url),
                    Foreground = ThemeBrush("LinkBrush", Color.FromRgb(0xFF, 0xFF, 0xFF))
                };
                inlines.Add(link);
            }
            else
            {
                AppendPlain(inlines, match.Value, brush);
                suffix = "";
            }

            if (suffix.Length > 0) AppendPlain(inlines, suffix, brush);
            position = match.Index + match.Length;
        }

        if (position < text.Length) AppendPlain(inlines, text[position..], brush);
    }

    private static void AppendPlain(InlineCollection inlines, string text, Brush? brush = null)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) inlines.Add(new LineBreak());
            if (lines[i].Length > 0)
            {
                var run = new Run(lines[i]);
                if (brush is not null) run.Foreground = brush;
                inlines.Add(run);
            }
        }
    }

    /// <summary>Drops sentence punctuation (and unbalanced closers) stuck to the end of a bare URL.</summary>
    private static string TrimBareUrl(string url)
    {
        var clean = url;
        while (clean.Length > 0)
        {
            var last = clean[^1];
            if (last == ')')
            {
                var opens = 0;
                var closes = 0;
                foreach (var ch in clean)
                {
                    if (ch == '(') opens++;
                    else if (ch == ')') closes++;
                }

                if (opens >= closes) break;
            }
            else if (!".,;:!?\"'”’]".Contains(last))
            {
                break;
            }

            clean = clean[..^1];
        }

        return clean;
    }
}
