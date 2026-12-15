using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Source/XAML contract tests for the Network Chat settings card: the
/// loopback-only checkbox and named firewall button exist and are wired, the
/// main window persists and displays loopback mode, and the README documents
/// loopback-only mode (127.0.0.1 URL, off by default, no firewall rule needed).
/// </summary>
public sealed class NetworkSettingsUiTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly XDocument MainWindowXaml = XDocument.Load(Path.Combine(RepoRoot, "MainWindow.xaml"));
    private static readonly string MainWindowCode = File.ReadAllText(Path.Combine(RepoRoot, "MainWindow.xaml.cs"));
    private static readonly string Readme = File.ReadAllText(Path.Combine(RepoRoot, "README.md"));

    [Fact]
    public void WebChatLoopbackCheck_ExistsInNetworkCard_AndUsesBehaviorHandlers()
    {
        var checkBox = RequireNamedElement("WebChatLoopbackCheck");

        Assert.Equal("BehaviorCheck_Changed", (string?)checkBox.Attribute("Checked"));
        Assert.Equal("BehaviorCheck_Changed", (string?)checkBox.Attribute("Unchecked"));

        var label = string.Join(" ",
            new[] { (string?)checkBox.Attribute("Content"), (string?)checkBox.Attribute("Text") }
                .Concat(checkBox.Descendants().Select(element => (string?)element.Attribute("Text"))));
        Assert.Contains("Allow browser chat on this PC only (127.0.0.1; no LAN access)", label);

        var tooltip = (string?)checkBox.Attribute("ToolTip") ?? "";
        Assert.Contains("Off by default", tooltip, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WebChatLoopbackCheck_FollowsWebChatEnabledCheck()
    {
        var enabled = RequireNamedElement("WebChatEnabledCheck");
        var loopback = RequireNamedElement("WebChatLoopbackCheck");

        var elements = MainWindowXaml.Descendants().ToList();
        Assert.True(
            elements.IndexOf(enabled) < elements.IndexOf(loopback),
            "WebChatLoopbackCheck must appear after WebChatEnabledCheck in MainWindow.xaml.");
    }

    [Fact]
    public void AllowFirewallBtn_Exists_AndIsWiredToClickHandler()
    {
        var button = RequireNamedElement("AllowFirewallBtn");

        Assert.Equal("AllowFirewall_Click", (string?)button.Attribute("Click"));
        Assert.Contains("Windows Firewall", (string?)button.Attribute("Content") ?? "");
    }

    [Fact]
    public void MainWindow_Code_WiresLoopbackSettingAndUi()
    {
        Assert.Contains("AllowFirewallBtn.IsEnabled = !settings.WebChatLoopbackOnly;", MainWindowCode);
        Assert.Contains("WebChatLoopbackCheck.IsChecked = settings.WebChatLoopbackOnly;", MainWindowCode);
        Assert.Contains("settings.WebChatLoopbackOnly = WebChatLoopbackCheck.IsChecked == true;", MainWindowCode);
        Assert.Contains("settings.WebChatLoopbackOnly = defaults.WebChatLoopbackOnly;", MainWindowCode);
        Assert.Contains("\"Local browser chat: \"", MainWindowCode);
        Assert.Contains("\"Network chat: \"", MainWindowCode);

        // AllowFirewall_Click must bail out before elevation while loopback mode is active.
        var handlerStart = MainWindowCode.IndexOf("private void AllowFirewall_Click", StringComparison.Ordinal);
        Assert.True(handlerStart >= 0, "AllowFirewall_Click was not found in MainWindow.xaml.cs.");
        var elevation = MainWindowCode.IndexOf("StartElevatedPowerShell(command)", handlerStart, StringComparison.Ordinal);
        Assert.True(elevation > handlerStart, "AllowFirewall_Click must still call StartElevatedPowerShell.");
        var loopbackGuard = MainWindowCode.IndexOf("WebChatLoopbackOnly", handlerStart, StringComparison.Ordinal);
        Assert.True(
            loopbackGuard > handlerStart && loopbackGuard < elevation,
            "AllowFirewall_Click must check loopback mode and return before elevating.");
    }

    [Fact]
    public void Readme_DocumentsLoopbackOnlyMode()
    {
        var normalized = string.Join(" ", Readme.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        Assert.Contains("loopback", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("127.0.0.1", normalized);
        Assert.Contains("off by default", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no Windows Firewall rule is needed", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "Allow browser chat on this PC only (127.0.0.1; no LAN access)",
            normalized);
    }

    private static XElement RequireNamedElement(string name)
    {
        var element = MainWindowXaml.Descendants()
            .FirstOrDefault(candidate => (string?)candidate.Attribute(Xaml + "Name") == name);
        Assert.True(element is not null, $"MainWindow.xaml must define an element named {name}.");
        return element!;
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LocalAiServer.csproj")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException(
                $"LocalAiServer.csproj was not found in any parent directory of {AppContext.BaseDirectory}.");
        }

        return directory.FullName;
    }
}
