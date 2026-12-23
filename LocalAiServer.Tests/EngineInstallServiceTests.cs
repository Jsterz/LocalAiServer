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
    [Theory]
    [InlineData("NVIDIA GeForce RTX 3050 OEM", "RTX 3050 OEM", NvidiaGpuSeries.Rtx30, "RTX 3050 OEM (Ampere) + CUDA 13")]
    [InlineData("NVIDIA GeForce RTX 4060 Ti", "RTX 4060 Ti", NvidiaGpuSeries.Rtx40, "RTX 4060 Ti (Ada) + CUDA 13")]
    [InlineData("NVIDIA GeForce RTX 5090", "RTX 5090", NvidiaGpuSeries.Rtx50, "RTX 5090 (Blackwell) + CUDA 13")]
    public void Basalt_SupportsRtx30_40_50SeriesAndShowsMatchingBadge(
        string gpuName, string _, NvidiaGpuSeries expectedSeries, string expectedBadge)
    {
        var hardware = new PcHardwareProfile(32, 8, true, true, true, gpuName);
        Assert.Equal(expectedSeries, hardware.NvidiaSeries);
        Assert.True(hardware.SupportsBasaltArchitecture);
        Assert.Equal(expectedBadge, EngineInstallCatalog.BadgeFor(InstallableEngine.Basalt, hardware));
        Assert.Null(EngineInstallService.CheckBasaltCompatibility(hardware, minDriverMajor: 580));
    }

    [Theory]
    [InlineData("NVIDIA GeForce RTX 2080", NvidiaGpuSeries.Rtx20, false)]
    [InlineData("NVIDIA GeForce GTX 1660", NvidiaGpuSeries.Other, false)]
    public void Basalt_RejectsUnsupportedNvidiaCards(string gpuName, NvidiaGpuSeries expectedSeries, bool supported)
    {
        var hardware = new PcHardwareProfile(32, 8, true, true, true, gpuName);
        Assert.Equal(expectedSeries, hardware.NvidiaSeries);
        Assert.Equal(supported, hardware.SupportsBasaltArchitecture);
        var issue = EngineInstallService.CheckBasaltCompatibility(hardware);
        Assert.NotNull(issue);
        Assert.Contains("RTX 30, 40 and 50", issue!);
    }

    [Fact]
    public void Basalt_RejectsNonNvidiaAndOldDriver()
    {
        var amd = new PcHardwareProfile(32, 16, true, true, false, "AMD Radeon RX 7900 XTX");
        Assert.False(amd.SupportsBasaltArchitecture);
        Assert.Contains("NVIDIA RTX 30, 40 or 50", EngineInstallService.CheckBasaltCompatibility(amd)!);

        var rtx3050 = new PcHardwareProfile(
            RamGb: 32, VramGb: 8, HasGpu: true, HasDiscreteGpu: true, IsNvidia: true,
            GpuName: "NVIDIA GeForce RTX 3050 OEM",
            ComputeCapabilityMajor: 8, ComputeCapabilityMinor: 6, DriverVersion: "550.10");
        var oldDriver = EngineInstallService.CheckBasaltCompatibility(rtx3050, minDriverMajor: 580);
        Assert.NotNull(oldDriver);
        Assert.Contains("R580", oldDriver!);
    }

    [Fact]
    public void SelectBasaltAsset_PicksArchitectureSpecificWindowsBuildOrGenericFallback()
    {
        var generic = new EngineInstallService.GitHubAsset { Name = "basalt-v0.10.0-windows-x64.zip" };
        var ampere = new EngineInstallService.GitHubAsset { Name = "basalt-v0.10.0-windows-x64-sm86.zip" };
        var blackwell = new EngineInstallService.GitHubAsset { Name = "basalt-v0.10.0-windows-x64-sm120.zip" };
        var linux = new EngineInstallService.GitHubAsset { Name = "basalt-v0.10.0-linux-x64.tar.gz" };
        var assets = new[] { generic, ampere, blackwell, linux };

        var rtx3050 = new PcHardwareProfile(32, 8, true, true, true, "NVIDIA GeForce RTX 3050 OEM");
        var rtx5080 = new PcHardwareProfile(64, 16, true, true, true, "NVIDIA GeForce RTX 5080");

        Assert.Equal(ampere.Name, EngineInstallService.SelectBasaltAsset(assets, rtx3050)!.Name);
        Assert.Equal(blackwell.Name, EngineInstallService.SelectBasaltAsset(assets, rtx5080)!.Name);
        // A release with only the generic archive still installs on any supported card.
        Assert.Equal(generic.Name, EngineInstallService.SelectBasaltAsset(new[] { generic, linux }, rtx3050)!.Name);
        // Never pick another architecture when a generic build exists.
        Assert.Equal(generic.Name, EngineInstallService.SelectBasaltAsset(new[] { generic, blackwell }, rtx3050)!.Name);
    }

    [Fact]
    public void BasaltCudaVersionAndRuntimeNames_FollowReleaseMetadata()
    {
        var metadata = new EngineInstallService.BasaltReleaseMetadata
        {
            MinDriver = 580,
            Assets =
            [
                new EngineInstallService.BasaltAssetMetadata
                {
                    Name = "basalt-v0.10.0-windows-x64.zip",
                    Platform = "windows-x64",
                    CudaVersion = "13.0.2"
                }
            ]
        };
        var asset = new EngineInstallService.GitHubAsset { Name = "basalt-v0.10.0-windows-x64.zip" };

        Assert.Equal("13.0.2", EngineInstallService.BasaltCudaVersionFor(metadata, asset));
        Assert.Equal(13, EngineInstallService.ParseCudaMajor("13.0.2"));
        Assert.Equal(new[] { "cublas64_13.dll", "cublasLt64_13.dll" },
            EngineInstallService.CudaCublasDllNames("13.0.2"));

        const string redist = """
            {
              "libcublas": {
                "version": "13.0.2.19",
                "windows-x86_64": {
                  "relative_path": "libcublas/windows-x86_64/libcublas-windows-x86_64-13.0.2.19-archive.zip"
                }
              }
            }
            """;
        Assert.Equal(
            "libcublas/windows-x86_64/libcublas-windows-x86_64-13.0.2.19-archive.zip",
            EngineInstallService.ParseCudaCublasZipPath(redist));
    }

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
        WriteValidExe(basalt);

        var llamaFolder = Path.Combine(temp.Path, "LlamaCpp");
        var llama = Path.Combine(llamaFolder, "llama-server.exe");
        WriteValidExe(llama);

        var strata = Path.Combine(temp.Path, "Strata", "terminal", "current", "bin", "strata.cmd");
        WriteValidCmd(strata);

        Assert.Equal(basalt, BasaltLocator.FindBasalt(null, null, temp.Path));
        Assert.Equal(llama, LlamaLocator.FindLlamaServer(temp.Path));
        Assert.Equal(strata, StrataLocator.FindStrata(temp.Path));
    }

    [Fact]
    public void IsUsableExecutableFile_RejectsBrokenOrTruncatedFiles()
    {
        using var temp = new TestDirectory();

        var missing = Path.Combine(temp.Path, "missing.exe");
        Assert.False(EngineCatalog.IsUsableExecutableFile(missing));

        var empty = Path.Combine(temp.Path, "empty.exe");
        File.WriteAllBytes(empty, []);
        Assert.False(EngineCatalog.IsUsableExecutableFile(empty));

        var tiny = Path.Combine(temp.Path, "tiny.exe");
        File.WriteAllBytes(tiny, [(byte)'M', (byte)'Z']);
        Assert.False(EngineCatalog.IsUsableExecutableFile(tiny));

        var wrongHeader = Path.Combine(temp.Path, "wrong.exe");
        File.WriteAllBytes(wrongHeader, System.Text.Encoding.ASCII.GetBytes(new string('X', 128)));
        Assert.False(EngineCatalog.IsUsableExecutableFile(wrongHeader));

        var valid = Path.Combine(temp.Path, "valid.exe");
        WriteValidExe(valid);
        Assert.True(EngineCatalog.IsUsableExecutableFile(valid));

        var emptyCmd = Path.Combine(temp.Path, "empty.cmd");
        File.WriteAllText(emptyCmd, "");
        Assert.False(EngineCatalog.IsUsableExecutableFile(emptyCmd));

        var validCmd = Path.Combine(temp.Path, "valid.cmd");
        WriteValidCmd(validCmd);
        Assert.True(EngineCatalog.IsUsableExecutableFile(validCmd));
    }

    [Fact]
    public void CleanupBrokenEngineFiles_RemovesBrokenLeftovers_AndKeepsUnrelatedAndValidFolders()
    {
        using var temp = new TestDirectory();
        var root = Path.Combine(temp.Path, "Engines");

        // Broken target folder left from a half-finished install.
        var brokenTargetExe = Path.Combine(root, "Basalt", "bin", "basalt.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(brokenTargetExe)!);
        File.WriteAllBytes(brokenTargetExe, []);

        // Broken release-named folder holding only a truncated executable.
        var brokenReleaseExe = Path.Combine(root, "basalt-v0.9.0-windows-x64", "bin", "basalt.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(brokenReleaseExe)!);
        File.WriteAllText(brokenReleaseExe, "not an executable");

        // Stale install staging folder.
        var staging = Path.Combine(root, ".install-old");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "partial.zip"), "junk");

        // Unrelated folder and a valid copy of the engine must be preserved.
        var otherFolder = Path.Combine(root, "Other");
        Directory.CreateDirectory(otherFolder);
        File.WriteAllText(Path.Combine(otherFolder, "keep.txt"), "keep");
        var validExe = Path.Combine(root, "basalt-good", "bin", "basalt.exe");
        WriteValidExe(validExe);

        EngineInstallService.CleanupBrokenEngineFiles(InstallableEngine.Basalt, root);

        Assert.False(Directory.Exists(Path.Combine(root, "Basalt")));
        Assert.False(Directory.Exists(Path.Combine(root, "basalt-v0.9.0-windows-x64")));
        Assert.False(Directory.Exists(staging));
        Assert.True(File.Exists(Path.Combine(otherFolder, "keep.txt")));
        Assert.True(File.Exists(validExe));
    }

    private static void WriteValidExe(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[128];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        File.WriteAllBytes(path, bytes);
    }

    private static void WriteValidCmd(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "@echo off\r\n");
    }

    [Fact]
    public void ReplaceTargetWithPayload_ReplacesExistingEngineOnlyWhenAllowed()
    {
        using var temp = new TestDirectory();
        var target = Path.Combine(temp.Path, "Basalt");
        Directory.CreateDirectory(Path.Combine(target, "bin"));
        File.WriteAllText(Path.Combine(target, "bin", "basalt.exe"), "old");

        var payload = Path.Combine(temp.Path, "payload");
        Directory.CreateDirectory(payload);
        File.WriteAllText(Path.Combine(payload, "basalt.exe"), "new");

        EngineInstallService.ReplaceTargetWithPayload(payload, target, replaceExisting: true);

        Assert.False(Directory.Exists(payload));
        Assert.Equal("new", File.ReadAllText(Path.Combine(target, "basalt.exe")));
        Assert.Empty(Directory.EnumerateDirectories(temp.Path, ".install-backup-*"));
    }

    [Fact]
    public void ReplaceTargetWithPayload_FailedMove_RestoresPreviousEngine()
    {
        using var temp = new TestDirectory();
        var target = Path.Combine(temp.Path, "Basalt");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "basalt.exe"), "old");
        var missingPayload = Path.Combine(temp.Path, "missing-payload");

        Assert.ThrowsAny<IOException>(() =>
            EngineInstallService.ReplaceTargetWithPayload(missingPayload, target, replaceExisting: true));

        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "basalt.exe")));
        Assert.Empty(Directory.EnumerateDirectories(temp.Path, ".install-backup-*"));
    }

    [Fact]
    public void ReplaceTargetWithPayload_FreshInstall_RefusesNonEmptyTarget()
    {
        using var temp = new TestDirectory();
        var target = Path.Combine(temp.Path, "Basalt");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");
        var payload = Path.Combine(temp.Path, "payload");
        Directory.CreateDirectory(payload);

        Assert.Throws<IOException>(() =>
            EngineInstallService.ReplaceTargetWithPayload(payload, target, replaceExisting: false));
        Assert.True(File.Exists(Path.Combine(target, "keep.txt")));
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
