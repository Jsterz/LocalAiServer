using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Contract tests for the CleanConfigurationOutput MSBuild target in
/// LocalAiServer.csproj: Clean must empty bin\$(Configuration) in every
/// configuration — deleting every descendant file and child directory,
/// preserving no runtime data — while guarding the resolved root and leaving
/// the configuration folder itself in place, empty. The tests only parse the
/// project file as XML — they never invoke Clean and so cannot delete
/// anything on disk.
/// </summary>
public sealed class BuildConfigurationTests
{
    /// <summary>The project file, loaded once and shared by every test.</summary>
    private static readonly XDocument Project = LoadProject();

    /// <summary>bin\$(Configuration) as it must appear in the csproj, normalized.</summary>
    private const string ExpectedRoot = "$(msbuildprojectdirectory)\\bin\\$(configuration)";

    [Fact]
    public void Clean_HooksMsbuildCleanInEveryConfiguration()
    {
        var target = RequireTarget();

        Assert.Equal("Clean", (string?)target.Attribute("AfterTargets"));
        Assert.Null((string?)target.Attribute("Condition"));

        // No condition may branch on a specific configuration (the old
        // Release/Debug split); guards may only validate the path.
        var conditions = target.Descendants()
            .Where(element => element.Attribute("Condition") is not null)
            .Select(element => (string)element.Attribute("Condition")!)
            .ToList();

        Assert.All(conditions, condition =>
        {
            Assert.False(
                condition.Contains("Release", StringComparison.OrdinalIgnoreCase),
                $"CleanConfigurationOutput must treat every configuration the same, but found: {condition}");
            Assert.False(
                condition.Contains("Debug", StringComparison.OrdinalIgnoreCase),
                $"CleanConfigurationOutput must treat every configuration the same, but found: {condition}");
        });

        // The target resolves its root only to bin\$(Configuration).
        Assert.Equal(ExpectedRoot, DeclaredRoot());
    }

    [Fact]
    public void Clean_GuardsAgainstEmptyOrUnexpectedConfigurationRoot()
    {
        var target = RequireTarget();
        var errors = target.Elements("Error").ToList();
        Assert.NotEmpty(errors);

        Assert.All(errors, error =>
        {
            var condition = (string?)error.Attribute("Condition");
            Assert.False(
                string.IsNullOrWhiteSpace(condition),
                "Every root guard must be conditioned.");
            Assert.False(
                string.IsNullOrWhiteSpace((string?)error.Attribute("Text")),
                "Every root guard must explain the refusal.");
        });

        var conditions = errors
            .Select(error => NormalizeCondition((string)error.Attribute("Condition")!))
            .ToList();

        // Reject an empty Configuration, an empty project directory, and any
        // resolved path that differs from the exact expected root.
        Assert.Contains(conditions, condition => condition.Contains("'$(configuration)'==''"));
        Assert.Contains(conditions, condition => condition.Contains("'$(msbuildprojectdirectory)'==''"));
        Assert.Contains(conditions, condition =>
            condition.Contains("'$(_cleanrootfull)'!='$(_cleanprojectfull)\\bin\\$(configuration)'"));

        var properties = target.Elements("PropertyGroup").Elements().ToList();
        Assert.Contains(properties, property =>
            property.Name.LocalName == "_CleanRootFull" &&
            NormalizeLower((string?)property).Contains("[system.io.path]::getfullpath('$(cleanconfigurationroot)')"));
        Assert.Contains(properties, property =>
            property.Name.LocalName == "_CleanProjectFull" &&
            NormalizeLower((string?)property).Contains("[system.io.path]::getfullpath('$(msbuildprojectdirectory)')"));
    }

    [Fact]
    public void Clean_DeletesEntireConfigurationTreeWithoutExclusions()
    {
        var target = RequireTarget();

        var delete = Assert.Single(target.Elements("Delete"));
        Assert.Equal("@(_CleanFiles)", ((string?)delete.Attribute("Files"))?.Trim());
        Assert.Equal("WarnAndContinue", (string?)delete.Attribute("ContinueOnError"));

        var enumerate = Assert.Single(target.Elements("EnumerateCleanConfigurationEntries"));
        Assert.Equal("$(CleanConfigurationRoot)", (string?)enumerate.Attribute("Root"));
        Assert.Null(enumerate.Attribute("Exclude"));
        var fileOutput = enumerate.Elements("Output").Single(o => (string?)o.Attribute("TaskParameter") == "Files");
        Assert.Equal("_CleanFiles", (string?)fileOutput.Attribute("ItemName"));

        // Only enumerate when the folder exists (it is recreated at the end).
        var taskCondition = NormalizeLower((string?)enumerate.Attribute("Condition"));
        Assert.Contains("exists('$(cleanconfigurationroot)')", taskCondition);

        // The inline enumerator recurses without following reparse points (junctions/symlinks).
        var usingTask = Project.Root!.Elements("UsingTask")
            .Single(element => (string?)element.Attribute("TaskName") == "EnumerateCleanConfigurationEntries");
        var code = NormalizeLower((string?)usingTask.Element("Task")?.Element("Code"));
        Assert.Contains("fileattributes.reparsepoint", code);
        Assert.Contains("directory.enumeratefilesystementries", code);
        Assert.Contains("stack<string>", code); // manual recursion, no AllDirectories API
        Assert.DoesNotContain("searchoption.alldirectories", code);
        Assert.Contains("readonly", code);

        // No exclusion list anywhere: every file under the root is deleted.
        Assert.DoesNotContain(target.DescendantsAndSelf().Attributes(),
            attribute => attribute.Name.LocalName == "Exclude");

        string[] forbiddenTokens = { "aimodels", "resources", "localaiserver.json", "localaiserver.log", "startup-error.log" };
        foreach (var attribute in target.Descendants().Attributes())
        {
            foreach (var token in forbiddenTokens)
            {
                Assert.False(
                    attribute.Value.Contains(token, StringComparison.OrdinalIgnoreCase),
                    $"Clean must not preserve '{token}', found in {attribute.Name}: {attribute.Value}");
            }
        }
    }

    [Fact]
    public void Clean_RecursivelyRemovesAllChildDirectories()
    {
        var target = RequireTarget();

        var removeDir = Assert.Single(target.Elements("RemoveDir"));
        Assert.Equal("@(_CleanDirectories)", ((string?)removeDir.Attribute("Directories"))?.Trim());
        Assert.Equal("WarnAndContinue", (string?)removeDir.Attribute("ContinueOnError"));

        var enumerate = Assert.Single(target.Elements("EnumerateCleanConfigurationEntries"));
        var directoryOutput = enumerate.Elements("Output").Single(o => (string?)o.Attribute("TaskParameter") == "Directories");
        Assert.Equal("_CleanDirectories", (string?)directoryOutput.Attribute("ItemName"));

        var usingTask = Project.Root!.Elements("UsingTask")
            .Single(element => (string?)element.Attribute("TaskName") == "EnumerateCleanConfigurationEntries");
        var code = NormalizeLower((string?)usingTask.Element("Task")?.Element("Code"));
        Assert.Contains("directory.enumeratefilesystementries", code);
        Assert.Contains("fileattributes.reparsepoint", code);
        Assert.Contains("directory", code);
        Assert.Contains("compareto", code); // deepest-first removal order
    }

    [Fact]
    public void Clean_NoTaskRemovesAnUnrelatedPath()
    {
        var target = RequireTarget();

        string[] allowedChildren = { "PropertyGroup", "ItemGroup", "Error", "Delete", "RemoveDir", "MakeDir", "EnumerateCleanConfigurationEntries" };
        Assert.All(target.Elements(), element =>
            Assert.Contains(element.Name.LocalName, allowedChildren));

        foreach (var task in target.Elements().Where(element =>
                     element.Name.LocalName is "Delete" or "RemoveDir" or "MakeDir"))
        {
            foreach (var attributeName in new[] { "Files", "Directories" })
            {
                var attribute = task.Attribute(attributeName);
                if (attribute is null)
                {
                    continue;
                }

                foreach (var raw in attribute.Value
                             .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    foreach (var resolved in ResolvePathReferences(target, raw))
                    {
                        Assert.True(
                            resolved == ExpectedRoot ||
                            resolved.StartsWith(ExpectedRoot + "\\", StringComparison.Ordinal),
                            $"{task.Name} must only touch paths inside bin\\$(Configuration), found: {raw} -> {resolved}");
                    }
                }
            }
        }
    }

    [Fact]
    public void Clean_RetainsOrRecreatesTheConfigurationDirectory()
    {
        var target = RequireTarget();

        var makeDir = Assert.Single(target.Elements("MakeDir"));
        Assert.Equal(ExpectedRoot, NormalizePath((string?)makeDir.Attribute("Directories")));

        // MakeDir must run after RemoveDir so the root exists at the end.
        var children = target.Elements().ToList();
        var removeDir = Assert.Single(target.Elements("RemoveDir"));
        Assert.True(
            children.IndexOf(removeDir) < children.IndexOf(makeDir),
            "MakeDir must recreate the configuration root after RemoveDir.");

        // No RemoveDir anywhere in the project may address the root itself.
        foreach (var rd in Project.Root!.Descendants("RemoveDir"))
        {
            foreach (var directory in SplitEntries((string?)rd.Attribute("Directories")))
            {
                if (directory.StartsWith("@(", StringComparison.Ordinal))
                {
                    continue;
                }

                Assert.NotEqual(ExpectedRoot, NormalizePath(directory));
            }
        }
    }

    [Fact]
    public void Version_Is040()
    {
        var versions = Project.Root!.Elements("PropertyGroup").Elements("Version").ToList();
        var version = Assert.Single(versions);
        Assert.Equal("0.4.0", ((string?)version)?.Trim());
    }

    [Fact]
    public void Release_IsSelfContainedSingleFileCompressedWithNativeExtraction()
    {
        var group = RequireReleasePropertyGroup();

        Assert.Equal("win-x64", PropertyValue(group, "RuntimeIdentifier"));
        Assert.Equal("true", NormalizeLower(PropertyValue(group, "SelfContained")));
        Assert.Equal("true", NormalizeLower(PropertyValue(group, "PublishSingleFile")));
        Assert.Equal("true", NormalizeLower(PropertyValue(group, "EnableCompressionInSingleFile")));
        Assert.Equal("true", NormalizeLower(PropertyValue(group, "IncludeNativeLibrariesForSelfExtract")));

        // Trimming and ReadyToRun are intentionally not enabled (WPF compatibility risk).
        Assert.NotEqual("true", NormalizeLower(group.Element("PublishTrimmed")?.Value));
        Assert.NotEqual("true", NormalizeLower(group.Element("PublishReadyToRun")?.Value));
    }

    [Fact]
    public void Release_KeepsIntermediateBuildAndPublishOutputLocations()
    {
        var group = RequireReleasePropertyGroup();

        Assert.Equal(
            "$(msbuildprojectdirectory)\\bin\\release\\_build",
            NormalizeLower(PropertyValue(group, "OutputPath")).TrimEnd('\\'));
        Assert.Equal(
            "$(msbuildprojectdirectory)\\bin\\release",
            NormalizeLower(PropertyValue(group, "PublishDir")).TrimEnd('\\'));
    }

    private static XElement RequireReleasePropertyGroup()
    {
        var group = Project.Root!
            .Elements("PropertyGroup")
            .FirstOrDefault(element =>
                NormalizeCondition((string?)element.Attribute("Condition") ?? string.Empty)
                    .Contains("'$(configuration)'=='release'"));
        Assert.True(group is not null, "LocalAiServer.csproj must keep a Release property group.");
        return group!;
    }

    private static string PropertyValue(XElement group, string name)
    {
        var property = group.Elements(name).FirstOrDefault();
        Assert.True(property is not null, $"Release property group must set {name}.");
        return ((string?)property)?.Trim() ?? string.Empty;
    }

    private static XElement RequireTarget()
    {
        var target = Project.Root!
            .Elements("Target")
            .FirstOrDefault(element => (string?)element.Attribute("Name") == "CleanConfigurationOutput");
        Assert.True(target is not null, "LocalAiServer.csproj must keep the CleanConfigurationOutput target.");
        return target!;
    }

    private static string DeclaredRoot()
    {
        var property = RequireTarget()
            .Elements("PropertyGroup")
            .Elements("CleanConfigurationRoot")
            .FirstOrDefault();
        Assert.True(property is not null, "CleanConfigurationOutput must declare CleanConfigurationRoot.");
        return NormalizePath((string?)property);
    }

    /// <summary>
    /// Expands item references in a task attribute to the paths they denote.
    /// Directory enumeration over the configuration root resolves to the
    /// root itself (its descendants are inside it by construction).
    /// </summary>
    private static IEnumerable<string> ResolvePathReferences(XElement target, string raw)
    {
        if (raw.StartsWith("@(", StringComparison.Ordinal) && raw.EndsWith(")", StringComparison.Ordinal))
        {
            var itemName = raw[2..^1];
            var includes = target.Elements("ItemGroup")
                .Elements(itemName)
                .Select(item => (string?)item.Attribute("Include"))
                .Where(include => !string.IsNullOrWhiteSpace(include))
                .ToList();

            // Items produced by the safe enumerator task only contain descendants of
            // bin\$(Configuration) by construction.
            var producedBySafeTask = target.Elements("EnumerateCleanConfigurationEntries")
                .Elements("Output")
                .Any(output => string.Equals((string?)output.Attribute("ItemName"), itemName, StringComparison.Ordinal));
            if (producedBySafeTask && includes.Count == 0)
            {
                var enumerate = target.Elements("EnumerateCleanConfigurationEntries").Single();
                Assert.Equal(ExpectedRoot, NormalizePath((string?)enumerate.Attribute("Root")));
                yield return ExpectedRoot;
                yield break;
            }

            foreach (var include in includes)
            {
                var normalized = NormalizeLower(include);
                if (normalized.Contains("[system.io.directory]::getfiles('$(cleanconfigurationroot)'") ||
                    normalized.Contains("[system.io.directory]::getdirectories('$(cleanconfigurationroot)'"))
                {
                    yield return ExpectedRoot;
                }
                else
                {
                    foreach (var entry in SplitEntries(include))
                    {
                        yield return NormalizePath(entry);
                    }
                }
            }

            yield break;
        }

        yield return NormalizePath(raw.Replace("$(CleanConfigurationRoot)", ExpectedRoot, StringComparison.OrdinalIgnoreCase));
    }

    private static string[] SplitEntries(string? raw) =>
        (raw ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string NormalizePath(string? raw)
    {
        var value = (raw ?? string.Empty).Trim()
            .Replace("/", "\\")
            .Replace("$(CleanConfigurationRoot)", ExpectedRoot, StringComparison.OrdinalIgnoreCase)
            .ToLowerInvariant();
        while (value.EndsWith("\\", StringComparison.Ordinal))
        {
            value = value[..^1];
        }

        return value;
    }

    private static string NormalizeLower(string? raw) =>
        (raw ?? string.Empty).Trim().Replace("/", "\\").ToLowerInvariant();

    private static string NormalizeCondition(string raw) =>
        NormalizeLower(raw).Replace(" ", string.Empty);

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
