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

        // After clearing the CA, RestoreDefaults must not restart the HTTPS listener/CA
        // in this session; it must keep it stopped and only refresh the UI until restart.
        var tailStart = handler.IndexOf("LoadSettingsIntoPanel();", clearEnd, StringComparison.Ordinal);
        Assert.True(tailStart >= clearEnd);
        var tail = handler[tailStart..];
        Assert.Contains("if (clearPermissions) UpdateWebChatUi(); else UpdateWebChatServer();", tail);
        Assert.DoesNotContain("\n        UpdateWebChatServer();", tail);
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

    [Fact]
    public void ExternalApiControls_ExistAndAreWired()
    {
        var enabled = RequireNamedElement("ExternalApiEnabledCheck");
        Assert.Equal("BehaviorCheck_Changed", (string?)enabled.Attribute("Checked"));
        Assert.Equal("BehaviorCheck_Changed", (string?)enabled.Attribute("Unchecked"));
        Assert.Contains("Allow external AI API (OpenAI-compatible)", (string?)enabled.Attribute("Content") ?? "");

        var url = RequireNamedElement("ExternalApiUrlText");
        Assert.True(string.Equals("True", (string?)url.Attribute("IsReadOnly"), StringComparison.OrdinalIgnoreCase),
            "ExternalApiUrlText must be read-only.");

        Assert.NotNull(RequireNamedElement("ExternalApiStatusText"));

        var tokenBox = RequireNamedElement("LocalApiTokenBox");
        Assert.Equal("LocalApiTokenBox_LostFocus", (string?)tokenBox.Attribute("LostFocus"));

        Assert.Contains("ExternalApiEnabledCheck.IsChecked = settings.ExternalApiEnabled;", MainWindowCode);
        Assert.Contains("LocalApiTokenBox.Text = settings.LocalApiToken ?? \"\";", MainWindowCode);
        Assert.Contains("settings.ExternalApiEnabled = ExternalApiEnabledCheck.IsChecked == true;", MainWindowCode);
        Assert.Contains("private void LocalApiTokenBox_LostFocus", MainWindowCode);
        Assert.Contains("settings.LocalApiToken = token;", MainWindowCode);
        Assert.Contains("ExternalApiUrlText.Text =", MainWindowCode);
        Assert.Contains("ExternalApiStatusText.Text =", MainWindowCode);

        // External API alone (web chat disabled) must still trust the HTTPS local CA.
        var webChatStart = MainWindowCode.IndexOf("private void UpdateWebChatServer", StringComparison.Ordinal);
        Assert.True(webChatStart >= 0);
        var webChatEnd = MainWindowCode.IndexOf("\n    }", webChatStart, StringComparison.Ordinal);
        Assert.True(webChatEnd > webChatStart);
        var webChatHandler = MainWindowCode[webChatStart..webChatEnd];
        Assert.Contains(
            "if ((settings.WebChatEnabled || settings.ExternalApiEnabled) && settings.WebChatUseHttps) EnsureLocalCaTrustedOnce();",
            webChatHandler);
    }

    [Fact]
    public void AiSourceCombo_SelectionChanged_StopsServerOnlyOnce()
    {
        var handlerStart = MainWindowCode.IndexOf("private void AiSourceCombo_SelectionChanged", StringComparison.Ordinal);
        Assert.True(handlerStart >= 0, "AiSourceCombo_SelectionChanged was not found in MainWindow.xaml.cs.");
        var handlerEnd = MainWindowCode.IndexOf("\n    }", handlerStart, StringComparison.Ordinal);
        Assert.True(handlerEnd > handlerStart);
        var handler = MainWindowCode[handlerStart..handlerEnd];

        var stops = handler.Split("_ = StopServerFromTrayAsync();").Length - 1;
        Assert.Equal(1, stops);
    }

    [Fact]
    public void RestoreDefaults_StopsWebChatBeforeClearingCa()
    {
        var handlerStart = MainWindowCode.IndexOf("private void RestoreDefaults_Click", StringComparison.Ordinal);
        Assert.True(handlerStart >= 0, "RestoreDefaults_Click was not found in MainWindow.xaml.cs.");
        var handlerEnd = MainWindowCode.IndexOf("\n    }", handlerStart, StringComparison.Ordinal);
        Assert.True(handlerEnd > handlerStart);
        var handler = MainWindowCode[handlerStart..handlerEnd];

        var clearStart = handler.IndexOf("if (clearPermissions)", StringComparison.Ordinal);
        var clearEnd = handler.IndexOf("LoadSettingsIntoPanel();", clearStart, StringComparison.Ordinal);
        Assert.True(clearStart >= 0 && clearEnd > clearStart);
        var clearBlock = handler[clearStart..clearEnd];

        var stopIndex = clearBlock.IndexOf("_webChat.Stop()", StringComparison.Ordinal);
        var clearIndex = clearBlock.IndexOf("ClearDefaultForCurrentUser", StringComparison.Ordinal);
        Assert.True(stopIndex >= 0, "The clearPermissions block must stop the network chat listener.");
        Assert.True(clearIndex >= 0, "The clearPermissions block must clear the trusted local CA.");
        Assert.True(stopIndex < clearIndex, "_webChat.Stop() must run before ClearDefaultForCurrentUser.");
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
