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
    public void MainWindow_AboutPanel_HasMaintenanceUpdateCheck()
    {
        // Maintenance is its own card in the About card panel, separate from the app info card.
        var card = RequireMainWindowElement("MaintenanceCard");
        Assert.Equal("Border", card.Name.LocalName);
        Assert.Equal("ResponsiveCardPanel", card.Parent?.Name.LocalName);
        Assert.Contains(card.Descendants(), e => (string?)e.Attribute(Xaml + "Name") == "CheckUpdatesButton");
        Assert.Contains(card.Descendants(), e => (string?)e.Attribute(Xaml + "Name") == "AutoCheckUpdatesCheck");

        var button = RequireMainWindowElement("CheckUpdatesButton");
        Assert.Equal("Check for updates", (string?)button.Attribute("Content"));
        Assert.Equal("CheckUpdates_Click", (string?)button.Attribute("Click"));
        Assert.NotNull(RequireMainWindowElement("CheckUpdatesButton"));
        var check = RequireMainWindowElement("AutoCheckUpdatesCheck");
        Assert.Equal("BehaviorCheck_Changed", (string?)check.Attribute("Checked"));
        var mainWindowXaml = File.ReadAllText(Path.Combine(RepoRoot, "MainWindow.xaml"));
        Assert.Contains("MAINTENANCE", mainWindowXaml);
        Assert.Contains("Auto update on start-up", mainWindowXaml);
        Assert.DoesNotContain("Auto check on start up", mainWindowXaml);

        // The bottom status description was removed from the Maintenance card.
        Assert.DoesNotContain("CheckUpdatesStatusText", mainWindowXaml);
        Assert.DoesNotContain("CheckUpdatesStatusText", MainWindowCode);

        var handlerStart = MainWindowCode.IndexOf("private async void CheckUpdates_Click", StringComparison.Ordinal);
        Assert.True(handlerStart >= 0, "CheckUpdates_Click was not found.");
        var handlerEnd = MainWindowCode.IndexOf("private async Task ApplyEngineUpdatesAsync", handlerStart, StringComparison.Ordinal);
        Assert.True(handlerEnd > handlerStart, "ApplyEngineUpdatesAsync was not found after CheckUpdates_Click.");
        var handler = MainWindowCode[handlerStart..handlerEnd];
        Assert.Contains("CheckForUpdatesAsync(autoUpdate: false)", handler);
        Assert.Contains("_engineUpdateService.CheckInstalledAsync(", handler);
        Assert.Contains("_healthService.CheckAndRepairAsync(", handler);
        Assert.Contains("ConfirmDialog.Ask(", handler);
        Assert.Contains("\"Update available\"", handler);
        Assert.Contains("ApplyEngineUpdatesAsync(updates)", handler);
        Assert.Contains("CheckUpdatesButton.IsEnabled = false;", handler);

        // Auto update runs the same check at startup and installs without prompting.
        Assert.Contains("CheckForUpdatesAsync(autoUpdate: true)", MainWindowCode);
        Assert.Contains("AutoCheckUpdatesOnStartup", MainWindowCode);

        var applyStart = MainWindowCode.IndexOf("private async Task ApplyEngineUpdatesAsync", StringComparison.Ordinal);
        Assert.True(applyStart >= 0);
        var applyEnd = MainWindowCode.IndexOf("private static string? FindInstalledExecutable", applyStart, StringComparison.Ordinal);
        Assert.True(applyEnd > applyStart);
        var apply = MainWindowCode[applyStart..applyEnd];
        Assert.Contains("_engineInstaller.UpdateAsync(", apply);
        Assert.Contains("StopServerAsync();", apply);
    }

    [Fact]
    public void MainWindow_SubMenuCardPanels_MatchStatusCardDimensions()
    {
        // Card size/padding live in one shared layout theme (App.xaml) used by Status,
        // Settings, AI and About; the panels no longer carry per-page dimensions.
        var app = XDocument.Load(Path.Combine(RepoRoot, "App.xaml"));
        var style = app.Descendants().Single(e =>
            e.Name.LocalName == "Style" && (string?)e.Attribute(Xaml + "Key") == "CardPanelLayout");
        var setters = style.Elements().Where(e => e.Name.LocalName == "Setter")
            .ToDictionary(e => (string?)e.Attribute("Property") ?? "", e => (string?)e.Attribute("Value") ?? "");
        Assert.Contains("CardColumnMinWidth", setters["MinColumnWidth"]);
        Assert.Contains("CardColumnMaxWidth", setters["MaxColumnWidth"]);
        Assert.Contains("CardColumnGap", setters["ColumnGap"]);

        var statusDoc = XDocument.Load(Path.Combine(RepoRoot, "StatusView.xaml"));
        var statusPanel = statusDoc.Descendants().Single(e => (string?)e.Attribute(Xaml + "Name") == "StatusCardsPanel");
        Assert.Equal("{StaticResource CardPanelLayout}", (string?)statusPanel.Attribute("Style"));

        var mainDoc = XDocument.Load(Path.Combine(RepoRoot, "MainWindow.xaml"));
        var panels = mainDoc.Descendants().Where(e => e.Name.LocalName == "ResponsiveCardPanel").ToList();
        Assert.Equal(3, panels.Count);
        Assert.All(panels, panel =>
        {
            Assert.Equal("{StaticResource CardPanelLayout}", (string?)panel.Attribute("Style"));
            Assert.Null(panel.Attribute("MinColumnWidth"));
            Assert.Null(panel.Attribute("MaxColumnWidth"));
        });

        // Every top-level card in the submenu pages uses the shared AppCard style.
        var cards = panels.SelectMany(p => p.Elements().Where(e => e.Name.LocalName == "Border")).ToList();
        Assert.NotEmpty(cards);
        Assert.All(cards, card => Assert.Equal("{StaticResource AppCard}", (string?)card.Attribute("Style")));
        var statusCards = statusPanel.Elements().Where(e => e.Name.LocalName == "Border").ToList();
        Assert.NotEmpty(statusCards);
        Assert.All(statusCards, card => Assert.Equal("{StaticResource AppCard}", (string?)card.Attribute("Style")));
    }

    [Fact]
    public void MainWindow_CardDescriptions_AreRemoved()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot, "MainWindow.xaml"));
        var code = MainWindowCode;
        Assert.DoesNotContain("Install an engine into the AI engine folder", xaml);
        Assert.DoesNotContain("int8 = default; nvfp4 = smaller KV cache", xaml);
        Assert.DoesNotContain("Full-context KV", code);
        Assert.DoesNotContain("KV is elastic: it grows only with the conversation", code);
    }

    [Fact]
    public void MainWindow_Settings_HasDirectoryCardAfterGeneral()
    {
        var doc = XDocument.Load(Path.Combine(RepoRoot, "MainWindow.xaml"));
        var settingsScroll = doc.Descendants().Single(e => (string?)e.Attribute(Xaml + "Name") == "SettingsScroll");
        var cards = settingsScroll.Descendants()
            .Where(e => e.Name.LocalName == "Border" && e.Parent?.Name.LocalName == "ResponsiveCardPanel")
            .ToList();
        var general = cards.Single(card => card.Descendants().Any(e => e.Name.LocalName == "TextBlock" && (string?)e.Attribute("Text") == "GENERAL"));
        var directory = cards.Single(card => card.Descendants().Any(e => e.Name.LocalName == "TextBlock" && (string?)e.Attribute("Text") == "DIRECTORY"));
        var network = cards.Single(card => card.Descendants().Any(e => e.Name.LocalName == "TextBlock" && (string?)e.Attribute("Text") == "NETWORK CHAT"));
        // Order is an attached property (local:ResponsiveCardPanel.Order); read by local name.
        static string? Order(XElement border) => border.Attributes()
            .FirstOrDefault(a => a.Name.LocalName.Equals("Order", StringComparison.OrdinalIgnoreCase) ||
                                 a.Name.LocalName.EndsWith(".Order", StringComparison.OrdinalIgnoreCase))?.Value;
        Assert.Equal("1", Order(general));
        Assert.Equal("2", Order(directory));
        Assert.Equal("3", Order(network));

        // Folder controls live in DIRECTORY, not GENERAL.
        foreach (var name in new[] { "EnginesFolderBox", "ModelsFolderBox", "ResourcesFolderBox", "TrainingFolderBox", "TrainingOpenBtn", "TrainingClearBtn", "TrainingStatusText" })
        {
            Assert.Contains(directory.Descendants(), e => (string?)e.Attribute(Xaml + "Name") == name);
            Assert.DoesNotContain(general.Descendants(), e => (string?)e.Attribute(Xaml + "Name") == name);
        }
        Assert.Contains(general.Descendants(), e => (string?)e.Attribute(Xaml + "Name") == "BypassConfirmationsCheck");
        Assert.Contains(general.Descendants(), e => (string?)e.Attribute(Xaml + "Name") == "SystemPromptBox");
    }

    [Fact]
    public void MainWindow_SubMenuCardPanels_WrapAboutCardsAtDefaultWindowWidth()
    {
        // Default window client width ~1104 minus the 322px menu and panel margins leaves
        // ~736 DIP: two 420-wide cards do not fit, so each card gets its own row.
        var app = XDocument.Load(Path.Combine(RepoRoot, "App.xaml"));
        double Token(string key) => double.Parse(
            app.Descendants().Single(e => (string?)e.Attribute(Xaml + "Key") == key).Value,
            System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(1, ResponsiveCardPanel.ColumnsThatFit(736, Token("CardColumnMaxWidth"), Token("CardColumnGap"), 4));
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
        Assert.Contains("ModelCatalog.FindCatalogModel(descriptor.Kind, file)", MainWindowCode);
        Assert.Contains("ModelCatalog.FitsMemory(catalogModel, hardware.RamGb, hardware.VramGb)", MainWindowCode);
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

    [Fact]
    public void ComboBoxTemplate_ReservesArrowSpace_AndEllipsizesLongSelectedValue()
    {
        var app = XDocument.Load(Path.Combine(RepoRoot, "App.xaml"));
        var comboStyle = app.Descendants()
            .Single(e => e.Name.LocalName == "Style" &&
                         (string?)e.Attribute("TargetType") == "ComboBox");
        var contentClip = comboStyle.Descendants()
            .Single(e => (string?)e.Attribute(Xaml + "Name") == "ContentClip");
        Assert.Equal("0,0,24,0", (string?)contentClip.Attribute("Padding"));
        Assert.Equal("True", (string?)contentClip.Attribute("ClipToBounds"));
        var contentSite = comboStyle.Descendants()
            .Single(e => (string?)e.Attribute(Xaml + "Name") == "ContentSite");
        Assert.Equal("Stretch", (string?)contentSite.Attribute("HorizontalAlignment"));

        var itemTemplate = comboStyle.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "Setter" && (string?)e.Attribute("Property") == "ItemTemplate");
        Assert.NotNull(itemTemplate);
        var trimming = itemTemplate!.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "TextBlock" && e.Attribute("TextTrimming") is not null);
        Assert.NotNull(trimming);
        Assert.Equal("CharacterEllipsis", (string?)trimming!.Attribute("TextTrimming"));

        var modelCombo = RequireMainWindowElement("ModelCombo");
        var modelTrimming = modelCombo.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "TextBlock" && e.Attribute("TextTrimming") is not null);
        Assert.NotNull(modelTrimming);
        Assert.Equal("CharacterEllipsis", (string?)modelTrimming!.Attribute("TextTrimming"));
    }

    [Fact]
    public void MainWindow_ContextAndMaxTokensSettings_AreRemoved_AndAutoBudgetFollowsModel()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot, "MainWindow.xaml"));
        Assert.DoesNotContain("ContextCombo", xaml);
        Assert.DoesNotContain("MaxTokensCombo", xaml);
        Assert.DoesNotContain("Max context", xaml);
        Assert.DoesNotContain("Max tokens", xaml);
        Assert.DoesNotContain("AutoContextBtn", xaml);
        Assert.DoesNotContain("KvFormatPanel", xaml);
        Assert.DoesNotContain("KvFormatCombo", xaml);
        Assert.DoesNotContain("ContextCombo", MainWindowCode);
        Assert.DoesNotContain("MaxTokensCombo", MainWindowCode);
        Assert.DoesNotContain("KvFormatCombo", MainWindowCode);
        Assert.DoesNotContain("AutoContext_Click", MainWindowCode);
        Assert.DoesNotContain("AutoContextBtn", MainWindowCode);

        // Budget is recalculated from current free VRAM/RAM when the model changes and at Start.
        Assert.Contains("EngineLaunchTuning.ComputeAutoBudget(hardware, availability, catalogModel)", MainWindowCode);
        Assert.Contains("PcHardware.DetectAvailability()", MainWindowCode);
        Assert.Contains("AutoTuneLocalLaunch(settings, item.Path);", MainWindowCode);
        Assert.Contains("AutoTuneLocalLaunch(settings, model.Path, clampContextOnly);", MainWindowCode);
    }

    [Fact]
    public void MainWindow_AutoRetriesLowerContext_WhenDenseModelRejectsContext()
    {
        Assert.Contains("EngineLaunchTuning.TryParseContextFitError(line, out var fitError)", MainWindowCode);
        Assert.Contains("TryAutoRetryLowerContext()", MainWindowCode);
        Assert.Contains("EngineLaunchTuning.SuggestLowerContext(error)", MainWindowCode);
        Assert.Contains("_clampContextOnNextStart = true;", MainWindowCode);
        Assert.Contains("AutoTuneLocalLaunch(settings, model.Path, clampContextOnly);", MainWindowCode);
        Assert.Contains("ModelCatalog.FindCatalogModel(settings.EngineKindValue, modelPath)", MainWindowCode);

        var serverCode = File.ReadAllText(Path.Combine(RepoRoot, "Services", "EngineServerManager.cs"));
        Assert.Contains("EngineLaunchTuning.TryParseContextFitError(normalized, out var fitError)", serverCode);
        Assert.Contains("_startupContextError", serverCode);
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
