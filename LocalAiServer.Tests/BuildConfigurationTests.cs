using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Regression tests for the CleanConfigurationOutput MSBuild target in
/// LocalAiServer.csproj: Clean must delete build output file by file while
/// preserving the user's settings, models, resources and logs in every
/// configuration. The tests only parse the project file as XML — they never
/// invoke Clean and so cannot delete anything on disk.
/// </summary>
public sealed class BuildConfigurationTests
{
    /// <summary>The project file, loaded once and shared by every test.</summary>
    private static readonly XDocument Project = LoadProject();

    /// <summary>bin\$(Configuration) as it appears in the csproj, lowercased for comparison.</summary>
    private const string CleanRoot = "$(msbuildprojectdirectory)\\bin\\$(configuration)";

    /// <summary>The three output layouts the app can run from.</summary>
    private static readonly string[] Layouts =
    {
        CleanRoot,
        CleanRoot + "\\$(targetframework)",
        CleanRoot + "\\_build",
    };

    /// <summary>All AiModels/Resources contents that Clean must exclude from deletion.</summary>
    private static readonly string[] RuntimeFolderEntries =
        (from layout in Layouts
         from folder in new[] { "aimodels", "resources" }
         select layout + "\\" + folder + "\\**\\*").ToArray();

    /// <summary>All named settings/log files that Clean must exclude from deletion.</summary>
    private static readonly string[] RuntimeDataEntries =
        (from layout in Layouts
         from file in new[]
         {
             "localaiserver.json",
             "localaiserver.json.tmp",
             "localaiserver.json.bak",
             "localaiserver.log",
             "startup-error.log",
         }
         select layout + "\\" + file).ToArray();

    [Fact]
    public void Clean_HooksMsbuildCleanInEveryConfiguration()
    {
        var target = RequireTarget();

        Assert.Equal("Clean", (string?)target.Attribute("AfterTargets"));
        Assert.Null((string?)target.Attribute("Condition"));

        // One preservation rule for every configuration: nothing in the target
        // may branch on $(Configuration) (the old Release/Debug split).
        var conditions = target.Descendants()
            .Where(element => element.Attribute("Condition") is not null)
            .Select(element => (string)element.Attribute("Condition")!)
            .ToList();

        Assert.All(conditions, condition =>
            Assert.False(
                condition.Contains("Configuration", StringComparison.OrdinalIgnoreCase),
                $"CleanConfigurationOutput must treat every configuration the same, but found: {condition}"));

        // The RemoveDir path for the TFM subfolder would collapse onto
        // bin\$(Configuration) itself if TargetFramework were ever empty.
        var targetFramework = Project.Root!
            .Elements("PropertyGroup")
            .Elements("TargetFramework")
            .FirstOrDefault();
        Assert.False(
            string.IsNullOrWhiteSpace((string?)targetFramework),
            "TargetFramework must stay defined so RemoveDir paths stay inside bin\\$(Configuration).");
    }

    [Fact]
    public void Clean_NeverRemovesTheConfigurationDirectoryItself()
    {
        // No RemoveDir anywhere in the project may target bin\$(Configuration).
        foreach (var removeDir in Project.Root!.Descendants("RemoveDir"))
        {
            foreach (var directory in Entries(removeDir.Attribute("Directories")))
            {
                Assert.True(
                    directory != CleanRoot,
                    $"Clean must never RemoveDir bin\\$(Configuration) itself, found: {directory}");
            }
        }

        // Within the target, RemoveDir may only address subfolders of
        // bin\$(Configuration), and each one only when an emptiness check
        // proves nothing is left inside it.
        var removeDirs = RequireTarget().Elements("RemoveDir").ToList();
        Assert.NotEmpty(removeDirs);

        foreach (var removeDir in removeDirs)
        {
            var condition = (string?)removeDir.Attribute("Condition");
            Assert.False(
                string.IsNullOrWhiteSpace(condition),
                "Every RemoveDir must be conditioned, so folders are removed only when empty.");
            var compact = condition!.Replace(" ", string.Empty);
            Assert.Contains("==''", compact);
            Assert.Contains("@(_", compact);

            foreach (var directory in Entries(removeDir.Attribute("Directories")))
            {
                Assert.True(
                    directory.StartsWith(CleanRoot + "\\", StringComparison.Ordinal),
                    $"RemoveDir may only target subfolders of bin\\$(Configuration), found: {directory}");
            }
        }
    }

    [Fact]
    public void Clean_ExcludesRuntimeFoldersInEveryLayout()
    {
        var include = ItemIncludeEntries(RequireTarget(), "_RuntimeFolderFiles");

        foreach (var expected in RuntimeFolderEntries)
        {
            Assert.True(
                include.Contains(expected),
                $"_RuntimeFolderFiles must exclude {expected} from the Clean delete; actual: {string.Join("; ", include)}");
        }
    }

    [Fact]
    public void Clean_ExcludesNamedUserDataInEveryLayout()
    {
        var include = ItemIncludeEntries(RequireTarget(), "_RuntimeDataFiles");

        foreach (var expected in RuntimeDataEntries)
        {
            Assert.True(
                include.Contains(expected),
                $"_RuntimeDataFiles must preserve {expected}; actual: {string.Join("; ", include)}");
        }
    }

    [Fact]
    public void Clean_DeletesBuildOutputFileByFile()
    {
        var target = RequireTarget();

        var delete = Assert.Single(target.Elements("Delete"));
        Assert.Equal("@(_ConfigurationOutput)", ((string?)delete.Attribute("Files"))?.Trim());

        var sweep = target.Elements("ItemGroup").Elements("_ConfigurationOutput").FirstOrDefault();
        Assert.True(sweep is not null, "_ConfigurationOutput must define what Clean deletes.");

        // The sweep still covers the whole configuration tree, so published
        // build artifacts (e.g. the Release exe) keep being deleted...
        var include = Entries(sweep!.Attribute("Include"));
        Assert.Contains(CleanRoot + "\\**\\*", include);

        // ...while both exclusion lists are wired into it.
        var exclude = Normalize((string?)sweep.Attribute("Exclude") ?? string.Empty);
        Assert.Contains("@(_runtimefolderfiles)", exclude);
        Assert.Contains("@(_runtimedatafiles)", exclude);
    }

    private static XElement RequireTarget()
    {
        var target = Project.Root!
            .Elements("Target")
            .FirstOrDefault(element => (string?)element.Attribute("Name") == "CleanConfigurationOutput");
        Assert.True(target is not null, "LocalAiServer.csproj must keep the CleanConfigurationOutput target.");
        return target!;
    }

    /// <summary>All Include entries of the named item, merged across the target's item groups.</summary>
    private static string[] ItemIncludeEntries(XElement target, string itemName) =>
        target.Elements("ItemGroup")
            .SelectMany(group => group.Elements(itemName))
            .SelectMany(item => Entries(item.Attribute("Include")))
            .ToArray();

    /// <summary>
    /// Splits a semicolon-separated MSBuild attribute value into normalized
    /// entries: $(_CleanRoot) expanded to its declared value, forward slashes
    /// folded, trailing separators dropped, lowercased (MSBuild properties are
    /// case-insensitive).
    /// </summary>
    private static string[] Entries(XAttribute? attribute)
    {
        if (attribute is null || string.IsNullOrWhiteSpace(attribute.Value))
        {
            return Array.Empty<string>();
        }

        return attribute.Value
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Normalize)
            .Where(entry => entry.Length > 0)
            .ToArray();
    }

    private static string Normalize(string raw)
    {
        var value = raw.Trim()
            .Replace("/", "\\")
            .ToLowerInvariant()
            .Replace("$(_cleanroot)", DeclaredCleanRoot());
        while (value.EndsWith("\\", StringComparison.Ordinal))
        {
            value = value[..^1];
        }

        return value;
    }

    /// <summary>The value the csproj assigns to $(_CleanRoot), normalized the same way.</summary>
    private static string DeclaredCleanRoot()
    {
        var property = RequireTarget()
            .Elements("PropertyGroup")
            .Elements("_CleanRoot")
            .FirstOrDefault();
        var raw = (string?)property ?? "$(MSBuildProjectDirectory)\\bin\\$(Configuration)";
        return raw.Trim().Replace("/", "\\").ToLowerInvariant();
    }

    private static XDocument LoadProject() => XDocument.Load(FindProjectPath());

    private static string FindProjectPath()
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

        return Path.Combine(directory.FullName, "LocalAiServer.csproj");
    }
}
