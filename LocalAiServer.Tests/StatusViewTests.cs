using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Status panel App usage presentation: the app's own working set (which excludes the
/// separately launched engine process) is gauged against the RAM still free, not total
/// physical RAM.
/// </summary>
public sealed class StatusViewTests
{
    [Fact]
    public void DescribeAppUsage_GaugesAgainstFreeRam()
    {
        const long appBytes = 512L * 1024 * 1024;
        const ulong freeRamBytes = 12UL * 1024 * 1024 * 1024;

        var usage = StatusView.DescribeAppUsage(appBytes, freeRamBytes);

        Assert.NotNull(usage.Fraction);
        Assert.Equal(appBytes / (double)freeRamBytes, usage.Fraction!.Value, 10);
        Assert.Contains("free RAM", usage.Value);
        Assert.Equal("4% of free", usage.Note);
    }

    [Fact]
    public void DescribeAppUsage_AppLargerThanFreeRam_ReportsOverBudgetFraction()
    {
        const long appBytes = 2L * 1024 * 1024 * 1024;
        const ulong freeRamBytes = 1UL * 1024 * 1024 * 1024;

        var usage = StatusView.DescribeAppUsage(appBytes, freeRamBytes);

        Assert.NotNull(usage.Fraction);
        Assert.Equal(2.0, usage.Fraction!.Value, 10);
        Assert.Equal("200% of free", usage.Note);
    }

    [Theory]
    [InlineData(0, 12UL * 1024 * 1024 * 1024)]
    [InlineData(512L * 1024 * 1024, 0)]
    public void DescribeAppUsage_MissingData_IsNotAvailable(long appBytes, ulong freeRamBytes)
    {
        var usage = StatusView.DescribeAppUsage(appBytes, freeRamBytes);

        Assert.Equal("not available", usage.Value);
        Assert.Null(usage.Note);
        Assert.Null(usage.Fraction);
    }

    [Fact]
    public void DescribeVram_WithGpuData_ShowsUsedOfTotalAndFraction()
    {
        var vram = StatusView.DescribeVram(2048, 8192, parsed: true);

        Assert.Equal("2 GB used of 8 GB", vram.Value);
        Assert.NotNull(vram.Fraction);
        Assert.Equal(0.25, vram.Fraction!.Value, 10);
        Assert.Equal("25% used", vram.Note);
    }

    [Fact]
    public void DescribeVram_OverTotal_ReportsFullFraction()
    {
        var vram = StatusView.DescribeVram(12288, 8192, parsed: true);

        Assert.Equal(1.5, vram.Fraction!.Value, 10);
        Assert.Equal("150% used", vram.Note);
    }

    [Theory]
    [InlineData(false, 2048, 8192)]
    [InlineData(true, 0, 0)]
    [InlineData(true, 2048, 0)]
    public void DescribeVram_MissingData_IsNotAvailable(bool parsed, double usedMiB, double totalMiB)
    {
        var vram = StatusView.DescribeVram(usedMiB, totalMiB, parsed);

        Assert.Equal("not available", vram.Value);
        Assert.Null(vram.Fraction);
        Assert.Null(vram.Note);
    }

    [Fact]
    public void AppStatusLayout_PutsRamNextToStorage_AndAppUsageNextToMemoryChart()
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var doc = XDocument.Load(Path.Combine(FindRepoRoot(), "StatusView.xaml"));
        XElement Require(string name)
        {
            var element = doc.Descendants()
                .FirstOrDefault(e => (string?)e.Attribute(xaml + "Name") == name);
            Assert.True(element is not null, $"StatusView.xaml must define {name}.");
            return element!;
        }

        Assert.DoesNotContain(doc.Descendants(),
            e => (string?)e.Attribute(xaml + "Name") == "AppVramPanel");
        Assert.DoesNotContain(doc.Descendants(),
            e => (string?)e.Attribute(xaml + "Name") == "AppMetersPanel");

        var ram = Require("AppRamPanel");
        var storage = Require("AppStoragePanel");
        var usage = Require("AppUsagePanel");
        var chart = Require("AppChartPanel");

        Assert.Equal("0", (string?)ram.Attribute("Grid.Row"));
        Assert.Equal("0", (string?)ram.Attribute("Grid.Column"));
        Assert.Equal("0", (string?)storage.Attribute("Grid.Row"));
        Assert.Equal("1", (string?)storage.Attribute("Grid.Column"));
        Assert.Equal("1", (string?)usage.Attribute("Grid.Row"));
        Assert.Equal("0", (string?)usage.Attribute("Grid.Column"));
        Assert.Equal("1", (string?)chart.Attribute("Grid.Row"));
        Assert.Equal("1", (string?)chart.Attribute("Grid.Column"));
    }

    [Fact]
    public void StatusCardsPanel_AllowsTwoColumnsAtThePopOutWindowWidth()
    {
        var doc = XDocument.Load(Path.Combine(FindRepoRoot(), "StatusView.xaml"));
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var panel = doc.Descendants()
            .Single(e => (string?)e.Attribute(xaml + "Name") == "StatusCardsPanel");
        Assert.Equal("{StaticResource CardPanelLayout}", (string?)panel.Attribute("Style"));

        var (min, max, gap) = CardLayoutTokens();
        // At the pop-out's ~955 DIP width the available panel width is about 864 DIP:
        // two full-width cards plus the gap must fit that width.
        const double available = 864;
        Assert.True(min * 2 + gap <= available, $"MinColumnWidth {min} is too wide for two columns.");
        Assert.True(max * 2 + gap <= available + 24, $"MaxColumnWidth {max} is too wide for the compact two-column layout.");
        Assert.Equal(2, ResponsiveCardPanel.ColumnsThatFit(available, max, gap, 4));
    }

    [Fact]
    public void CardPanel_WrapsCardToNewRowInsteadOfShrinkingWhenFullWidthDoesNotFit()
    {
        var (_, max, gap) = CardLayoutTokens();
        // Default 1120-wide window with the 322px menu leaves ~736 DIP of card space:
        // two 420 cards plus the gap (854) do not fit, so the second card wraps to a new row.
        Assert.Equal(1, ResponsiveCardPanel.ColumnsThatFit(736, max, gap, 4));
        Assert.Equal(2, ResponsiveCardPanel.ColumnsThatFit(max * 2 + gap, max, gap, 4));
    }

    [Fact]
    public void CommonCardLayoutTokens_AreDefinedOnceInAppXaml()
    {
        var app = XDocument.Load(Path.Combine(FindRepoRoot(), "App.xaml"));
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var tokens = app.Descendants()
            .Where(e => (string?)e.Attribute(xaml + "Key") is "CardColumnMinWidth" or "CardColumnMaxWidth" or "CardColumnGap")
            .ToDictionary(e => (string)e.Attribute(xaml + "Key")!, e => e.Value);
        Assert.Equal("320", tokens["CardColumnMinWidth"]);
        Assert.Equal("420", tokens["CardColumnMaxWidth"]);
        Assert.Equal("14", tokens["CardColumnGap"]);

        var styles = app.Descendants()
            .Where(e => e.Name.LocalName == "Style")
            .Select(e => (string?)e.Attribute(xaml + "Key"))
            .ToList();
        Assert.Contains("CardPanelLayout", styles);
        Assert.Contains("AppCard", styles);

        var main = XDocument.Load(Path.Combine(FindRepoRoot(), "MainWindow.xaml"));
        var panels = main.Descendants().Where(e => e.Name.LocalName == "ResponsiveCardPanel").ToList();
        Assert.Equal(3, panels.Count);
        Assert.All(panels, panel =>
            Assert.Equal("{StaticResource CardPanelLayout}", (string?)panel.Attribute("Style")));
    }

    private static (double Min, double Max, double Gap) CardLayoutTokens()
    {
        var app = XDocument.Load(Path.Combine(FindRepoRoot(), "App.xaml"));
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        string Value(string key) => app.Descendants()
            .Single(e => (string?)e.Attribute(xaml + "Key") == key).Value;
        return (double.Parse(Value("CardColumnMinWidth"), System.Globalization.CultureInfo.InvariantCulture),
            double.Parse(Value("CardColumnMaxWidth"), System.Globalization.CultureInfo.InvariantCulture),
            double.Parse(Value("CardColumnGap"), System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void StatusBarsAndChart_ResizeWithTheCardInsteadOfUsingStaleWidths()
    {
        var code = File.ReadAllText(Path.Combine(FindRepoRoot(), "StatusView.xaml.cs"));

        Assert.Contains("BarElement(", code);
        Assert.DoesNotContain("BarCanvas(", code);
        Assert.Contains("grid.SizeChanged += (_, e) => Resize(e.NewSize.Width);", code);
        Assert.Contains("border.SizeChanged += (_, e) => FitAndRender(e.NewSize.Width);", code);
    }

    [Fact]
    public void NetworkChatCard_UsesBriefReadOnlyNote_AndHasNoClientStatusLine()
    {
        Assert.Equal(
            "Network chat has READ-ONLY access to these folders (Engines, Models, Resources, Training) on this PC.",
            StatusView.NetworkChatAccessNote);

        var doc = XDocument.Load(Path.Combine(FindRepoRoot(), "StatusView.xaml"));
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        Assert.DoesNotContain(doc.Descendants(),
            e => (string?)e.Attribute(xaml + "Name") is "WebStatusDot" or "WebStatusLineText");
    }

    [Fact]
    public void StatusPopupAndDockedStatus_ShareTheSingleStatusView()
    {
        var main = File.ReadAllText(Path.Combine(FindRepoRoot(), "MainWindow.xaml.cs"));
        var window = File.ReadAllText(Path.Combine(FindRepoRoot(), "StatusWindow.cs"));

        // Only one StatusView is ever constructed; the pop-out hosts that same instance,
        // so layout/card changes in StatusView affect both places identically.
        Assert.Equal(1, CountOccurrences(main, "new StatusView("));
        Assert.DoesNotContain("_statusPopupView", main);
        Assert.Contains("_statusWindow.ViewReleased += AttachStatusViewToPanel;", main);
        Assert.Contains("_statusWindow.ShowStatus(_statusView);", main);
        Assert.Contains("StatusPanel.Child = null;", main);
        Assert.DoesNotContain("_statusPopupView?.AppendLogBatch", main);
        Assert.Contains("ViewReleased?.Invoke();", window);
        Assert.Contains("_viewHost.Children.Add(view);", window);
    }

    [Fact]
    public void EngineMeters_DoNotShowModelLoadingProgressBar()
    {
        var code = File.ReadAllText(Path.Combine(FindRepoRoot(), "StatusView.xaml.cs"));
        Assert.DoesNotContain("\"Model loading\"", code);
        var render = code[code.IndexOf("private void RenderEngineMeters", StringComparison.Ordinal)..];
        render = render[..render.IndexOf("private FrameworkElement FullWidthMeter", StringComparison.Ordinal)];
        Assert.DoesNotContain("LoadPercent", render);
    }

    [Fact]
    public void LogCaps_MatchBetweenMainWindowAndStatusView_AndStayBounded()
    {
        var main = File.ReadAllText(Path.Combine(FindRepoRoot(), "MainWindow.xaml.cs"));
        var status = File.ReadAllText(Path.Combine(FindRepoRoot(), "StatusView.xaml.cs"));

        var mainMax = int.Parse(ConstOf(main, "MaxLogLength"), System.Globalization.CultureInfo.InvariantCulture);
        var statusMax = int.Parse(ConstOf(status, "MaxLogLength"), System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(mainMax, statusMax);
        Assert.InRange(mainMax, 64_000, 128_000);

        var pending = int.Parse(ConstOf(main, "MaxPendingLogChars"), System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(pending, 32_000, 64_000);

        var line = int.Parse(ConstOf(main, "MaxLogLineChars"), System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(line, 512, 1_024);

        Assert.DoesNotContain("200_000", main);
        Assert.DoesNotContain("200_000", status);
        Assert.Contains("BuildSystemLogExportText() => BuildDiagnostics() + Environment.NewLine + LogBox.Text;", status);
        Assert.Contains("MaxLogTrimKeepChars", main);
        Assert.Contains("MaxLogTrimKeepChars", status);
    }

    [Fact]
    public void MainWindow_LogUsesSingleCondenser_AndFlushesOnExportAndFinalDrain()
    {
        var main = File.ReadAllText(Path.Combine(FindRepoRoot(), "MainWindow.xaml.cs"));

        Assert.Equal(1, CountOccurrences(main, "LogCondenser _logCondenser ="));
        Assert.Equal(1, CountOccurrences(main, "_logCondenser.Process("));
        Assert.Contains("private readonly LogCondenser _logCondenser = new();", main);

        var append = SectionBetween(main, "private void AppendLog(string line)", "private void FlushLogSummary()");
        Assert.Contains("_logCondenser.Process(line)", append);
        Assert.True(append.IndexOf("_logCondenser.Process(line)", StringComparison.Ordinal) <
                    append.IndexOf("QueueLogLine(condensed)", StringComparison.Ordinal));

        var serverLog = SectionBetween(main, "private void OnServerLog(string line)", "private async Task RetryAfterContextErrorAsync()");
        Assert.True(serverLog.IndexOf("EngineLaunchTuning.TryParseContextFitError", StringComparison.Ordinal) <
                    serverLog.IndexOf("AppendLog(line)", StringComparison.Ordinal));

        var export = SectionBetween(main, "private void ExportLog_Click", "private void CollapseLog_Click");
        Assert.Contains("FlushLogCondenser();", export);
        Assert.True(export.IndexOf("FlushLogCondenser();", StringComparison.Ordinal) <
                    export.IndexOf("FlushPendingLog();", StringComparison.Ordinal));
        Assert.Contains("File.WriteAllText(dialog.FileName, _logText);", export);

        Assert.Contains("FlushLogCondenser();\n            FlushPendingLog();", main.Replace("\r\n", "\n"));
    }

    [Theory]
    [InlineData(3, 4, 2)]  // 4 cards, 3 columns fit -> 2x2 instead of 3+1
    [InlineData(4, 4, 4)]  // 4 cards, 4 columns fit -> one balanced row
    [InlineData(2, 4, 2)]  // 4 cards, 2 columns fit -> 2x2
    [InlineData(4, 5, 3)]  // 5 cards, 4 columns fit -> 3+2 instead of 4+1
    [InlineData(4, 7, 4)]  // 7 cards, 4 columns fit -> 4+3
    [InlineData(4, 10, 2)] // 10 cards, exact divisor preferred -> 2x5
    public void CardPanel_BalancedColumns_AvoidsOrphanedLastRow(int widthFit, int itemCount, int expected)
    {
        Assert.Equal(expected, ResponsiveCardPanel.BalancedColumns(widthFit, itemCount, balanceRows: true));
    }

    [Fact]
    public void CardPanel_BalancedColumns_DoesNotEngageWhenBalanceRowsOff()
    {
        Assert.Equal(3, ResponsiveCardPanel.BalancedColumns(3, 4, balanceRows: false));
    }

    [Fact]
    public void CardPanel_IsBalancedColumnCount_RejectsLoneLastCard()
    {
        Assert.False(ResponsiveCardPanel.IsBalancedColumnCount(3, 4));
        Assert.True(ResponsiveCardPanel.IsBalancedColumnCount(2, 4));
        Assert.False(ResponsiveCardPanel.IsBalancedColumnCount(4, 5));
        Assert.True(ResponsiveCardPanel.IsBalancedColumnCount(3, 5));
        Assert.True(ResponsiveCardPanel.IsBalancedColumnCount(1, 5));
    }

    private static string ConstOf(string code, string name)
    {
        var match = System.Text.RegularExpressions.Regex.Match(code, $@"\b{name}\s*=\s*([0-9_]+)\s*;");
        Assert.True(match.Success, $"{name} constant not found.");
        return match.Groups[1].Value.Replace("_", "");
    }

    private static string SectionBetween(string text, string start, string end)
    {
        var i = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(i >= 0, $"Missing section start: {start}");
        var j = text.IndexOf(end, i, StringComparison.Ordinal);
        Assert.True(j > i, $"Missing section end: {end}");
        return text[i..j];
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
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
