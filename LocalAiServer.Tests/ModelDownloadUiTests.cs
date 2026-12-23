using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// UI/source contract tests for the Download button (replacing the old Auto button
/// next to the engine picker), the model download popup window, and local-engine
/// auto-selection when the Local engine AI source is selected.
/// </summary>
public sealed class ModelDownloadUiTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly XDocument MainWindowXaml = XDocument.Load(Path.Combine(RepoRoot, "MainWindow.xaml"));
    private static readonly XDocument DownloadWindowXaml = XDocument.Load(Path.Combine(RepoRoot, "ModelDownloadWindow.xaml"));
    private static readonly string MainWindowCode = File.ReadAllText(Path.Combine(RepoRoot, "MainWindow.xaml.cs"));
    private static readonly string DownloadWindowCode = File.ReadAllText(Path.Combine(RepoRoot, "ModelDownloadWindow.xaml.cs"));

    [Fact]
    public void MainWindow_EngineRow_HasDownloadButton_NotAuto()
    {
        var button = RequireMainWindowElement("DownloadModelsBtn");

        Assert.Equal("Button", button.Name.LocalName);
        Assert.Equal("Download", (string?)button.Attribute("Content"));
        Assert.Equal("DownloadModels_Click", (string?)button.Attribute("Click"));

        Assert.DoesNotContain(MainWindowXaml.Descendants(),
            element => (string?)element.Attribute(Xaml + "Name") == "AutoEngineBtn");
        Assert.DoesNotContain("AutoEngineBtn", MainWindowCode);
        Assert.DoesNotContain("AutoEngine_Click", MainWindowCode);
        Assert.DoesNotContain("Auto: no models found", MainWindowCode);

        // The old Auto behavior text next to the engine picker is gone.
        Assert.DoesNotContain("Pick the best model for this PC and set max context", MainWindowCode);
    }

    [Fact]
    public void MainWindow_Code_OpensDownloadWindow_AndRefreshesModels()
    {
        var handlerStart = MainWindowCode.IndexOf("private async void DownloadModels_Click", StringComparison.Ordinal);
        Assert.True(handlerStart >= 0, "DownloadModels_Click was not found.");
        var handler = MainWindowCode[handlerStart..];

        Assert.Contains("new ModelDownloadWindow(", handler);
        Assert.Contains("dialog.ShowDialog();", handler);
        Assert.Contains("await RefreshModelsAsync();", handler);
        Assert.Contains("ModelDownloadStatusText.Text = message;", handler);
        Assert.Contains("[models] ", handler);
        Assert.Contains("EngineCatalog.Get(kind)", handler);
    }

    [Fact]
    public void MainWindow_AiSourceSwitchToLocal_DetectsAndSelectsEngine()
    {
        var start = MainWindowCode.IndexOf("private void AiSourceCombo_SelectionChanged", StringComparison.Ordinal);
        Assert.True(start >= 0, "AiSourceCombo_SelectionChanged was not found.");
        var end = MainWindowCode.IndexOf("private void RemoteProviderCombo_SelectionChanged", start, StringComparison.Ordinal);
        Assert.True(end > start, "Could not delimit AiSourceCombo_SelectionChanged.");
        var handler = MainWindowCode[start..end];

        var syncCall = handler.IndexOf("SyncDetectedEngineSelection();", StringComparison.Ordinal);
        var remoteBranch = handler.IndexOf("if (remote)", StringComparison.Ordinal);
        Assert.True(syncCall >= 0, "Switching to Local engine must resync the detected engine selection.");
        Assert.True(remoteBranch >= 0 && syncCall > remoteBranch,
            "SyncDetectedEngineSelection must run when switching to the Local engine source.");

        var syncStart = MainWindowCode.IndexOf("private void SyncDetectedEngineSelection", StringComparison.Ordinal);
        Assert.True(syncStart >= 0, "SyncDetectedEngineSelection was not found.");
        var sync = MainWindowCode[syncStart..];
        Assert.Contains("EngineCatalog.Detect(", sync);
        Assert.Contains("AlignEngineKindWithDetected(", sync);
        Assert.Contains("EngineCatalog.ResolveSelection(", sync);
        Assert.Contains("EngineCombo.SelectedItem = selectedItem;", sync);
    }

    [Fact]
    public void MainWindow_UpdateAiSourceUi_UsesDownloadButtonAndStatus()
    {
        var start = MainWindowCode.IndexOf("private void UpdateAiSourceUi", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = MainWindowCode.IndexOf("private void UpdateEngineSettingsLock", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var body = MainWindowCode[start..end];

        Assert.Contains("DownloadModelsBtn.Visibility", body);
        Assert.Contains("ModelDownloadStatusText.Visibility", body);
        Assert.DoesNotContain("AutoEngineBtn", body);
        Assert.DoesNotContain("AutoEngineStatusText", body);
    }

    [Fact]
    public void MainWindow_UpdateEngineSettingsLock_EnablesDownloadWhenLocalEngineInstalled()
    {
        var start = MainWindowCode.IndexOf("private void UpdateEngineSettingsLock", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = MainWindowCode.IndexOf("private void PopulateRemoteModelCombo", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var body = MainWindowCode[start..end];

        Assert.Contains("DownloadModelsBtn.IsEnabled = !remote && HasEngineInstalled;", body);
        Assert.Contains("DownloadModelsBtn.ToolTip", body);
    }

    [Fact]
    public void DownloadWindow_Xaml_HasPopupControls_ListAndInstalledBadge()
    {
        var window = DownloadWindowXaml.Root!;
        Assert.Equal("LocalAiServer.ModelDownloadWindow", (string?)window.Attribute(Xaml + "Class"));
        Assert.Contains("Download models", (string?)window.Attribute("Title") ?? "");

        // The Recommended button was removed: the window opens focused on the recommended model.
        Assert.DoesNotContain(DownloadWindowXaml.Descendants(),
            element => (string?)element.Attribute(Xaml + "Name") == "RecommendedButton");
        Assert.DoesNotContain("Recommended_Click", DownloadWindowCode);

        var download = RequireDownloadElement("DownloadButton");
        Assert.Equal("Download", (string?)download.Attribute("Content"));
        Assert.Equal("Download_Click", (string?)download.Attribute("Click"));

        var close = RequireDownloadElement("CloseButton");
        Assert.Equal("Close_Click", (string?)close.Attribute("Click"));

        Assert.NotNull(RequireDownloadElement("ModelList"));
        Assert.NotNull(RequireDownloadElement("DownloadProgressBar"));
        Assert.NotNull(RequireDownloadElement("StatusText"));

        // Same pill style as the Recommended badge, for installed/downloaded models.
        var xaml = File.ReadAllText(Path.Combine(RepoRoot, "ModelDownloadWindow.xaml"));
        Assert.Contains("Text=\"Recommended\"", xaml);
        Assert.Contains("Text=\"Installed\"", xaml);
        Assert.Contains("Binding InstalledVisibility", xaml);
        Assert.Contains("Binding RecommendedVisibility", xaml);
    }

    [Fact]
    public void DownloadWindow_RemovesHeaderDescriptionLines()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot, "ModelDownloadWindow.xaml"));
        Assert.DoesNotContain("EngineText", xaml);
        Assert.DoesNotContain("PcSpecsText", xaml);
        Assert.DoesNotContain("Available for", xaml);
        Assert.DoesNotContain("showing compatible models", xaml);
        Assert.DoesNotContain("EngineText", DownloadWindowCode);
        Assert.DoesNotContain("PcSpecsText", DownloadWindowCode);
    }

    [Fact]
    public void DownloadWindow_DownloadBecomesStop_AndKeepsDarkListBackground()
    {
        Assert.Contains("DownloadButton.Content = \"Stop\";", DownloadWindowCode);
        Assert.Contains("if (_downloading)", DownloadWindowCode);
        Assert.Contains("_cts?.Cancel();", DownloadWindowCode);
        Assert.Contains("Download stopped. The unfinished file was removed.", DownloadWindowCode);

        // The list must not use IsEnabled=false (WPF would paint a bright disabled background).
        Assert.Contains("ModelList.IsHitTestVisible = !busy;", DownloadWindowCode);
        Assert.Contains("ModelList.Focusable = !busy;", DownloadWindowCode);
        Assert.DoesNotContain("ModelList.IsEnabled = !busy;", DownloadWindowCode);
    }

    [Fact]
    public void DownloadWindow_InstalledModel_ShowsDeleteAndConfirmsBeforeDeleting()
    {
        Assert.Contains("DownloadButton.Content = \"Delete\";", DownloadWindowCode);
        Assert.Contains("if (row is { IsInstalled: true })", DownloadWindowCode);
        Assert.Contains("DeleteSelectedModel(row);", DownloadWindowCode);
        Assert.Contains("ConfirmDialog.Ask(", DownloadWindowCode);
        Assert.Contains("approveText: \"Delete\"", DownloadWindowCode);
        Assert.Contains("_service.DeleteModelFiles(row.Model, _modelsFolder, out var error);", DownloadWindowCode);
        Assert.Contains("LoadRows(selectId: null);", DownloadWindowCode);
    }

    [Fact]
    public void MainWindow_NoModelBanner_ShownWhenNoModelAvailable_AndClearedAfterModelFolderChange()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot, "MainWindow.xaml"));
        var banner = RequireMainWindowElement("NoModelBanner");
        Assert.Equal("Collapsed", (string?)banner.Attribute("Visibility"));
        Assert.NotNull(RequireMainWindowElement("NoModelBannerTitle"));
        Assert.NotNull(RequireMainWindowElement("NoModelBannerText"));
        Assert.Contains("Click=\"DownloadModelFromBanner_Click\"", xaml);
        Assert.Contains("No local AI model found", xaml);

        var helperStart = MainWindowCode.IndexOf("private void UpdateNoModelBanner", StringComparison.Ordinal);
        Assert.True(helperStart >= 0, "UpdateNoModelBanner was not found.");
        var helperEnd = MainWindowCode.IndexOf("private void DownloadModelFromBanner_Click", helperStart, StringComparison.Ordinal);
        Assert.True(helperEnd > helperStart);
        var helper = MainWindowCode[helperStart..helperEnd];
        Assert.Contains("NoModelBanner.Visibility = noModel ? Visibility.Visible : Visibility.Collapsed;", helper);
        Assert.Contains("!settings.IsRemoteMode", helper);
        Assert.Contains("HasEngineInstalled", helper);
        Assert.Contains("ModelCombo.SelectedItem is not ModelItem", helper);
        Assert.Contains("DownloadModelFromBanner_Click", MainWindowCode[helperEnd..]);

        // Banner refreshes when availability changes, after the model list refreshes,
        // and when the selected model changes (changing the Models folder refreshes models).
        var availabilityStart = MainWindowCode.IndexOf("private void UpdateEngineAvailabilityUi", StringComparison.Ordinal);
        Assert.True(availabilityStart >= 0);
        Assert.Contains("UpdateNoModelBanner();", MainWindowCode[availabilityStart..]);

        var refreshStart = MainWindowCode.IndexOf("private async Task RefreshModelsAsync", StringComparison.Ordinal);
        Assert.True(refreshStart >= 0);
        var refreshEnd = MainWindowCode.IndexOf("private void ModelCombo_SelectionChanged", refreshStart, StringComparison.Ordinal);
        var refreshBody = MainWindowCode[refreshStart..refreshEnd];
        Assert.Contains("UpdateNoModelBanner();", refreshBody);
        Assert.Contains("?? items.FirstOrDefault();", refreshBody);

        var selectionStart = refreshEnd;
        var selectionEnd = MainWindowCode.IndexOf("private async Task ReloadModelAsync", selectionStart, StringComparison.Ordinal);
        Assert.Contains("UpdateNoModelBanner();", MainWindowCode[selectionStart..selectionEnd]);

        var applyStart = MainWindowCode.IndexOf("private void ApplyModelsFolder", StringComparison.Ordinal);
        Assert.True(applyStart >= 0);
        var applyEnd = MainWindowCode.IndexOf("private void EnginesFolderBox_LostFocus", applyStart, StringComparison.Ordinal);
        Assert.Contains("_ = RefreshModelsAsync();", MainWindowCode[applyStart..applyEnd]);
    }

    [Fact]
    public void DownloadWindow_Code_UsesCatalogCompatibilityAndDownloader()
    {
        Assert.Contains("ModelCatalog.BuildDownloadList(", DownloadWindowCode);
        Assert.Contains("ModelCatalog.Recommend(_engine, _ramGb, _vramGb)", DownloadWindowCode);
        Assert.Contains("_service.DownloadAsync(", DownloadWindowCode);
        Assert.Contains("Download_Click", DownloadWindowCode);
        Assert.Contains("Close_Click", DownloadWindowCode);
        Assert.Contains("_cts?.Cancel();", DownloadWindowCode);
        Assert.Contains("DownloadedModel = row.Model;", DownloadWindowCode);
        Assert.Contains("IsInstalled", DownloadWindowCode);
    }

    [Fact]
    public void DownloadWindow_OpensFocusedOnRecommendedModel()
    {
        Assert.Contains("Loaded += (_, _) => FocusSelectedRow();", DownloadWindowCode);
        Assert.Contains("rows.FirstOrDefault(r => r.IsRecommended)", DownloadWindowCode);
        Assert.Contains("ModelList.SelectedItem = selected;", DownloadWindowCode);
        Assert.Contains("ModelList.ScrollIntoView(selected);", DownloadWindowCode);
        Assert.Contains("ModelList.Focus();", DownloadWindowCode);
        Assert.Contains("container.Focus();", DownloadWindowCode);
    }

    [Fact]
    public void MainWindow_AboutPanel_HasHealthCheckButton()
    {
        // Health check is its own card in the About card panel, separate from the app info card.
        var card = RequireMainWindowElement("HealthCheckCard");
        Assert.Equal("Border", card.Name.LocalName);
        Assert.Equal("ResponsiveCardPanel", card.Parent?.Name.LocalName);
        Assert.Contains(card.Descendants(), e => (string?)e.Attribute(Xaml + "Name") == "HealthCheckButton");
        Assert.Contains(card.Descendants(), e => (string?)e.Attribute(Xaml + "Name") == "HealthCheckStatusText");

        var button = RequireMainWindowElement("HealthCheckButton");
        Assert.Equal("Health check", (string?)button.Attribute("Content"));
        Assert.Equal("HealthCheck_Click", (string?)button.Attribute("Click"));
        Assert.NotNull(RequireMainWindowElement("HealthCheckStatusText"));
        var mainWindowXaml = File.ReadAllText(Path.Combine(RepoRoot, "MainWindow.xaml"));
        Assert.Contains("HEALTH CHECK", mainWindowXaml);

        var handlerStart = MainWindowCode.IndexOf("private async void HealthCheck_Click", StringComparison.Ordinal);
        Assert.True(handlerStart >= 0, "HealthCheck_Click was not found.");
        var handler = MainWindowCode[handlerStart..];
        Assert.Contains("_healthService.CheckAllAsync(progress)", handler);
        Assert.Contains("HealthCheckStatusText.Text = report.Summary;", handler);
        Assert.Contains("[health] ", handler);
        Assert.Contains("HealthCheckButton.IsEnabled = false;", handler);
    }

    [Fact]
    public void MainWindow_EngineInstall_ShowsStop_AndCancelsAndCleansUp()
    {
        var setButtonStart = MainWindowCode.IndexOf("private void SetInstallButton", StringComparison.Ordinal);
        Assert.True(setButtonStart >= 0);
        var setButtonEnd = MainWindowCode.IndexOf("private async void EngineAction_Click", setButtonStart, StringComparison.Ordinal);
        Assert.True(setButtonEnd > setButtonStart);
        var setButton = MainWindowCode[setButtonStart..setButtonEnd];
        Assert.Contains("button.Content = _engineInstallStopping ? \"Stopping...\" : \"Stop\";", setButton);
        Assert.Contains("button.IsEnabled = !_engineInstallStopping;", setButton);

        var actionStart = setButtonEnd;
        var actionEnd = MainWindowCode.IndexOf("private async Task InstallEngineAsync", actionStart, StringComparison.Ordinal);
        Assert.True(actionEnd > actionStart);
        var action = MainWindowCode[actionStart..actionEnd];
        Assert.Contains("_engineInstallCts?.Cancel();", action);
        Assert.Contains("_busyEngine == engine && !_busyEngineUninstalling", action);

        var installStart = actionEnd;
        var installEnd = MainWindowCode.IndexOf("private async Task UninstallEngineAsync", installStart, StringComparison.Ordinal);
        Assert.True(installEnd > installStart);
        var install = MainWindowCode[installStart..installEnd];
        Assert.Contains("new CancellationTokenSource()", install);
        Assert.Contains("InstallAsync(engine, root, progress, cts.Token)", install);
        Assert.Contains("catch (OperationCanceledException)", install);
        Assert.Contains("installation stopped", install);
        Assert.Contains("Unfinished files were removed.", install);
        Assert.Contains("UpdateEngineAvailabilityUi();", install);

        // Broken leftovers are cleaned before a fresh engine download.
        var serviceCode = File.ReadAllText(Path.Combine(RepoRoot, "Services", "EngineInstallService.cs"));
        Assert.Contains("CleanupBrokenEngineFiles(engine, root);", serviceCode);
        Assert.Contains("internal static void CleanupBrokenEngineFiles", serviceCode);
        Assert.Contains("DeleteDirectoryTree(target);", serviceCode);
    }

    [Fact]
    public void MainWindow_RefreshModels_SkipsUnusableModelFiles()
    {
        Assert.Contains("ModelCatalog.IsUsableModelFile(descriptor.Kind, file)", MainWindowCode);
    }

    [Fact]
    public void MainWindow_StartButton_DisabledWithoutModel_NoPopup()
    {
        var startStart = MainWindowCode.IndexOf("private async Task StartServerAsync", StringComparison.Ordinal);
        Assert.True(startStart >= 0, "StartServerAsync was not found.");
        var startEnd = MainWindowCode.IndexOf("private async Task StopServerAsync", startStart, StringComparison.Ordinal);
        Assert.True(startEnd > startStart);
        var startBody = MainWindowCode[startStart..startEnd];

        Assert.DoesNotContain("Pick a model first", startBody);
        Assert.DoesNotContain("\"No model selected\",", startBody);
        Assert.DoesNotContain("MessageBoxImage.Information", startBody);

        var updateStart = MainWindowCode.IndexOf("private void UpdateServerUi", StringComparison.Ordinal);
        Assert.True(updateStart >= 0, "UpdateServerUi was not found.");
        var updateEnd = MainWindowCode.IndexOf("private bool CanStartLocalServer", updateStart, StringComparison.Ordinal);
        Assert.True(updateEnd > updateStart, "CanStartLocalServer was not found after UpdateServerUi.");
        var updateBody = MainWindowCode[updateStart..updateEnd];
        var helperBody = MainWindowCode[updateEnd..];

        Assert.Contains("ToggleBtn.IsEnabled = canStart;", updateBody);
        Assert.Contains("CanStartLocalServer()", updateBody);
        Assert.Contains("HasEngineInstalled", helperBody);
        Assert.Contains("ModelCombo.SelectedItem is ModelItem", helperBody);
        Assert.Contains("ToggleBtn.IsEnabled = !missing && CanStartLocalServer();", MainWindowCode);
        Assert.DoesNotContain("EngineKind.Ollama", helperBody);
    }

    [Fact]
    public void App_Source_HasNoOllamaEngineReferences()
    {
        var sources = Directory.EnumerateFiles(RepoRoot, "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(RepoRoot, "*.xaml", SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                           !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                           !path.Contains($"{Path.DirectorySeparatorChar}LocalAiServer.Tests{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase));
        foreach (var path in sources)
        {
            var text = File.ReadAllText(path);
            Assert.DoesNotContain("Ollama", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("11434", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DownloadWindow_DoesNotStartDownloadOnEnter()
    {
        var download = RequireDownloadElement("DownloadButton");
        Assert.Null(download.Attribute("IsDefault"));
    }

    private static XElement RequireMainWindowElement(string name)
    {
        var element = MainWindowXaml.Descendants()
            .FirstOrDefault(candidate => (string?)candidate.Attribute(Xaml + "Name") == name);
        Assert.True(element is not null, $"MainWindow.xaml must define an element named {name}.");
        return element!;
    }

    private static XElement RequireDownloadElement(string name)
    {
        var element = DownloadWindowXaml.Descendants()
            .FirstOrDefault(candidate => (string?)candidate.Attribute(Xaml + "Name") == name);
        Assert.True(element is not null, $"ModelDownloadWindow.xaml must define an element named {name}.");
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
