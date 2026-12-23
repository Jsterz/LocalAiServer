using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Windows;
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
/// by a single line break - no empty lines - and grouped into alternating white/gray
/// blocks, so distinct agent updates stay easy to tell apart while related paragraphs
/// (a heading sentence and its list contents, or consecutive content blocks) keep the
/// same shade instead of flipping on every blank line. (A RichTextBox was tried first,
/// but inside the bubble's StackPanel its layout recurses until
/// StackOverflowException in PresentationCore.)
/// </summary>
public sealed class MessageTextConverter
{
    private static readonly Regex LinkRegex = new(
        @"!?\[(?<label>[^\]]+)\]\((?<md>https?://[^\s)]+)\)" +
        @"|(?<bare>https?://[^\s<>]+)" +
        @"|\b(?<www>www\.[^\s<>]+)",
        RegexOptions.Compiled);

    private static readonly Regex ParagraphBreakRegex = new(@"\n{2,}", RegexOptions.Compiled);

    private static readonly Regex ListLineRegex = new(
        @"^(?:[-*+\u2022\u2013]|\d+[.)])\s+",
        RegexOptions.Compiled);

    // Alternating block colors: each successive response/update flips shade, while
    // related paragraphs within one response share a shade. The brushes are looked up
    // from the active theme resources on every build so switching themes recolours chat.
    private static Brush ThemeBrush(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key) is Brush brush) return brush;
        var solid = new SolidColorBrush(fallback);
        solid.Freeze();
        return solid;
    }

    private static Brush ParagraphBrush(int colorIndex) =>
        colorIndex % 2 == 0
            ? ThemeBrush("TextBrush", Color.FromRgb(0xFF, 0xFF, 0xFF))
            : ThemeBrush("LabelBrush", Color.FromRgb(0x9E, 0x9E, 0x9E));

    internal readonly record struct ParagraphPlan(string Text, int ColorIndex);

    /// <summary>Plain text with internal round markers turned back into blank lines.</summary>
    public static string ToPlainText(string? text) =>
        string.IsNullOrEmpty(text) ? "" : text.Replace(ChatClient.RoundSeparator, "\n\n");

    /// <summary>
    /// Splits message text into paragraphs and assigns each a 0/1 shade. Explicit tool-round
    /// markers start a new alternating block; within one response, a heading/introduction
    /// and its body use opposite shades, list/content paragraphs stay grouped, and only
    /// standalone plain paragraphs (e.g. step-by-step updates) alternate one by one.
    /// </summary>
    internal static List<ParagraphPlan> BuildParagraphPlan(string? text)
    {
        var plan = new List<ParagraphPlan>();
        if (string.IsNullOrEmpty(text)) return plan;

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var rounds = normalized.Split(ChatClient.RoundSeparator, StringSplitOptions.None);
        var startColor = 0;
        foreach (var round in rounds)
        {
            var paragraphs = SplitParagraphs(round);
            if (paragraphs.Count == 0) continue;

            var colors = AssignParagraphColors(paragraphs, startColor);
            for (var i = 0; i < paragraphs.Count; i++)
            {
                plan.Add(new ParagraphPlan(paragraphs[i], colors[i]));
            }

            // The next agent update flips away from the last shade this update ended on,
            // so a one-paragraph round alternates 0/1/0 and a heading+body round switches
            // away from its body color on the next round.
            startColor = 1 - colors[^1];
        }

        return plan;
    }

    private static List<string> SplitParagraphs(string text)
    {
        var paragraphs = new List<string>();
        foreach (var rawParagraph in ParagraphBreakRegex.Split(text))
        {
            // Blank-line runs (and the streaming separator) collapse away: paragraphs
            // are separated by one line break and distinguished by alternating color.
            // Edge newlines are trimmed too, or a leftover "\n" from a "\n\n\n" split
            // would render as a second consecutive line break (an empty line).
            var paragraph = rawParagraph.Trim('\n');
            if (string.IsNullOrWhiteSpace(paragraph)) continue;
            paragraphs.Add(paragraph);
        }
        return paragraphs;
    }

    private static List<int> AssignParagraphColors(IReadOnlyList<string> paragraphs, int startColor)
    {
        var colors = new List<int>(paragraphs.Count);
        if (paragraphs.Count == 0) return colors;

        // A structured response (heading/list contents) keeps one shade for the lead
        // and one shade for all remaining related contents, regardless of how many
        // blank-line paragraphs those contents span. Plain standalone paragraphs have
        // no such structure, so they alternate one by one (e.g. task-step updates).
        var hasStructuredContent = IsHeadingParagraph(paragraphs[0]) || IsListParagraph(paragraphs[0]);
        for (var i = 1; i < paragraphs.Count && !hasStructuredContent; i++)
        {
            hasStructuredContent = IsHeadingParagraph(paragraphs[i]) || IsListParagraph(paragraphs[i]);
        }

        if (hasStructuredContent)
        {
            for (var i = 0; i < paragraphs.Count; i++)
            {
                colors.Add(i == 0 ? startColor : 1 - startColor);
            }
            return colors;
        }

        for (var i = 0; i < paragraphs.Count; i++)
        {
            colors.Add(i % 2 == 0 ? startColor : 1 - startColor);
        }
        return colors;
    }

    private static bool IsListParagraph(string paragraph)
    {
        foreach (var line in paragraph.Split('\n'))
        {
            if (ListLineRegex.IsMatch(line.TrimStart())) return true;
        }
        return false;
    }

    private static bool IsHeadingParagraph(string paragraph)
    {
        var lines = paragraph.Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length > 0) return trimmed.EndsWith(':');
        }
        return false;
    }

    /// <summary>Builds the linkified inlines for <paramref name="text"/> as a Span (used by <see cref="MessageInlinesBehavior"/>).</summary>
    public static Span BuildInlines(string text)
    {
        var span = new Span();
        var inlines = span.Inlines;

        try
        {
            var plan = BuildParagraphPlan(text);
            for (var i = 0; i < plan.Count; i++)
            {
                if (i > 0) inlines.Add(new LineBreak());
                AppendLinked(inlines, plan[i].Text, ParagraphBrush(plan[i].ColorIndex));
            }
        }
        catch
        {
            // Never let rendering fail a chat bubble: fall back to the raw text.
            inlines.Clear();
            AppendPlain(
                inlines,
                ToPlainText(text).Replace("\r\n", "\n").Replace('\r', '\n'),
                ParagraphBrush(0));
        }

        return span;
    }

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
