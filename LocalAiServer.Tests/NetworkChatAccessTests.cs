using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Network chat always has read-only PC tools, but file listing/search/reading is
/// restricted to the configured Models, Engines, Resources and Training roots
/// (including subfolders). Outside paths, sibling-prefix paths, traversal and
/// environment-variable expansions outside the roots are refused.
/// </summary>
public sealed class NetworkChatAccessTests
{
    private static string ArgPath(string path) =>
        JsonSerializer.Serialize(new { path });

    private static ChatController CreateController(SettingsService settingsService)
    {
        var server = new EngineServerManager();
        return new ChatController(
            settingsService,
            server,
            new ResourceStore(),
            () => "test-model",
            () => null,
            _ => { });
    }

    [Fact]
    public void PcTools_RestrictedFileTools_AllowRootsAndSubfolders_RejectOutside()
    {
        using var temp = new TestDirectory();
        var models = Path.Combine(temp.Path, "Models");
        var resources = Path.Combine(temp.Path, "Resources");
        var training = Path.Combine(temp.Path, "Training");
        var engines = Path.Combine(temp.Path, "Engines");
        var modelsSibling = Path.Combine(temp.Path, "Models2");
        var outside = Path.Combine(temp.Path, "Outside");
        foreach (var dir in new[] { models, resources, training, engines, modelsSibling, outside })
            Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(models, "nested", "deeper"));
        File.WriteAllText(Path.Combine(models, "root.txt"), "root content");
        File.WriteAllText(Path.Combine(models, "nested", "deeper", "inside.txt"), "nested content");
        File.WriteAllText(Path.Combine(resources, "manual.txt"), "resource content");
        File.WriteAllText(Path.Combine(training, "skill.txt"), "training content");
        File.WriteAllText(Path.Combine(engines, "engine.txt"), "engine content");
        File.WriteAllText(Path.Combine(modelsSibling, "sibling.txt"), "sibling secret");
        File.WriteAllText(Path.Combine(outside, "outside.txt"), "outside secret");

        var roots = new[] { models, resources, training, engines };

        // Roots and subfolders are allowed.
        foreach (var root in roots)
        {
            var listing = PcTools.ListDirectory(root, roots);
            Assert.DoesNotContain("Error:", listing);
        }
        Assert.Contains("inside.txt",
            PcTools.ListDirectory(Path.Combine(models, "nested", "deeper"), roots));
        Assert.Contains("nested content",
            PcTools.ReadTextFile(Path.Combine(models, "nested", "deeper", "inside.txt"), roots));
        var found = PcTools.FindFiles(models, "inside.txt", roots);
        Assert.Contains("inside.txt", found);
        Assert.DoesNotContain("outside.txt", found);
        Assert.DoesNotContain("sibling.txt", found);

        // Outside and prefix-sibling paths are refused for every file tool.
        Assert.Contains("access denied",
            PcTools.ListDirectory(outside, roots), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("access denied",
            PcTools.ListDirectory(modelsSibling, roots), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("access denied",
            PcTools.ReadTextFile(Path.Combine(outside, "outside.txt"), roots), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("access denied",
            PcTools.ReadTextFile(Path.Combine(modelsSibling, "sibling.txt"), roots), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("access denied",
            PcTools.FindFiles(outside, "*.txt", roots), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("access denied",
            PcTools.FindFiles(modelsSibling, "*.txt", roots), StringComparison.OrdinalIgnoreCase);

        // ".." traversal is normalized before the containment check and refused.
        Assert.Contains("access denied",
            PcTools.ReadTextFile(Path.Combine(models, "..", "Outside", "outside.txt"), roots),
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("access denied",
            PcTools.ListDirectory(Path.Combine(models, "..", "Models2"), roots),
            StringComparison.OrdinalIgnoreCase);

        // Environment-variable expansion resolving outside the roots is refused.
        Assert.Contains("access denied",
            PcTools.ReadTextFile("%TEMP%\\LocalAiServer.Tests\\not-allowed.txt", roots),
            StringComparison.OrdinalIgnoreCase);

        // Empty paths are refused instead of falling back to the user profile.
        Assert.Contains("path is required",
            PcTools.ListDirectory("", roots), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path is required",
            PcTools.ReadTextFile("", roots), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BrowserExecutor_AlwaysAllowsReadOnlyPcAccess_AndRestrictsFilesToSettingsFolders()
    {
        using var temp = new TestDirectory();
        var models = Path.Combine(temp.Path, "Models");
        var outside = Path.Combine(temp.Path, "Outside");
        Directory.CreateDirectory(models);
        Directory.CreateDirectory(Path.Combine(models, "sub"));
        Directory.CreateDirectory(outside);
        var insideFile = Path.Combine(models, "sub", "notes.txt");
        var outsideFile = Path.Combine(outside, "secret.txt");
        File.WriteAllText(insideFile, "inside secret 123");
        File.WriteAllText(outsideFile, "outside secret 999");

        var settingsService = new SettingsService();
        settingsService.Settings.ModelsFolder = models;
        settingsService.Settings.ResourcesFolder = Path.Combine(temp.Path, "Resources");
        settingsService.Settings.TrainingFolder = Path.Combine(temp.Path, "Training");
        settingsService.Settings.EnginesFolder = Path.Combine(temp.Path, "Engines");
        // Legacy flag is ignored: network chat is always read-only PC accessible.
        settingsService.Settings.AllowBrowserPcRead = false;

        var controller = CreateController(settingsService);

        var insideResult = await controller.ExecuteBrowserReadToolAsync(
            new ToolCall("1", "read_text_file", ArgPath(insideFile)), CancellationToken.None);
        Assert.Contains("inside secret 123", insideResult.Text);

        var insideList = await controller.ExecuteBrowserReadToolAsync(
            new ToolCall("2", "list_directory", ArgPath(models)), CancellationToken.None);
        Assert.Contains("sub", insideList.Text);

        var outsideRead = await controller.ExecuteBrowserReadToolAsync(
            new ToolCall("3", "read_text_file", ArgPath(outsideFile)), CancellationToken.None);
        Assert.Contains("access denied", outsideRead.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("outside secret 999", outsideRead.Text);

        var outsideList = await controller.ExecuteBrowserReadToolAsync(
            new ToolCall("4", "list_directory", ArgPath(outside)), CancellationToken.None);
        Assert.Contains("access denied", outsideList.Text, StringComparison.OrdinalIgnoreCase);

        var outsideFind = await controller.ExecuteBrowserReadToolAsync(
            new ToolCall("5", "find_files",
                JsonSerializer.Serialize(new { folder = outside, pattern = "*.txt" })),
            CancellationToken.None);
        Assert.Contains("access denied", outsideFind.Text, StringComparison.OrdinalIgnoreCase);

        // Mutating tools remain refused regardless.
        var writeResult = await controller.ExecuteBrowserReadToolAsync(
            new ToolCall("6", "write_text_file",
                JsonSerializer.Serialize(new { path = Path.Combine(models, "new.txt"), content = "x" })),
            CancellationToken.None);
        Assert.Contains("not available in network chat", writeResult.Text, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(models, "new.txt")));
    }

    [Fact]
    public void NetworkChatReadableFolders_UsesAllConfiguredFolderSettings()
    {
        var settings = new AppSettings
        {
            ModelsFolder = @"C:\Data\Models",
            EnginesFolder = @"C:\Data\Engines",
            ResourcesFolder = @"C:\Data\Resources",
            TrainingFolder = @"C:\Data\Training"
        };

        var folders = ChatController.NetworkChatReadableFolders(settings);

        Assert.Contains(@"C:\Data\Models", folders);
        Assert.Contains(@"C:\Data\Engines", folders);
        Assert.Contains(@"C:\Data\Resources", folders);
        Assert.Contains(@"C:\Data\Training", folders);
    }
}
