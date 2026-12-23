using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using System.Windows.Documents;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Log fullness labels, Log folder selection/default export path, token-per-second
/// status value, and clickable chat links (all document/file-free contract tests).
/// </summary>
public sealed class StatusAndLogEnhancementsTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    // ---------------------------------------------------------------------
    // Token per second
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("1.37.214.205 I slot print_timing: id 0 | task 126 | n_gen = 100, tg = 10.47 t/s, tg_3s = 10.57 t/s", 10.47)]
    [InlineData("0.40.036.915 I slot print_timing: id 0 | task 0 | eval time = 3934.79 ms / 44 tokens ( 91.51 ms per token, 10.93 tokens per second)", 10.93)]
    [InlineData("[server] s1 done: prompt=128 tok, gen=256 tok, 15.0 tok/s", 15.0)]
    public void TryParseTokensPerSecond_ReadsEngineLogFormats(string line, double expected)
    {
        Assert.True(AppStatusService.TryParseTokensPerSecond(line, out var actual));
        Assert.Equal(expected, actual, 6);
    }

    [Theory]
    [InlineData("0.40.036.911 I slot print_timing: id 0 | task 0 | prompt eval time = 12864.16 ms / 5965 tokens ( 2.16 ms per token, 463.69 tokens per second)")]
    [InlineData("0.40.036.916 I slot print_timing: id 0 | task 0 | total time = 16798.95 ms / 6009 tokens")]
    [InlineData("[app] Loading model...")]
    [InlineData("")]
    public void TryParseTokensPerSecond_IgnoresPromptEvalAndOtherLines(string line)
    {
        Assert.False(AppStatusService.TryParseTokensPerSecond(line, out _));
    }

    [Fact]
    public void RecordTokensFromLog_UpdatesLastKnownValue_AndIgnoresInvalidRates()
    {
        AppStatusService.RecordTokensPerSecond(1.234);
        AppStatusService.RecordTokensFromLog("1.37.214.205 I slot print_timing: id 0 | task 126 | n_gen = 100, tg = 10.47 t/s, tg_3s = 10.57 t/s");
        Assert.Equal(10.47, AppStatusService.LastTokensPerSecond);

        AppStatusService.RecordTokensPerSecond(-5);
        AppStatusService.RecordTokensPerSecond(double.NaN);
        Assert.Equal(10.47, AppStatusService.LastTokensPerSecond);
    }

    [Fact]
    public void StreamedRate_IsUsedForRemoteOnlyWhenEngineDidNotReportInSameRequest()
    {
        AppStatusService.RecordTokensFromLog(
            "0.53.209.638 I slot print_timing: id 0 | task 74 | eval time = 2696.26 ms / 105 tokens ( 25.93 ms per token, 38.57 tokens per second)");
        AppStatusService.RecordStreamedTokensPerSecond(130.9, Environment.TickCount64 - 50);
        Assert.Equal(38.57, AppStatusService.LastTokensPerSecond ?? 0, 3);

        AppStatusService.RecordStreamedTokensPerSecond(42.5, Environment.TickCount64 + 5);
        Assert.Equal(42.5, AppStatusService.LastTokensPerSecond ?? 0, 3);
    }

    [Fact]
    public void DescribeTokensPerSecond_FormatsLastKnownOrMissing()
    {
        Assert.Equal("10.5 tok/s", StatusView.DescribeTokensPerSecond(10.47));
        Assert.Equal("not measured yet", StatusView.DescribeTokensPerSecond(null));
        Assert.Equal("not measured yet", StatusView.DescribeTokensPerSecond(0));
    }

    [Fact]
    public void EngineCard_ShowsTokenSpeedLabel()
    {
        var code = File.ReadAllText(Path.Combine(FindRepoRoot(), "StatusView.xaml.cs"));
        Assert.Contains("AddPair(EngineRightPanel, \"▚\", \"Token\", DescribeTokensPerSecond(AppStatusService.LastTokensPerSecond))", code);
        Assert.Contains("Token (last known):", code);
        Assert.DoesNotContain("\"Token per second\"", code);
    }

    // ---------------------------------------------------------------------
    // Log fullness
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(0, 128_000, 0)]
    [InlineData(64_000, 128_000, 50)]
    [InlineData(128_000, 128_000, 100)]
    [InlineData(200_000, 128_000, 100)]
    [InlineData(-5, 128_000, 0)]
    public void ComputeLogFillPercent_ClampsZeroToHundred(int chars, int max, int expected)
    {
        Assert.Equal(expected, StatusView.ComputeLogFillPercent(chars, max));
    }

    /// <summary>List_macros next-step guidance and the post-catalog nudge keep small models calling run_macro.</summary>
    [Fact]
    public void ChatClient_NudgesRunMacroAfterListMacros_WhenModelStopsInText()
    {
        var code = File.ReadAllText(Path.Combine(FindRepoRoot(), "Services", "ChatClient.cs"));
        Assert.Contains("listMacrosCalled && !macroExecuted && macroNudges < 1", code);
        Assert.Contains("You listed the macro catalog but stopped without calling run_macro", code);
        Assert.Contains("call run_macro now with name and arguments as a JSON object string", code);
    }

    [Fact]
    public void ComputeChatLogFillPercent_UsesLargerOfTextAndMessageCaps()
    {
        Assert.Equal(0, ChatController.ComputeChatLogFillPercent(0, 0, 120));
        Assert.Equal(50, ChatController.ComputeChatLogFillPercent(2, 250_000, 120));
        Assert.Equal(50, ChatController.ComputeChatLogFillPercent(60, 100, 120));
        Assert.Equal(100, ChatController.ComputeChatLogFillPercent(500, 1_000_000, 120));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(79, false)]
    [InlineData(80, true)]
    [InlineData(100, true)]
    public void LogFullness_OnlyTurnsRedWhenNearlyFull(int percent, bool expected)
    {
        Assert.Equal(expected, StatusView.IsLogNearlyFull(percent));
        Assert.Equal(expected, ChatController.IsChatLogNearlyFull(percent));
    }

    [Fact]
    public void StatusLogHeader_RemovesCopyButton_AndShowsGrayFullnessLabel()
    {
        var root = FindRepoRoot();
        var doc = XDocument.Load(Path.Combine(root, "StatusView.xaml"));
        Assert.DoesNotContain(doc.Descendants(), e => (string?)e.Attribute("Click") == "CopyLog_Click");
        Assert.DoesNotContain(doc.Descendants(), e => (string?)e.Attribute("Click") == "ExportLog_Click");
        Assert.DoesNotContain(doc.Descendants(),
            e => e.Name.LocalName == "Button" && (string?)e.Attribute("Content") == "Export");

        var label = doc.Descendants().SingleOrDefault(e => (string?)e.Attribute(Xaml + "Name") == "LogUsageText");
        Assert.NotNull(label);
        Assert.Equal("{DynamicResource MutedBrush}", (string?)label!.Attribute("Foreground"));
        Assert.Equal("Log 0% full", (string?)label.Attribute("Text"));

        var code = File.ReadAllText(Path.Combine(root, "StatusView.xaml.cs"));
        Assert.DoesNotContain("CopyLog_Click", code);
        Assert.DoesNotContain("ExportLog_Click", code);
        Assert.Contains("BuildSystemLogExportText()", code);
        Assert.Contains("LogUsageText.Text = $\"Log {percent}% full\";", code);
        Assert.Contains("IsLogNearlyFull(percent) ? LogFullBrush", code);
        Assert.Contains("ComputeLogFillPercent(_logChars, MaxLogLength)", code);
    }

    [Fact]
    public void ChatHeader_ShowsGrayChatLogFullness_AndRichTextBoxAllowsLinkNavigation()
    {
        var root = FindRepoRoot();
        var doc = XDocument.Load(Path.Combine(root, "ChatView.xaml"));
        Assert.DoesNotContain(doc.Descendants(),
            e => (string?)e.Attribute(Xaml + "Name") == "ExportChatBtn");
        Assert.DoesNotContain(doc.Descendants(),
            e => e.Name.LocalName == "Button" && (string?)e.Attribute("Content") == "Export");
        var label = doc.Descendants().SingleOrDefault(e => (string?)e.Attribute(Xaml + "Name") == "ChatLogUsageText");
        Assert.NotNull(label);
        Assert.Equal("{DynamicResource MutedBrush}", (string?)label!.Attribute("Foreground"));
        Assert.Equal("Log 0% full", (string?)label.Attribute("Text"));

        var box = doc.Descendants().SingleOrDefault(e =>
            e.Name.LocalName == "RichTextBox" && (string?)e.Attribute(Xaml + "Name") == "MessageTextBlock");
        Assert.NotNull(box);
        Assert.Equal("True", (string?)box!.Attribute("IsDocumentEnabled"));

        var code = File.ReadAllText(Path.Combine(root, "ChatView.xaml.cs"));
        Assert.DoesNotContain("ExportChat_Click", code);
        Assert.Contains("UpdateChatLogUsage", code);
        Assert.Contains("ChatLogFillPercent", code);
        Assert.Contains("ChatLogUsageText.Text = $\"Log {percent}% full\";", code);
        Assert.Contains("ChatController.IsChatLogNearlyFull(percent) ? LogFullBrush", code);
    }

    // ---------------------------------------------------------------------
    // Log folder
    // ---------------------------------------------------------------------

    [Fact]
    public void AppSettings_LogFolder_DefaultsToLog_AndResolvesFromRuntime()
    {
        Assert.Equal("Log", new AppSettings().LogFolder);
        Assert.Equal("Log", SettingsService.DefaultLogFolderName);
        var expected = SettingsService.ResolveRuntimePath(SettingsService.DefaultLogFolderName);
        Assert.Equal(expected, SettingsService.ResolveFolderForLoad(null, SettingsService.DefaultLogFolderName));
        Assert.Equal(expected, SettingsService.ResolveFolderForLoad("  ", SettingsService.DefaultLogFolderName));
    }

    [Fact]
    public void EnsureLogFolder_CreatesCustomFolder()
    {
        using var dir = new TestDirectory();
        var folder = Path.Combine(dir.Path, "MyLogs");
        Assert.Equal(folder, SettingsService.EnsureLogFolder(folder));
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void DirectoryCard_HasLogFolderSelection()
    {
        var root = FindRepoRoot();
        var doc = XDocument.Load(Path.Combine(root, "MainWindow.xaml"));
        var box = doc.Descendants().SingleOrDefault(e => (string?)e.Attribute(Xaml + "Name") == "LogFolderBox");
        Assert.NotNull(box);
        Assert.Equal("LogFolderBox_LostFocus", (string?)box!.Attribute("LostFocus"));

        var browse = doc.Descendants().SingleOrDefault(e => (string?)e.Attribute(Xaml + "Name") == "LogBrowseBtn");
        Assert.NotNull(browse);
        Assert.Equal("BrowseLogFolder_Click", (string?)browse!.Attribute("Click"));

        var xaml = File.ReadAllText(Path.Combine(root, "MainWindow.xaml"));
        Assert.True(xaml.IndexOf("x:Name=\"LogFolderBox\"", StringComparison.Ordinal) >= 0);
        Assert.True(xaml.IndexOf("x:Name=\"LogFolderBox\"", StringComparison.Ordinal) <
                    xaml.IndexOf("x:Name=\"TrainingFolderBox\"", StringComparison.Ordinal),
            "Directory card should list Log folder before Training folder.");

        var code = File.ReadAllText(Path.Combine(root, "MainWindow.xaml.cs"));
        Assert.Contains("LogFolderBox.Text = SettingsService.DisplayPath(settings.LogFolder);", code);
        Assert.Contains("private void BrowseLogFolder_Click", code);
        Assert.Contains("private void ApplyLogFolder", code);
        Assert.Contains("AppendLog(\"[app] Log folder changed to \\\"\" + settings.LogFolder + \"\\\".\");", code);
    }

    [Fact]
    public void LogExports_UseSlashCommand_ToConfiguredLogFolder()
    {
        var root = FindRepoRoot();
        var status = File.ReadAllText(Path.Combine(root, "StatusView.xaml.cs"));
        Assert.DoesNotContain("ExportLog_Click", status);
        Assert.Contains("BuildSystemLogExportText()", status);

        var main = File.ReadAllText(Path.Combine(root, "MainWindow.xaml.cs"));
        Assert.Contains("systemLogExportProvider: BuildSystemLogExportForCommand", main);
        Assert.Contains("private string BuildSystemLogExportForCommand()", main);
        Assert.Contains("BuildSystemLogExportText()", main);

        var chat = File.ReadAllText(Path.Combine(root, "ChatView.xaml.cs"));
        Assert.DoesNotContain("ExportChat_Click", chat);
        Assert.DoesNotContain("SaveFileDialog", chat);

        var controller = File.ReadAllText(Path.Combine(root, "Services", "ChatController.cs"));
        Assert.Contains("public string ExportFolder => SettingsService.EnsureLogFolder(_settingsService.Settings.LogFolder);", controller);
        Assert.Contains("private void ExportFromCommand(string args)", controller);
        Assert.Contains("ChatCommands.TryWriteUniqueFile", controller);
        Assert.Contains("RunMacroFromCommandAsync", controller);
    }

    // ---------------------------------------------------------------------
    // Clickable links in chat
    // ---------------------------------------------------------------------

    [Fact]
    public void BuildInlines_MakesBareUrlWithTrailingPeriodClickable()
    {
        var span = MessageTextConverter.BuildInlines(
            "Open https://www.youtube.com/playlist?list=PLTXvepW544e4.");
        var link = Assert.Single(span.Inlines.OfType<Hyperlink>());
        Assert.Equal("https://www.youtube.com/playlist?list=PLTXvepW544e4", link.NavigateUri!.AbsoluteUri);
        var label = string.Concat(link.Inlines.OfType<Run>().Select(r => r.Text));
        Assert.Equal("https://www.youtube.com/playlist?list=PLTXvepW544e4", label);
        var plain = string.Concat(span.Inlines.OfType<Run>().Select(r => r.Text));
        Assert.Contains(".", plain);
    }

    [Fact]
    public void BuildInlines_LinkifiesMarkdownImageWithoutLeavingBang()
    {
        var span = MessageTextConverter.BuildInlines("![diagram](https://example.test/diagram.png)");
        var link = Assert.Single(span.Inlines.OfType<Hyperlink>());
        Assert.Equal("https://example.test/diagram.png", link.NavigateUri!.AbsoluteUri);
        Assert.Equal("diagram", string.Concat(link.Inlines.OfType<Run>().Select(r => r.Text)));
        var plain = string.Concat(span.Inlines.OfType<Run>().Select(r => r.Text));
        Assert.DoesNotContain("!", plain);
    }

    [Fact]
    public void BuildInlines_LinkifiesFileAndImageUrlsForOpenLinkKinds()
    {
        var span = MessageTextConverter.BuildInlines(
            "Report: https://example.test/report.pdf and photo: https://example.test/photo.jpg");
        var links = span.Inlines.OfType<Hyperlink>().ToList();
        Assert.Equal(2, links.Count);
        Assert.Equal(LinkKind.File, LinkOpener.Classify(links[0].NavigateUri!.AbsoluteUri));
        Assert.Equal(LinkKind.Image, LinkOpener.Classify(links[1].NavigateUri!.AbsoluteUri));
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LocalAiServer.csproj")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
               ?? throw new InvalidOperationException("LocalAiServer.csproj was not found.");
    }
}
