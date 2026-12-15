using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Tests for <see cref="PcTools.FindFiles"/>: recursive matching over real temp
/// directories, wildcard semantics, skipped folders, root errors and the result cap.
/// </summary>
public sealed class PcToolsFileTests
{
    [Fact]
    public void NestedFiles_AreFoundAcrossSubdirectories()
    {
        using var dir = new TestDirectory();
        var rootFile = Path.Combine(dir.Path, "root.txt");
        var childFile = Path.Combine(dir.Path, "sub", "child.txt");
        var grandchildFile = Path.Combine(dir.Path, "sub", "deep", "grand.txt");
        Directory.CreateDirectory(Path.Combine(dir.Path, "sub", "deep"));
        File.WriteAllText(rootFile, "a");
        File.WriteAllText(childFile, "b");
        File.WriteAllText(grandchildFile, "c");
        File.WriteAllText(Path.Combine(dir.Path, "sub", "ignored.log"), "d");

        var result = PcTools.FindFiles(dir.Path, "*.txt");

        var lines = SplitResult(result, dir.Path, "*.txt");
        Assert.Equal(
            new[] { rootFile, childFile, grandchildFile }.OrderBy(p => p, StringComparer.Ordinal).ToArray(),
            lines.OrderBy(p => p, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void QuestionMarkWildcard_MatchesExactlyOneCharacter()
    {
        using var dir = new TestDirectory();
        var note1 = Path.Combine(dir.Path, "note1.txt");
        var noteA = Path.Combine(dir.Path, "noteA.txt");
        File.WriteAllText(note1, "a");
        File.WriteAllText(noteA, "b");
        File.WriteAllText(Path.Combine(dir.Path, "note10.txt"), "c");
        File.WriteAllText(Path.Combine(dir.Path, "note.txt"), "d");
        File.WriteAllText(Path.Combine(dir.Path, "other.txt"), "e");

        var result = PcTools.FindFiles(dir.Path, "note?.txt");

        var lines = SplitResult(result, dir.Path, "note?.txt");
        Assert.Equal(
            new[] { note1, noteA }.OrderBy(p => p, StringComparer.Ordinal).ToArray(),
            lines.OrderBy(p => p, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void StarWildcard_MatchesAnyCharactersAndIsCaseInsensitive()
    {
        using var dir = new TestDirectory();
        var lower = Path.Combine(dir.Path, "app.log");
        var upper = Path.Combine(dir.Path, "TRACE.LOG");
        var nested = Path.Combine(dir.Path, "sub", "inner.log");
        Directory.CreateDirectory(Path.Combine(dir.Path, "sub"));
        File.WriteAllText(lower, "a");
        File.WriteAllText(upper, "b");
        File.WriteAllText(nested, "c");
        File.WriteAllText(Path.Combine(dir.Path, "notes.txt"), "d");

        var result = PcTools.FindFiles(dir.Path, "*.LOG");

        var lines = SplitResult(result, dir.Path, "*.LOG");
        Assert.Equal(
            new[] { lower, upper, nested }.OrderBy(p => p, StringComparer.Ordinal).ToArray(),
            lines.OrderBy(p => p, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void SkippedDirectories_AreNotVisited()
    {
        using var dir = new TestDirectory();
        var kept = Path.Combine(dir.Path, "src", "keep.txt");
        Directory.CreateDirectory(Path.Combine(dir.Path, "src"));
        File.WriteAllText(kept, "keep");

        var skippedNames = new[] { ".venv", "__pycache__", ".git", "node_modules" };
        foreach (var name in skippedNames)
        {
            var skippedDir = Path.Combine(dir.Path, name);
            Directory.CreateDirectory(skippedDir);
            File.WriteAllText(Path.Combine(skippedDir, "hidden.txt"), name);

            var nestedSkippedDir = Path.Combine(dir.Path, "src", name);
            Directory.CreateDirectory(nestedSkippedDir);
            File.WriteAllText(Path.Combine(nestedSkippedDir, "nested.txt"), name);
        }

        var result = PcTools.FindFiles(dir.Path, "*.txt");

        var lines = SplitResult(result, dir.Path, "*.txt");
        Assert.Equal(new[] { kept }, lines.ToArray());
        Assert.DoesNotContain("hidden.txt", result);
        Assert.DoesNotContain("nested.txt", result);
    }

    [Fact]
    public void MissingRoot_ReturnsFolderNotFoundError()
    {
        using var dir = new TestDirectory();
        var missing = Path.Combine(dir.Path, "does-not-exist");

        var result = PcTools.FindFiles(missing, "*.txt");

        Assert.Equal($"Error: folder not found: {missing}", result);
    }

    [Fact]
    public void NoMatches_ReturnsNoFilesMessage()
    {
        using var dir = new TestDirectory();
        File.WriteAllText(Path.Combine(dir.Path, "notes.txt"), "content");

        var result = PcTools.FindFiles(dir.Path, "*.json");

        Assert.Equal($"No files matching '*.json' found under {dir.Path}.", result);
    }

    [Fact]
    public void InaccessibleRoot_ReturnsEmptyNoMatchesResult()
    {
        using var dir = new TestDirectory();
        var locked = Path.Combine(dir.Path, "locked");
        Directory.CreateDirectory(locked);
        File.WriteAllText(Path.Combine(locked, "hidden.txt"), "hidden");

        var info = new DirectoryInfo(locked);
        var security = info.GetAccessControl();
        var user = WindowsIdentity.GetCurrent().User!;
        var denyRule = new FileSystemAccessRule(
            user,
            FileSystemRights.ListDirectory | FileSystemRights.ReadData,
            AccessControlType.Deny);
        security.AddAccessRule(denyRule);
        info.SetAccessControl(security);

        try
        {
            var result = PcTools.FindFiles(locked, "*.txt");
            Assert.Equal($"No files matching '*.txt' found under {locked}.", result);
        }
        finally
        {
            security.RemoveAccessRule(denyRule);
            info.SetAccessControl(security);
        }
    }

    [Fact]
    public void MoreThan100Matches_ReturnsFirst100WithFooter()
    {
        using var dir = new TestDirectory();
        var expected = new List<string>();
        for (var i = 0; i < 105; i++)
        {
            var path = Path.Combine(dir.Path, $"file{i:000}.txt");
            File.WriteAllText(path, i.ToString());
            expected.Add(path);
        }

        var result = PcTools.FindFiles(dir.Path, "*.txt");

        var lines = result.Split('\n');
        Assert.Equal($"Files matching '*.txt' under {dir.Path}:", lines[0]);
        Assert.Equal("…[more results exist; showing the first 100]", lines[^1]);

        var body = lines.Skip(1).Take(lines.Length - 2).ToArray();
        Assert.Equal(100, body.Length);
        Assert.Equal(100, body.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(body, line => Assert.Contains(line, expected));
    }

    private static List<string> SplitResult(string result, string folder, string pattern)
    {
        var lines = result.Split('\n').ToList();
        Assert.Equal($"Files matching '{pattern}' under {folder}:", lines[0]);
        Assert.DoesNotContain(lines, line => line.StartsWith("…[", StringComparison.Ordinal));
        return lines.Skip(1).ToList();
    }
}
