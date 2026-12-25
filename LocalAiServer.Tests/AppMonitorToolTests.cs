using System;
using LocalAiServer.Services;
using LocalAiServer.Services.Harness;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class AppMonitorToolTests
{
    [Fact]
    public void AppMonitor_IsRegisteredReadOnlyAndNetworkAvailable()
    {
        var tool = new ChatClient().Registry.Get("app_monitor");

        Assert.NotNull(tool);
        Assert.Equal("app_monitor", tool!.Name);
        Assert.Equal(RiskLevel.ReadOnly, tool.Risk);
        Assert.True(tool.NetworkAvailable);
    }

    [Fact]
    public void AppMonitor_AppearsInToolContracts()
    {
        Assert.Contains("\"app_monitor\"", ChatClient.ToolContractsJsonForTests());
    }

    [Fact]
    public void DescribeForTool_NoMatch_ReportsNoWindows()
    {
        var text = SystemAppMonitor.DescribeForTool("no-such-app-xyz", 5);

        Assert.StartsWith("App monitor: no app windows matched", text);
    }
}
