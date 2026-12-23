using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Slice 1: the Training folder is a separate runtime folder setting with a default
/// next to the exe, a capitalised Skills/Reflections layout created on demand, and it
/// is never indexed by ResourceStore even when it sits under Resources.
/// </summary>
public sealed class TrainingFolderTests
{
    [Fact]
    public void AppSettings_DefaultTrainingFolder_IsTraining()
    {
        Assert.Equal("Training", new AppSettings().TrainingFolder);
    }

    [Fact]
    public void TrainingFolder_ResolvesAndStoresLikeOtherRuntimeFolders()
    {
        var resolved = SettingsService.ResolveRuntimePath("Training");

        Assert.Equal(Path.GetFullPath(Path.Combine(SettingsService.SettingsDirectory, "Training")), resolved);
        Assert.Equal("Training", SettingsService.ToStoredPath(resolved));
        Assert.Equal("Training", SettingsService.DisplayPath("Training"));
    }

    [Fact]
    public void NormalizeTrainingFolder_DefaultsBlankAndKeepsCustomPaths()
    {
        var settings = new AppSettings { TrainingFolder = "" };

        Assert.True(SettingsService.NormalizeTrainingFolder(settings));
        Assert.Equal(SettingsService.ResolveRuntimePath("Training"), settings.TrainingFolder);

        // Stored default form is already normalized.
        Assert.False(SettingsService.NormalizeTrainingFolder(new AppSettings()));

        using var dir = new TestDirectory();
        var custom = Path.Combine(dir.Path, "MyTraining");
        settings.TrainingFolder = custom;

        Assert.False(SettingsService.NormalizeTrainingFolder(settings));
        Assert.Equal(Path.GetFullPath(custom), settings.TrainingFolder);
    }

    [Fact]
    public void EnsureTrainingFolder_CreatesMissingFolderWithLayout()
    {
        using var dir = new TestDirectory();
        var folder = Path.Combine(dir.Path, "Training");
        Assert.False(Directory.Exists(folder));

        var created = SettingsService.EnsureTrainingFolder(folder);

        Assert.True(Directory.Exists(folder));
        var names = Directory.EnumerateDirectories(created).Select(Path.GetFileName).ToList();
        Assert.Contains("Skills", names);
        Assert.Contains("Reflections", names);
        Assert.DoesNotContain("skills", names);
        Assert.DoesNotContain("reflections", names);
    }

    [Fact]
    public void EnsureTrainingFolder_MigratesLegacyLowercaseFolders()
    {
        using var dir = new TestDirectory();
        var folder = Path.Combine(dir.Path, "Training");
        Directory.CreateDirectory(Path.Combine(folder, "skills"));
        Directory.CreateDirectory(Path.Combine(folder, "reflections"));
        File.WriteAllText(Path.Combine(folder, "skills", "keep.json"), "{}");

        var created = SettingsService.EnsureTrainingFolder(folder);

        var names = Directory.EnumerateDirectories(created).Select(Path.GetFileName).ToList();
        Assert.Contains("Skills", names);
        Assert.Contains("Reflections", names);
        Assert.DoesNotContain("skills", names);
        Assert.DoesNotContain("reflections", names);
        Assert.True(File.Exists(Path.Combine(created, "Skills", "keep.json")));
    }

    [Fact]
    public void TrainingStore_UsesCapitalisedFolderNames()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(Path.Combine(dir.Path, "Training"));

        Assert.Equal("Skills", Path.GetFileName(store.SkillsPath));
        Assert.Equal("Reflections", Path.GetFileName(store.ReflectionsPath));
        Assert.True(Directory.Exists(store.SkillsPath));
        Assert.True(Directory.Exists(store.ReflectionsPath));
    }

    [Fact]
    public async Task ResourceStore_DoesNotIndexTrainingFolderUnderResources()
    {
        using var dir = new TestDirectory();
        var skills = Path.Combine(dir.Path, "Training", "Skills");
        var reflections = Path.Combine(dir.Path, "Training", "Reflections");
        Directory.CreateDirectory(skills);
        Directory.CreateDirectory(reflections);
        File.WriteAllText(Path.Combine(skills, "skill.md"), "skill text");
        File.WriteAllText(Path.Combine(reflections, "draft.md"), "draft text");
        File.WriteAllText(Path.Combine(dir.Path, "manual.txt"), "manual text");

        var store = new ResourceStore();
        await store.ReloadAsync(dir.Path);

        var document = Assert.Single(store.Documents);
        Assert.Equal("manual.txt", document.RelativePath);
    }
}