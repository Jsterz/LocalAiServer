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
