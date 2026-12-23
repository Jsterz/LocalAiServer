using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Tests for engine catalog behavior: selectable installed engines, hardware-aware
/// engine recommendation, and hardware-aware launch parameters.
/// </summary>
public sealed class EngineCatalogTests
{
    [Theory]
    [InlineData("int8", "int8")]
    [InlineData("nvfp4", "nvfp4")]
    [InlineData("bogus", "int8")]
    public void BasaltStartInfo_PassesSelectedContextAndKvFormat(string configuredKv, string expectedKv)
    {
        var settings = new AppSettings
        {
            ContextSize = 131072,
            BasaltKvFormat = configuredKv,
            BasaltResidentBudgetGb = 4
        };

        var startInfo = EngineCatalog.Get(EngineKind.Basalt)
            .BuildStartInfo(@"C:\fake\bin\basalt.exe", settings, @"C:\fake\model.basalt");

        var args = new List<string>(startInfo.ArgumentList);
        var contextIndex = args.IndexOf("--max-context");
        Assert.True(contextIndex >= 0);
        Assert.Equal("131072", args[contextIndex + 1]);
        var kvIndex = args.IndexOf("--kv");
        Assert.True(kvIndex >= 0);
        Assert.Equal(expectedKv, args[kvIndex + 1]);
    }

    [Theory]
    [InlineData(8192, "int8", 8192L * 12100)]
    [InlineData(131072, "int8", 131072L * 12100)]
    [InlineData(131072, "nvfp4", 131072L * 7300)]
    [InlineData(131072, "NVFP4", 131072L * 7300)]
    [InlineData(0, "int8", 0)]
    public void EstimateKvBytes_UsesFormatSpecificBytesPerToken(int context, string kv, long expected)
    {
        Assert.Equal(expected, EngineCatalog.EstimateKvBytes(context, kv));
    }

    [Fact]
    public void LlamaCppStartInfo_UsesFitWithVulkanHeadroomMargin()
    {
        var settings = new AppSettings { ContextSize = 32768, Port = 8080 };
        var hardware = new PcHardwareProfile(
            RamGb: 32, VramGb: 8, HasGpu: true, HasDiscreteGpu: true, IsNvidia: true, GpuName: "RTX 3050");
        var startInfo = EngineCatalog.BuildLlamaCppStartInfo(
            @"C:\fake\llama-server.exe", settings, @"C:\fake\model.gguf", hardware, mmproj: null);

        var args = new List<string>(startInfo.ArgumentList);
        Assert.Equal("on", args[args.IndexOf("--fit") + 1]);
        // The default 1 GiB margin overcommits VRAM on Vulkan (shared memory is
        // included in the free-memory report), causing KV-cache allocation OOM.
        Assert.Equal("4096", args[args.IndexOf("--fit-target") + 1]);
        // Small 8 GB GPU also gets q8_0 KV (half the memory) and keeps GPU offload enabled.
        Assert.Equal("q8_0", args[args.IndexOf("-ctk") + 1]);
        Assert.Equal("q8_0", args[args.IndexOf("-ctv") + 1]);
        Assert.DoesNotContain("-ngl", args);
    }

    [Fact]
    public void LlamaCppStartInfo_WeakCpuPc_RunsCpuWithSmallerContextAndMargin()
    {
        var settings = new AppSettings { ContextSize = 32768, Port = 8080 };
        var hardware = new PcHardwareProfile(
            RamGb: 8, VramGb: 0, HasGpu: false, HasDiscreteGpu: false, IsNvidia: false, GpuName: "");
        var startInfo = EngineCatalog.BuildLlamaCppStartInfo(
            @"C:\fake\llama-server.exe", settings, @"C:\fake\model.gguf", hardware, mmproj: null);

        var args = new List<string>(startInfo.ArgumentList);
        Assert.Equal("0", args[args.IndexOf("-ngl") + 1]);
        Assert.Equal("1024", args[args.IndexOf("--fit-target") + 1]);
        // 8 GB RAM -> 8K minimum selectable context option on this PC.
        Assert.Equal("8192", args[args.IndexOf("-c") + 1]);
        Assert.Equal("q8_0", args[args.IndexOf("-ctk") + 1]);
    }

    [Fact]
    public void LlamaCppStartInfo_StrongGpu_KeepsFullPrecisionKvAndGpuOffload()
    {
        var settings = new AppSettings { ContextSize = 32768, Port = 8080 };
        var hardware = new PcHardwareProfile(
            RamGb: 128, VramGb: 24, HasGpu: true, HasDiscreteGpu: true, IsNvidia: true, GpuName: "RTX 4090");
        var startInfo = EngineCatalog.BuildLlamaCppStartInfo(
            @"C:\fake\llama-server.exe", settings, @"C:\fake\model.gguf", hardware, mmproj: null);

        var args = new List<string>(startInfo.ArgumentList);
        Assert.Equal("4096", args[args.IndexOf("--fit-target") + 1]);
        Assert.DoesNotContain("-ctk", args);
        Assert.DoesNotContain("-ngl", args);
        Assert.Equal("32768", args[args.IndexOf("-c") + 1]);
    }

    [Fact]
    public void RecommendEngine_Rtx30_40_50PcsRecommendBasalt()
    {
        var choices = new[] { EngineKind.Basalt, EngineKind.LlamaCpp };
        foreach (var gpu in new[] { "NVIDIA GeForce RTX 3060", "NVIDIA GeForce RTX 4070", "NVIDIA GeForce RTX 5080" })
        {
            var hw = new PcHardwareProfile(32, 12, true, true, true, gpu);
            Assert.True(hw.CanRunBasalt, gpu);
            Assert.Equal(EngineKind.Basalt, EngineCatalog.RecommendEngine(choices, hw));
        }
    }

    [Fact]
    public void RecommendEngine_WeakPcWithBothInstalled_PicksLlamaCpp()
    {
        var choices = new[] { EngineKind.Basalt, EngineKind.LlamaCpp };
        var weak = new PcHardwareProfile(16, 4, true, true, true, "GTX 1650");
        Assert.Equal(EngineKind.LlamaCpp, EngineCatalog.RecommendEngine(choices, weak));
    }

    [Fact]
    public void RecommendEngine_StrongNvidiaPcWithBothInstalled_PicksBasalt()
    {
        var choices = new[] { EngineKind.Basalt, EngineKind.LlamaCpp };
        var strong = new PcHardwareProfile(64, 24, true, true, true, "RTX 5090");
        Assert.Equal(EngineKind.Basalt, EngineCatalog.RecommendEngine(choices, strong));
    }

    [Fact]
    public void RecommendEngine_NonNvidiaOrBasaltOnly_FallsBackSensibly()
    {
        var strongAmd = new PcHardwareProfile(128, 24, true, true, false, "Radeon RX 7900 XTX");
        Assert.Equal(EngineKind.LlamaCpp,
            EngineCatalog.RecommendEngine(new[] { EngineKind.Basalt, EngineKind.LlamaCpp }, strongAmd));
        Assert.Equal(EngineKind.Basalt,
            EngineCatalog.RecommendEngine(new[] { EngineKind.Basalt }, strongAmd));
        Assert.Null(EngineCatalog.RecommendEngine(Array.Empty<EngineKind>(), strongAmd));
    }

    [Fact]
    public void ApplyRecommendedLaunchSettings_SetsRecommendedValuesBothWays()
    {
        var weak = new PcHardwareProfile(8, 0, false, false, false, "");
        var settings = new AppSettings { ContextSize = 32768, MaxTokens = 8192 };
        Assert.True(EngineLaunchTuning.ApplyRecommendedLaunchSettings(settings, weak));
        Assert.Equal(8192, settings.ContextSize);
        Assert.Equal(2048, settings.MaxTokens);

        var strong = new PcHardwareProfile(128, 24, true, true, true, "RTX 4090");
        Assert.True(EngineLaunchTuning.ApplyRecommendedLaunchSettings(settings, strong));
        Assert.Equal(32768, settings.ContextSize);
        Assert.Equal(16384, settings.MaxTokens);

        Assert.False(EngineLaunchTuning.ApplyRecommendedLaunchSettings(settings, strong));
    }

    [Fact]
    public void ClampLaunchSettings_LowersOversizedContextButKeepsSmallerUserValues()
    {
        var weak = new PcHardwareProfile(8, 0, false, false, false, "");
        var oversized = new AppSettings { ContextSize = 32768, MaxTokens = 8192 };
        Assert.True(EngineLaunchTuning.ClampLaunchSettings(oversized, weak));
        Assert.Equal(8192, oversized.ContextSize);
        Assert.Equal(2048, oversized.MaxTokens);

        var chosenSmall = new AppSettings { ContextSize = 8192, MaxTokens = 1024 };
        Assert.False(EngineLaunchTuning.ClampLaunchSettings(chosenSmall, weak));
        Assert.Equal(8192, chosenSmall.ContextSize);
        Assert.Equal(1024, chosenSmall.MaxTokens);
    }

    [Fact]
    public void SelectableEngines_OnlyOffersInstalledEnginesInStableOrder()
    {
        var choices = EngineCatalog.SelectableEngines(
            new[] { EngineKind.LlamaCpp, EngineKind.Basalt, EngineKind.LlamaCpp });

        Assert.Equal(new[] { EngineKind.Basalt, EngineKind.LlamaCpp }, choices);
    }

    [Fact]
    public void SelectableEngines_NoInstalledEngines_ReturnsEmpty()
    {
        Assert.Empty(EngineCatalog.SelectableEngines(Array.Empty<EngineKind>()));
    }

    [Fact]
    public void ResolveSelection_KeepsInstalledChoiceOrFallsBackToFirstInstalled()
    {
        var choices = new[] { EngineKind.Basalt, EngineKind.LlamaCpp };

        Assert.Equal(EngineKind.LlamaCpp,
            EngineCatalog.ResolveSelection(EngineKind.LlamaCpp, choices));
        Assert.Null(EngineCatalog.ResolveSelection(EngineKind.Basalt, Array.Empty<EngineKind>()));
    }
}
