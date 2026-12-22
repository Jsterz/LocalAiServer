using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class EngineInstallServiceTests
{
    [Fact]
    public void Catalog_ListsOnlyRequestedEngines()
    {
        var names = Enum.GetValues<InstallableEngine>().Select(EngineInstallCatalog.DisplayName).ToArray();
        Assert.Equal(new[] { "Basalt", "Llama.cpp", "Strata" }, names);
    }

    [Fact]
    public void SelectLlamaRelease_IgnoresNonBuildReleaseAndPrefersVulkan()
    {
        var releases = new List<EngineInstallService.GitHubRelease>
        {
            new()
            {
                TagName = "v1.2.0",
                Assets = [new EngineInstallService.GitHubAsset { Name = "llama-b1-bin-win-cpu-x64.zip" }]
            },
            new()
            {
                TagName = "b13599",
                Assets =
                [
                    new EngineInstallService.GitHubAsset { Name = "llama-b13599-bin-win-cpu-x64.zip" },
                    new EngineInstallService.GitHubAsset { Name = "llama-b13599-bin-win-vulkan-x64.zip" },
                    new EngineInstallService.GitHubAsset { Name = "llama-b13599-bin-ubuntu-x64.tar.gz" }
                ]
            }
        };

        var match = EngineInstallService.SelectLlamaRelease(releases);

        Assert.NotNull(match);
        Assert.Equal("b13599", match!.Value.Release.TagName);
        Assert.EndsWith("bin-win-vulkan-x64.zip", match.Value.Asset.Name);
    }

    [Fact]
    public void SelectLlamaRelease_FallsBackToCpuAndSkipsReleasesWithoutWindowsBuild()
    {
        var releases = new List<EngineInstallService.GitHubRelease>
        {
            new()
            {
                TagName = "b2",
                Assets = [new EngineInstallService.GitHubAsset { Name = "llama-b2-bin-ubuntu-x64.tar.gz" }]
            },
            new()
            {
                TagName = "b1",
                Assets = [new EngineInstallService.GitHubAsset { Name = "llama-b1-bin-win-cpu-x64.zip" }]
            }
        };

        var match = EngineInstallService.SelectLlamaRelease(releases);

        Assert.NotNull(match);
        Assert.Equal("b1", match!.Value.Release.TagName);
        Assert.EndsWith("bin-win-cpu-x64.zip", match.Value.Asset.Name);
    }

    [Fact]
    public void FindPayloadRoot_UnwrapsSingleTopLevelFolder()
    {
        using var temp = new TestDirectory();
        var wrapper = Path.Combine(temp.Path, "basalt-v1-windows-x64");
        Directory.CreateDirectory(Path.Combine(wrapper, "bin"));
        File.WriteAllText(Path.Combine(wrapper, "bin", "basalt.exe"), "");
        File.WriteAllText(Path.Combine(wrapper, "README.md"), "");

        var root = EngineInstallService.FindPayloadRoot(temp.Path);

        Assert.Equal(wrapper, root);
    }

    [Fact]
    public void FindPayloadRoot_LeavesArchiveWithoutWrapperAlone()
    {
        using var temp = new TestDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "bin"));
        File.WriteAllText(Path.Combine(temp.Path, "llama-server.exe"), "");

        var root = EngineInstallService.FindPayloadRoot(temp.Path);

        Assert.Equal(temp.Path, root);
    }

    [Fact]
    public void Locators_FindEnginesUnderConfiguredEnginesFolder()
    {
        using var temp = new TestDirectory();

        var basalt = Path.Combine(temp.Path, "Basalt", "bin", "basalt.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(basalt)!);
        File.WriteAllText(basalt, "");

        var llamaFolder = Path.Combine(temp.Path, "LlamaCpp");
        Directory.CreateDirectory(llamaFolder);
        var llama = Path.Combine(llamaFolder, "llama-server.exe");
        File.WriteAllText(llama, "");

        var strata = Path.Combine(temp.Path, "Strata", "terminal", "current", "bin", "strata.cmd");
        Directory.CreateDirectory(Path.GetDirectoryName(strata)!);
        File.WriteAllText(strata, "");

        Assert.Equal(basalt, BasaltLocator.FindBasalt(null, null, temp.Path));
        Assert.Equal(llama, LlamaLocator.FindLlamaServer(temp.Path));
        Assert.Equal(strata, StrataLocator.FindStrata(temp.Path));
    }

    [Fact]
    public void Uninstall_RemovesOnlyTheManagedEngineFolder()
    {
        using var temp = new TestDirectory();
        var basaltFolder = Path.Combine(temp.Path, "Basalt");
        Directory.CreateDirectory(Path.Combine(basaltFolder, "bin"));
        File.WriteAllText(Path.Combine(basaltFolder, "bin", "basalt.exe"), "");
        var modelsFolder = Path.Combine(temp.Path, "Models");
        Directory.CreateDirectory(modelsFolder);
        File.WriteAllText(Path.Combine(modelsFolder, "keep.basalt"), "");

        var service = new EngineInstallService();

        var removed = service.Uninstall(InstallableEngine.Basalt, temp.Path);

        Assert.Equal(basaltFolder, removed);
        Assert.False(Directory.Exists(basaltFolder));
        Assert.True(File.Exists(Path.Combine(modelsFolder, "keep.basalt")));
    }

    [Fact]
    public void Uninstall_TargetMissing_ThrowsWithoutTouchingSiblings()
    {
        using var temp = new TestDirectory();
        var llamaFolder = Path.Combine(temp.Path, "LlamaCpp");
        Directory.CreateDirectory(llamaFolder);

        var service = new EngineInstallService();

        var ex = Assert.Throws<InvalidOperationException>(
            () => service.Uninstall(InstallableEngine.Basalt, temp.Path));

        Assert.Contains("outside the Engines folder", ex.Message);
        Assert.True(Directory.Exists(llamaFolder));
    }

    [Fact]
    public void Uninstall_UsesInstalledExecutableFolderForReleaseNamedBasaltFolder()
    {
        using var temp = new TestDirectory();
        var basaltFolder = Path.Combine(temp.Path, "basalt-v0.9.0-windows-x64");
        var exe = Path.Combine(basaltFolder, "bin", "basalt.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "");
        var modelsFolder = Path.Combine(temp.Path, "Models");
        Directory.CreateDirectory(modelsFolder);
        File.WriteAllText(Path.Combine(modelsFolder, "keep.basalt"), "");

        var service = new EngineInstallService();

        var removed = service.Uninstall(InstallableEngine.Basalt, temp.Path, exe);

        Assert.Equal(basaltFolder, removed);
        Assert.False(Directory.Exists(basaltFolder));
        Assert.True(File.Exists(Path.Combine(modelsFolder, "keep.basalt")));
    }

    [Fact]
    public void Uninstall_InstalledExecutableOutsideEnginesFolder_IsRefused()
    {
        using var temp = new TestDirectory();
        var engines = Path.Combine(temp.Path, "Engines");
        var managed = Path.Combine(engines, "Basalt");
        Directory.CreateDirectory(managed);
        var outside = Path.Combine(temp.Path, "Elsewhere", "Basalt", "bin", "basalt.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.WriteAllText(outside, "");

        var service = new EngineInstallService();

        var ex = Assert.Throws<InvalidOperationException>(
            () => service.Uninstall(InstallableEngine.Basalt, engines, outside));

        Assert.Contains("outside the Engines folder", ex.Message);
        Assert.True(Directory.Exists(managed));
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public void Uninstall_RemovesStrataTreeWithReadOnlyFilesAndJunction()
    {
        using var temp = new TestDirectory();
        var strata = Path.Combine(temp.Path, "Strata");
        var versionDir = Path.Combine(strata, "terminal", "0.1.90");
        var cmd = Path.Combine(versionDir, "bin", "strata.cmd");
        Directory.CreateDirectory(Path.GetDirectoryName(cmd)!);
        File.WriteAllText(cmd, "");
        File.SetAttributes(cmd, FileAttributes.ReadOnly);
        var modelsFolder = Path.Combine(temp.Path, "Models");
        Directory.CreateDirectory(modelsFolder);
        File.WriteAllText(Path.Combine(modelsFolder, "keep.basalt"), "");

        var current = Path.Combine(strata, "terminal", "current");
        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("mklink");
        startInfo.ArgumentList.Add("/J");
        startInfo.ArgumentList.Add(current);
        startInfo.ArgumentList.Add(versionDir);
        using (var process = Process.Start(startInfo)!)
        {
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }

        var service = new EngineInstallService();

        var removed = service.Uninstall(InstallableEngine.Strata, temp.Path, cmd);

        Assert.Equal(strata, removed);
        Assert.False(Directory.Exists(strata));
        Assert.True(File.Exists(Path.Combine(modelsFolder, "keep.basalt")));
    }
}
