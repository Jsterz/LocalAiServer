using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace LocalAiServer;

/// <summary>
/// Attached <c>Text</c> property for message text blocks: whenever the bound message text
/// changes (including every streaming chunk), rebuilds the inlines with clickable
/// links via <see cref="MessageTextConverter.BuildInlines"/>. Needed because
/// <see cref="TextBlock.Inlines"/> is read-only and cannot be bound from markup.
/// Supports both TextBlock and the read-only RichTextBox used for message bubbles
/// (whose Document/Paragraph inlines are rebuilt the same way).
/// </summary>
public static class MessageInlinesBehavior
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text",
        typeof(string),
        typeof(MessageInlinesBehavior),
        new PropertyMetadata(null, OnTextChanged));

    public static string? GetText(DependencyObject obj) => (string?)obj.GetValue(TextProperty);

    public static void SetText(DependencyObject obj, string? value) => obj.SetValue(TextProperty, value);

    /// <summary>Recreates a converter-built inline for the target TextBlock (inlines can't move between collections).</summary>
    private static Inline CloneInline(Inline inline)
    {
        switch (inline)
        {
            case Hyperlink link:
            {
                var copy = new Hyperlink { NavigateUri = link.NavigateUri, Foreground = link.Foreground };
                foreach (var child in link.Inlines.Cast<Inline>().ToArray()) copy.Inlines.Add(CloneInline(child));
                return copy;
            }
            case Span span:
            {
                var copy = new Span();
                foreach (var child in span.Inlines.Cast<Inline>().ToArray()) copy.Inlines.Add(CloneInline(child));
                return copy;
            }
            case Run run:
            {
                var copy = new Run(run.Text);
                // Copy Foreground only when the converter set it locally (the alternating
                // paragraph colors): detached runs without a local value report the default
                // (black), which would override the bubble's white if copied blindly, so
                // those keep inheriting instead.
                if (run.ReadLocalValue(TextElement.ForegroundProperty) is Brush localBrush)
                {
                    copy.Foreground = localBrush;
                }
                return copy;
            }
            case LineBreak:
                return new LineBreak();
            default:
                return inline;
        }
    }

    private static void OnTextChanged(DependencyObject obj, DependencyPropertyChangedEventArgs e)
    {
        var built = MessageTextConverter.BuildInlines(e.NewValue as string ?? "");
        var inlines = built.Inlines.Cast<Inline>().ToArray();

        if (obj is TextBlock textBlock)
        {
            textBlock.Inlines.Clear();
            foreach (var inline in inlines)
            {
                textBlock.Inlines.Add(CloneInline(inline));
            }
            return;
        }

        if (obj is RichTextBox richTextBox)
        {
            richTextBox.Document.PagePadding = new Thickness(0);
            richTextBox.Document.Blocks.Clear();
            var paragraph = new Paragraph { Margin = new Thickness(0), LineHeight = 20 };
            foreach (var inline in inlines)
            {
                paragraph.Inlines.Add(CloneInline(inline));
            }
            richTextBox.Document.Blocks.Add(paragraph);
            FitRichTextBoxToText(richTextBox, e.NewValue as string ?? "");
            RefitOnLoaded(richTextBox);
        }
    }

    /// <summary>
    /// The first fit can run before the template's local values (FontSize, inherited
    /// FontFamily/style) are settled, which under-measures and wraps short text onto a
    /// second line with dead space beside it. Refit once the element is loaded (font
    /// settled by then); later streaming updates fit at the settled font.
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<RichTextBox, object> RefitPending = new();

    private static void RefitOnLoaded(RichTextBox richTextBox)
    {
        // Already loaded: the font is settled, so the FormattedText fit above is accurate
        // (and this refit already ran when this element loaded).
        if (richTextBox.IsLoaded) return;
        if (RefitPending.TryGetValue(richTextBox, out _)) return;

        RefitPending.Add(richTextBox, new object());
        RoutedEventHandler handler = null!;
        handler = (_, _) =>
        {
            richTextBox.Loaded -= handler;
            RefitPending.Remove(richTextBox);
            // FontSize/FontFamily/inheritance are settled by now, unlike during the
            // first binding evaluation inside template instantiation.
            FitRichTextBoxToText(richTextBox, GetText(richTextBox) ?? "");
            richTextBox.InvalidateMeasure();
        };
        richTextBox.Loaded += handler;
    }

    // ChatView.xaml bubble: Border MaxWidth 680 with Padding 14 on both sides.
    private const double MaxBubbleContentWidth = 652;

    /// <summary>
    /// Sizes the message RichTextBox to its longest unwrapped line. A RichTextBox always
    /// reports the full available width as its desired size, so without this cap every
    /// bubble stretches to the 680px maximum no matter how short the text is; capping
    /// MaxWidth at the measured text width lets the bubble hug the text (long lines still
    /// cap at the bubble maximum and wrap, and a narrower window still wins over the cap).
    /// The message RichTextBox must stay HorizontalAlignment="Left" in ChatView.xaml:
    /// WPF centers a Stretch-aligned element once MaxWidth constrains it, which indents
    /// every paragraph of a short reply (the bubble must hug its text from the left).
    /// </summary>
    private static void FitRichTextBoxToText(RichTextBox richTextBox, string text)
    {
        var dpiScale = 1.0;
        try { dpiScale = VisualTreeHelper.GetDpi(richTextBox).PixelsPerDip; }
        catch { /* not attached to a presentation source yet */ }
        if (double.IsNaN(dpiScale) || dpiScale <= 0) dpiScale = 1;

        var typeface = new Typeface(richTextBox.FontFamily, richTextBox.FontStyle, richTextBox.FontWeight, richTextBox.FontStretch);
        var maxWidth = 0.0;
        foreach (var line in MessageTextConverter.ToPlainText(text).Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ").Split('\n'))
        {
            if (line.Length == 0) continue;
            var formatted = new FormattedText(
                line, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                typeface, richTextBox.FontSize, Brushes.White, dpiScale);
            if (formatted.Width > maxWidth)
            {
                maxWidth = formatted.Width;
                if (maxWidth >= MaxBubbleContentWidth) break;
            }
        }

        // The RichTextBox paragraph layout renders ~5px wider than FormattedText measures
        // and reserves ~5px more in layout (calibrated at this font size: single-line fit
        // needs measured+10 - wraps at +9, fits at +10 - for both short and long text).
        // +12 adds a small safety margin; at least 1 so an empty (streaming) bubble
        // keeps its line height.
        richTextBox.MaxWidth = Math.Clamp(maxWidth + 12, 1, MaxBubbleContentWidth);
    }
}
