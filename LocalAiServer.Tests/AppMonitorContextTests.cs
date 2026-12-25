using System;
using System.Linq;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class AppMonitorContextTests
{
    [Fact]
    public void Summary_ContainsAppMonitorAndWindowContext()
    {
        var summary = EnvironmentProbe.Summary();

        Assert.Contains("App monitor", summary, StringComparison.Ordinal);
        Assert.Contains("app window", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void DisplayRows_DoesNotIncludeAppMonitorRows()
    {
        foreach (var (label, value) in EnvironmentProbe.DisplayRows())
        {
            Assert.DoesNotContain("app monitor", label, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("app monitor", value, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void SummaryForPrompt_DoesNotThrow_AndContainsWindowRuleWhenNonEmpty()
    {
        var text = SystemAppMonitor.SummaryForPrompt();

        Assert.NotNull(text);
        if (text.Length > 0)
        {
            Assert.Contains("Window rule", text, StringComparison.Ordinal);
        }
    }
}
