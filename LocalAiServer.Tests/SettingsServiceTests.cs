using System;
using System.IO;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Tests for <see cref="SettingsService.NormalizeNumericSettings"/>: boundary
/// clamping, non-finite doubles, change reporting and idempotency (the second
/// pass must report no change so a normalized instance is not rewritten again).
/// </summary>
public sealed class SettingsServiceTests
{
    private static AppSettings ValidSettings() => new()
    {
        ContextSize = 32768,
        Temperature = 0.7,
        MaxTokens = 16384,
        BasaltResidentBudgetGb = 0,
        AgentTaskTimeLimitSeconds = 60,
    };

    [Fact]
    public void Normalize_ValidSettings_ReturnsFalseAndLeavesValuesUnchanged()
    {
        var settings = ValidSettings();

        var changed = SettingsService.NormalizeNumericSettings(settings);

        Assert.False(changed);
        Assert.Equal(32768, settings.ContextSize);
        Assert.Equal(0.7, settings.Temperature);
        Assert.Equal(16384, settings.MaxTokens);
        Assert.Equal(0, settings.BasaltResidentBudgetGb);
        Assert.Equal(60, settings.AgentTaskTimeLimitSeconds);
    }

    [Theory]
    [InlineData(511, 32768)]
    [InlineData(1, 32768)]
    [InlineData(0, 32768)]
    [InlineData(-100, 32768)]
    [InlineData(512, 512)]
    [InlineData(1024, 1024)]
    [InlineData(32768, 32768)]
    [InlineData(1_000_000, 1_000_000)]
    public void Normalize_ContextSize_ClampsLowerBoundOnly(int input, int expected)
    {
        var settings = ValidSettings();
        settings.ContextSize = input;

        var changed = SettingsService.NormalizeNumericSettings(settings);

        Assert.Equal(expected, settings.ContextSize);
        Assert.Equal(input != expected, changed);
        Assert.False(SettingsService.NormalizeNumericSettings(settings));
    }

    [Theory]
    [InlineData(0, 16384)]
    [InlineData(-2, 16384)]
    [InlineData(-100, 16384)]
    [InlineData(-1, -1)]
    [InlineData(1, 1)]
    [InlineData(16384, 16384)]
    [InlineData(65536, 65536)]
    public void Normalize_MaxTokens_ResetsZeroAndBelowMinusOne(int input, int expected)
    {
        var settings = ValidSettings();
        settings.MaxTokens = input;

        var changed = SettingsService.NormalizeNumericSettings(settings);

        Assert.Equal(expected, settings.MaxTokens);
        Assert.Equal(input != expected, changed);
        Assert.False(SettingsService.NormalizeNumericSettings(settings));
    }

    [Theory]
    [InlineData(-0.0001, true, 0.7)]
    [InlineData(-1.0, true, 0.7)]
    [InlineData(2.0001, true, 0.7)]
    [InlineData(3.0, true, 0.7)]
    [InlineData(double.NaN, true, 0.7)]
    [InlineData(double.PositiveInfinity, true, 0.7)]
    [InlineData(double.NegativeInfinity, true, 0.7)]
    [InlineData(0.0, false, 0.0)]
    [InlineData(0.7, false, 0.7)]
    [InlineData(1.5, false, 1.5)]
    [InlineData(2.0, false, 2.0)]
    public void Normalize_Temperature_RejectsNonFiniteAndOutOfRange(double input, bool expectChanged, double expected)
    {
        var settings = ValidSettings();
        settings.Temperature = input;

        var changed = SettingsService.NormalizeNumericSettings(settings);

        Assert.Equal(expected, settings.Temperature);
        Assert.Equal(expectChanged, changed);
        Assert.False(SettingsService.NormalizeNumericSettings(settings));
    }

    [Theory]
    [InlineData(-0.0001, true, 0.0)]
    [InlineData(-1.0, true, 0.0)]
    [InlineData(double.NaN, true, 0.0)]
    [InlineData(double.PositiveInfinity, true, 0.0)]
    [InlineData(double.NegativeInfinity, true, 0.0)]
    [InlineData(0.0, false, 0.0)]
    [InlineData(0.5, false, 0.5)]
    [InlineData(31.99, false, 31.99)]
    [InlineData(32.0, false, 32.0)]
    [InlineData(32.0001, true, 32.0)]
    [InlineData(64.0, true, 32.0)]
    public void Normalize_BasaltResidentBudgetGb_ClampsRangeAndNonFinite(double input, bool expectChanged, double expected)
    {
        var settings = ValidSettings();
        settings.BasaltResidentBudgetGb = input;

        var changed = SettingsService.NormalizeNumericSettings(settings);

        Assert.Equal(expected, settings.BasaltResidentBudgetGb);
        Assert.Equal(expectChanged, changed);
        Assert.False(SettingsService.NormalizeNumericSettings(settings));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(-300, 0)]
    [InlineData(0, 0)]
    [InlineData(1, 5)]
    [InlineData(4, 5)]
    [InlineData(5, 5)]
    [InlineData(60, 60)]
    [InlineData(299, 299)]
    [InlineData(300, 60)]
    [InlineData(301, 301)]
    public void Normalize_AgentTaskTimeLimitSeconds_AppliesLegacyAndRangeRules(int input, int expected)
    {
        var settings = ValidSettings();
        settings.AgentTaskTimeLimitSeconds = input;

        var changed = SettingsService.NormalizeNumericSettings(settings);

        Assert.Equal(expected, settings.AgentTaskTimeLimitSeconds);
        Assert.Equal(input != expected, changed);
        Assert.False(SettingsService.NormalizeNumericSettings(settings));
    }

    [Fact]
    public void Normalize_SingleInvalidValue_ReportsChangedSoLoadPersistsIt()
    {
        var settings = ValidSettings();
        settings.Temperature = double.NaN;

        Assert.True(SettingsService.NormalizeNumericSettings(settings));
        Assert.Equal(0.7, settings.Temperature);

        // The corrected instance would not need saving again: the first Load()
        // gets changed == true and Save() writes the normalized values back.
        Assert.False(SettingsService.NormalizeNumericSettings(settings));
    }

    [Fact]
    public void ResolveFolderForLoad_EmptyInput_ReturnsResolvedDefault()
    {
        var expectedModels = SettingsService.ResolveRuntimePath(SettingsService.DefaultModelsFolderName);
        var expectedResources = SettingsService.ResolveRuntimePath(SettingsService.DefaultResourcesFolderName);

        Assert.Equal(expectedModels, SettingsService.ResolveFolderForLoad(null, SettingsService.DefaultModelsFolderName));
        Assert.Equal(expectedModels, SettingsService.ResolveFolderForLoad("", SettingsService.DefaultModelsFolderName));
        Assert.Equal(expectedModels, SettingsService.ResolveFolderForLoad("   ", SettingsService.DefaultModelsFolderName));
        Assert.Equal(expectedResources, SettingsService.ResolveFolderForLoad(null, SettingsService.DefaultResourcesFolderName));
    }

    [Fact]
    public void ResolveFolderForLoad_ValidInput_UsesResolveRuntimePath()
    {
        Assert.Equal(
            SettingsService.ResolveRuntimePath("CustomModels"),
            SettingsService.ResolveFolderForLoad(" CustomModels ", SettingsService.DefaultModelsFolderName));

        var rooted = Path.Combine(Path.GetTempPath(), "CustomResources");
        Assert.Equal(
            SettingsService.ResolveRuntimePath(rooted),
            SettingsService.ResolveFolderForLoad(rooted, SettingsService.DefaultResourcesFolderName));
    }

    [Theory]
    [InlineData("bad\0path")]
    [InlineData("C:\\bad\0path")]
    [InlineData("\"C:\\bad\0path\"")]
    public void ResolveFolderForLoad_NullCharacter_FallsBackToDefault(string path)
    {
        var expected = SettingsService.ResolveRuntimePath(SettingsService.DefaultModelsFolderName);

        Assert.Equal(expected, SettingsService.ResolveFolderForLoad(path, SettingsService.DefaultModelsFolderName));
    }

    [Fact]
    public void ResolveFolderForLoad_OverlongPath_FallsBackToDefault()
    {
        var expected = SettingsService.ResolveRuntimePath(SettingsService.DefaultResourcesFolderName);
        var overlongRelative = new string('a', 40000);
        var overlongRooted = "C:\\" + new string('a', 40000);

        Assert.Equal(expected, SettingsService.ResolveFolderForLoad(overlongRelative, SettingsService.DefaultResourcesFolderName));
        Assert.Equal(expected, SettingsService.ResolveFolderForLoad(overlongRooted, SettingsService.DefaultResourcesFolderName));
    }

    [Fact]
    public void FindBasalt_MalformedModelPaths_DoesNotThrow()
    {
        var nullChar = "C:\\models\0bad";
        var overlong = new string('a', 40000);

        var fromNullChar = BasaltLocator.FindBasalt(nullChar, nullChar);
        var fromOverlong = BasaltLocator.FindBasalt(overlong, overlong);

        Assert.True(fromNullChar is null || File.Exists(fromNullChar));
        Assert.True(fromOverlong is null || File.Exists(fromOverlong));
    }

    [Fact]
    public void Detect_BadEnginePath_StillDetectsOtherEngines()
    {
        var llamaExe = Path.GetTempFileName();
        try
        {
            var settings = new AppSettings
            {
                BasaltExePath = "C:\\bad\0basalt.exe",
                ModelsFolder = "C:\\bad\0models",
                LastModelPath = "C:\\bad\0model.basalt",
                LlamaExePath = llamaExe,
                OllamaExePath = "C:\\bad\0ollama.exe"
            };

            var detected = EngineCatalog.Detect(settings);

            Assert.Contains(EngineKind.LlamaCpp, detected);
            Assert.Equal(llamaExe, settings.LlamaExePath);
        }
        finally
        {
            File.Delete(llamaExe);
        }
    }
}
