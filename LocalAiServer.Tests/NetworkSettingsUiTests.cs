using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using LocalAiServer.Models;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Source/XAML contract tests for the Network Chat settings card: the old
/// loopback-only, self-signed HTTPS and PC-read checkboxes are removed, network
/// chat HTTPS is on by default via the local CA, the firewall button is always
/// available, and the README documents the folder-limited read-only access.
/// </summary>
public sealed class NetworkSettingsUiTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly XDocument MainWindowXaml = XDocument.Load(Path.Combine(RepoRoot, "MainWindow.xaml"));
    private static readonly string MainWindowCode = File.ReadAllText(Path.Combine(RepoRoot, "MainWindow.xaml.cs"));
    private static readonly string Readme = File.ReadAllText(Path.Combine(RepoRoot, "README.md"));

    [Theory]
    [InlineData("WebChatLoopbackCheck")]
    [InlineData("WebChatHttpsCheck")]
    [InlineData("AllowBrowserPcReadCheck")]
    public void RemovedNetworkChatCheckboxes_AreNotInMainWindow(string name)
    {
        Assert.DoesNotContain(MainWindowXaml.Descendants(),
            element => (string?)element.Attribute(Xaml + "Name") == name);
    }

    [Fact]
    public void RemovedLabels_AreNotInMainWindow()
    {
        var text = string.Join(" ", MainWindowXaml.Descendants()
            .Select(element => (string?)element.Attribute("Text"))
            .Where(value => value is not null));

        Assert.DoesNotContain("Allow network chat on this PC only (127.0.0.1; no LAN access)", text);
        Assert.DoesNotContain("Use HTTPS (self-signed)", text);
        Assert.DoesNotContain("Allow network chat to access this PC (read-only)", text);
    }

    [Fact]
    public void AllowFirewallBtn_Exists_AndIsAlwaysEnabled()
    {
        var button = RequireNamedElement("AllowFirewallBtn");

        Assert.Equal("AllowFirewall_Click", (string?)button.Attribute("Click"));
        Assert.Contains("Windows Firewall", (string?)button.Attribute("Content") ?? "");
        Assert.Contains("AllowFirewallBtn.IsEnabled = true;", MainWindowCode);

        // No loopback-only early return remains in the firewall handler.
        var handlerStart = MainWindowCode.IndexOf("private void AllowFirewall_Click", StringComparison.Ordinal);
        Assert.True(handlerStart >= 0, "AllowFirewall_Click was not found in MainWindow.xaml.cs.");
        var handlerEnd = MainWindowCode.IndexOf("\n    }", handlerStart, StringComparison.Ordinal);
        Assert.True(handlerEnd > handlerStart);
        var handler = MainWindowCode[handlerStart..handlerEnd];
        Assert.DoesNotContain("WebChatLoopbackOnly", handler);
        Assert.Contains("StartElevatedPowerShell(command)", handler);
    }

    [Fact]
    public void MainWindow_Code_RemovesOldSettingUiBindings()
    {
        Assert.DoesNotContain("WebChatLoopbackCheck", MainWindowCode);
        Assert.DoesNotContain("WebChatHttpsCheck", MainWindowCode);
        Assert.DoesNotContain("AllowBrowserPcReadCheck", MainWindowCode);
        Assert.Contains("Network chat: \"", MainWindowCode);
        Assert.Contains("LocalCertificateAuthority", MainWindowCode);
    }

    [Fact]
    public void RestoreDefaultsEverything_ClearsTrustedLocalCa()
    {
        var handlerStart = MainWindowCode.IndexOf("private void RestoreDefaults_Click", StringComparison.Ordinal);
        Assert.True(handlerStart >= 0, "RestoreDefaults_Click was not found in MainWindow.xaml.cs.");
        var handlerEnd = MainWindowCode.IndexOf("\n    }", handlerStart, StringComparison.Ordinal);
        Assert.True(handlerEnd > handlerStart);
        var handler = MainWindowCode[handlerStart..handlerEnd];

        Assert.Contains("ConfirmResult.Everything", handler);
        Assert.Contains("ClearDefaultForCurrentUser", handler);
        Assert.Contains("certificate store", handler);
        var clearStart = handler.IndexOf("if (clearPermissions)", StringComparison.Ordinal);
        var clearEnd = handler.IndexOf("LoadSettingsIntoPanel();", clearStart, StringComparison.Ordinal);
        Assert.True(clearStart >= 0 && clearEnd > clearStart);
        var clearBlock = handler[clearStart..clearEnd];
        Assert.Contains("StartupManager.Apply", clearBlock);
        Assert.Contains("RemoveAppFirewallRulesElevated()", clearBlock);
        Assert.Contains("ClearDefaultForCurrentUser", clearBlock);
    }

    [Fact]
    public void RestoreDefaults_ResetsEveryPersistedAppSetting()
    {
        var handlerStart = MainWindowCode.IndexOf("private void RestoreDefaults_Click", StringComparison.Ordinal);
        Assert.True(handlerStart >= 0, "RestoreDefaults_Click was not found in MainWindow.xaml.cs.");
        var handlerEnd = MainWindowCode.IndexOf("\n    }", handlerStart, StringComparison.Ordinal);
        Assert.True(handlerEnd > handlerStart);
        var handler = MainWindowCode[handlerStart..handlerEnd];

        var resetStart = handler.IndexOf("settings.EngineKind = defaults.EngineKind;", StringComparison.Ordinal);
        var resetEnd = handler.IndexOf("_currentHotkey = defaults.QuickChatHotkey;", resetStart, StringComparison.Ordinal);
        Assert.True(resetStart >= 0 && resetEnd > resetStart);
        var resetBlock = handler[resetStart..resetEnd];

        var writableSettings = typeof(AppSettings)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.CanWrite && property.SetMethod?.IsPublic == true)
            .Select(property => property.Name)
            .ToList();
        Assert.NotEmpty(writableSettings);
        foreach (var propertyName in writableSettings)
        {
            Assert.Contains($"settings.{propertyName} =", resetBlock);
        }
    }

    [Fact]
    public void AppSettings_HttpsDefaultsOn_AndLegacyTogglesAreIgnored()
    {
        var settings = new AppSettings();
        Assert.True(settings.WebChatUseHttps);
        Assert.False(settings.WebChatLoopbackOnly);
        Assert.True(settings.AllowBrowserPcRead);
    }

    [Fact]
    public void Readme_DocumentsHttpsLocalCaAndFolderLimitedReadOnlyAccess()
    {
        var normalized = string.Join(" ", Readme.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        Assert.Contains("HTTPS", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("local CA", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Models", normalized);
        Assert.Contains("Resources", normalized);
        Assert.Contains("Training", normalized);
        Assert.Contains("Engines", normalized);
        Assert.DoesNotContain("Allow network chat on this PC only (127.0.0.1; no LAN access)", normalized);
        Assert.DoesNotContain("Use HTTPS (self-signed)", normalized);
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
