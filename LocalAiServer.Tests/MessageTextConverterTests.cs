using System.Linq;
using System.Windows.Documents;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class MessageTextConverterTests
{
    [Fact]
    public void HeadingSentence_IsOneShade_AndListContentsStayOnTheOther()
    {
        const string text =
            "Based on the available manuals, there are several types and classifications of PTL units:\n\n" +
            "Specific Product Variants:\n" +
            "- PTL-Stop-N-Go: This unit can operate either as a single unit or as a dual set.\n" +
            "- PTL-Compact: This is a variant of the Portable Traffic Light System.\n\n" +
            "Control Type Classifications:\n" +
            "- Type-1: The control is strictly 'only' via a Remote Control.\n" +
            "- Type-2: The control has more flexibility.";

        var colors = MessageTextConverter.BuildParagraphPlan(text).Select(p => p.ColorIndex).ToArray();

        Assert.Equal(new[] { 0, 1, 1 }, colors);
    }

    [Fact]
    public void LeadParagraph_AndConsecutiveListBlocks_AlternateOnlyOnce()
    {
        const string text =
            "There are multiple ways to program or control your PTL depending on the method you wish to use.\n\n" +
            "Programming via DS-Live Platform:\n" +
            "- The DS-Live platform is a web-based control platform.\n" +
            "- This method requires a good mobile network signal.\n\n" +
            "Programming via Unit Menus:\n" +
            "- You can access programming functions directly on the PTL unit.\n" +
            "- Use the or buttons to navigate through various menus.";

        var colors = MessageTextConverter.BuildParagraphPlan(text).Select(p => p.ColorIndex).ToArray();

        Assert.Equal(new[] { 0, 1, 1 }, colors);
    }

    [Fact]
    public void StructuredResponse_KeepsAllContentsTogetherEvenAfterPlainIntroParagraphs()
    {
        const string text =
            "I first need to search the resources for information on how to send a message to a VMS.\n\n" +
            "You can send a message to your VMS by using the Message Editor module, which is available on the ST-1 controller.\n\n" +
            "The steps are:\n" +
            "1. Ensure the VMS is paired with the VMS Sign.\n" +
            "2. Use the Message Editor functions to create or modify your message.";

        var colors = MessageTextConverter.BuildParagraphPlan(text).Select(p => p.ColorIndex).ToArray();

        Assert.Equal(new[] { 0, 1, 1 }, colors);
    }

    [Fact]
    public void StandaloneStepParagraphs_StillAlternatePerItem()
    {
        const string text =
            "Open the browser.\n\n" +
            "Navigate to YouTube.\n\n" +
            "Search for the video and press play.";

        var colors = MessageTextConverter.BuildParagraphPlan(text).Select(p => p.ColorIndex).ToArray();

        Assert.Equal(new[] { 0, 1, 0 }, colors);
    }

    [Fact]
    public void ToolRoundMarkers_StartNewAlternatingBlocks()
    {
        var text =
            "Open the browser." + ChatClient.RoundSeparator +
            "Navigate to YouTube." + ChatClient.RoundSeparator +
            "Search for the video and press play.";

        var colors = MessageTextConverter.BuildParagraphPlan(text).Select(p => p.ColorIndex).ToArray();

        Assert.Equal(new[] { 0, 1, 0 }, colors);
    }

    [Fact]
    public void ToolRoundMarkers_KeepEachRoundsHeadingAndContentsGrouped()
    {
        var text =
            "Opening the browser now." + ChatClient.RoundSeparator +
            "Searching:\n\n" +
            "Results:\n" +
            "- First video\n" +
            "- Second video" + ChatClient.RoundSeparator +
            "Playing the first video.";

        var plan = MessageTextConverter.BuildParagraphPlan(text);
        var colors = plan.Select(p => p.ColorIndex).ToArray();

        // Round 1: standalone update (0). Round 2: heading (1) then contents (0).
        // Round 3 starts opposite the previous body shade, so it is 1.
        Assert.Equal(new[] { 0, 1, 0, 1 }, colors);
    }

    [Fact]
    public void BuildInlines_NeverEmitsRoundMarkerAndUsesGroupedColors()
    {
        var text = "Heading:\n\nFirst body paragraph.\n\nSecond body paragraph.";
        var span = MessageTextConverter.BuildInlines(text);
        var runs = span.Inlines.OfType<Run>().ToList();

        Assert.Equal(3, runs.Count);
        var plain = string.Concat(runs.Select(r => r.Text));
        Assert.False(plain.Contains(ChatClient.RoundSeparator),
            "Unexpected round marker. Codes: " + string.Join(",", plain.Select(c => ((int)c).ToString("X4"))));
        var colors = runs.Select(r => ((System.Windows.Media.SolidColorBrush)r.Foreground).Color).ToArray();
        Assert.Equal(System.Windows.Media.Color.FromRgb(0xFF, 0xFF, 0xFF), colors[0]);
        Assert.Equal(System.Windows.Media.Color.FromRgb(0x9E, 0x9E, 0x9E), colors[1]);
        Assert.Equal(System.Windows.Media.Color.FromRgb(0x9E, 0x9E, 0x9E), colors[2]);
    }

    [Fact]
    public void ToPlainText_TurnsRoundMarkersIntoBlankLines()
    {
        var text = "First update." + ChatClient.RoundSeparator + "Second update.";

        Assert.Equal("First update.\n\nSecond update.", MessageTextConverter.ToPlainText(text));
    }
}
