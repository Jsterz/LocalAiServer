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
        MaxTokens = 8192,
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
        Assert.Equal(8192, settings.MaxTokens);
        Assert.Equal(0, settings.BasaltResidentBudgetGb);
        Assert.Equal(60, settings.AgentTaskTimeLimitSeconds);
    }

    [Fact]
    public void AppSettings_Defaults_Use32KContextAnd8KMaxTokens()
    {
        var settings = new AppSettings();

        Assert.Equal(32768, settings.ContextSize);
        Assert.Equal(8192, settings.MaxTokens);
        Assert.Equal([8192, 16384, 32768, 65536, 131072, 262144], AppSettings.SelectableContextOptions);
        Assert.Equal([1024, 2048, 4096, 8192, 16384], AppSettings.SelectableMaxTokensOptions);
    }

    [Theory]
    [InlineData(511, 8192)]
    [InlineData(1, 8192)]
    [InlineData(0, 8192)]
    [InlineData(-100, 8192)]
    [InlineData(512, 8192)]
    [InlineData(4096, 8192)]
    [InlineData(8192, 8192)]
    [InlineData(12000, 8192)]
    [InlineData(12288, 8192)]
    [InlineData(12289, 16384)]
    [InlineData(16384, 16384)]
    [InlineData(32768, 32768)]
    [InlineData(50000, 65536)]
    [InlineData(65536, 65536)]
    [InlineData(131072, 131072)]
    [InlineData(196608, 131072)]
    [InlineData(200000, 262144)]
    [InlineData(262144, 262144)]
    [InlineData(1_000_000, 262144)]
    public void Normalize_ContextSize_SnapsToSelectableOptions(int input, int expected)
    {
        var settings = ValidSettings();
        settings.ContextSize = input;

        var changed = SettingsService.NormalizeNumericSettings(settings);

        Assert.Equal(expected, settings.ContextSize);
        Assert.Equal(input != expected, changed);
        Assert.False(SettingsService.NormalizeNumericSettings(settings));
    }

    [Theory]
    [InlineData(0, 1024)]
    [InlineData(-2, 1024)]
    [InlineData(-100, 1024)]
    [InlineData(-1, 16384)]
    [InlineData(1, 1024)]
    [InlineData(512, 1024)]
    [InlineData(1024, 1024)]
    [InlineData(1500, 1024)]
    [InlineData(2048, 2048)]
    [InlineData(3072, 2048)]
    [InlineData(4096, 4096)]
    [InlineData(6144, 4096)]
    [InlineData(8192, 8192)]
    [InlineData(12288, 8192)]
    [InlineData(16384, 16384)]
    [InlineData(65536, 16384)]
    public void Normalize_MaxTokens_SnapsToSelectableOptions(int input, int expected)
    {
        var settings = ValidSettings();
        settings.MaxTokens = input;

        var changed = SettingsService.NormalizeNumericSettings(settings);

        Assert.Equal(expected, settings.MaxTokens);
        Assert.Equal(input != expected, changed);
        Assert.False(SettingsService.NormalizeNumericSettings(settings));
    }

    [Theory]
    [InlineData("int8", "int8", false)]
    [InlineData("nvfp4", "nvfp4", false)]
    [InlineData("NVFP4", "nvfp4", true)]
    [InlineData(" nvfp4 ", "nvfp4", true)]
    [InlineData("bad", "int8", true)]
    [InlineData("", "int8", true)]
    [InlineData(null, "int8", true)]
    public void Normalize_BasaltKvFormat_AllowsInt8AndNvfp4Only(string? input, string expected, bool expectChanged)
    {
        var settings = ValidSettings();
        settings.BasaltKvFormat = input!;

        var changed = SettingsService.NormalizeBasaltKvFormat(settings);

        Assert.Equal(expected, settings.BasaltKvFormat);
        Assert.Equal(expectChanged, changed);
        Assert.False(SettingsService.NormalizeBasaltKvFormat(settings));
    }

    [Fact]
    public void DefaultSystemPrompt_UsesNewWordingAndMigratesOldStockPrompts()
    {
        Assert.Equal(
            "You are a helpful assistant on the user's Windows PC with live web search. Answer briefly, directly, and say if you're unsure.\n\n" +
            "Output clean plain text only\u2014never use Markdown (no *, #, `, or tables), even if sources do. Use normal capitalization.\n\n" +
            "Formatting:\n" +
            "- Lead with the answer in 1\u20132 short sentences. Use no lists or headings for simple questions.\n" +
            "- Separate short paragraphs with a blank line.\n" +
            "- Put group headings on their own line ending with a colon.\n" +
            "- Use \"- \" for lists and \"1. \" for ordered steps. Avoid deep nesting.\n" +
            "- Format settings or terms as \"Name: explanation\".",
            AppSettings.DefaultSystemPrompt);
        Assert.Equal(AppSettings.DefaultSystemPrompt, new AppSettings().SystemPrompt);

        var migrated = ValidSettings();
        migrated.SystemPrompt = AppSettings.PreviousPlainTextSystemPrompt;
        Assert.True(migrated.SystemPromptIsDefault);
        migrated.SystemPrompt = AppSettings.LegacyBrevitySystemPromptOnline;
        Assert.True(migrated.SystemPromptIsDefault);
        migrated.SystemPrompt = AppSettings.LegacyBrevitySystemPromptOffline;
        Assert.True(migrated.SystemPromptIsDefault);
        migrated.SystemPrompt = AppSettings.PriorBriefSystemPromptOnline;
        Assert.True(migrated.SystemPromptIsDefault);
        migrated.SystemPrompt = AppSettings.PriorBriefSystemPromptOffline;
        Assert.True(migrated.SystemPromptIsDefault);
        migrated.SystemPrompt = AppSettings.LegacyDetailedSystemPromptOnline;
        Assert.True(migrated.SystemPromptIsDefault);
        migrated.SystemPrompt = AppSettings.LegacyDetailedSystemPromptOffline;
        Assert.True(migrated.SystemPromptIsDefault);
        migrated.SystemPrompt = AppSettings.PriorDefaultSystemPromptOnline;
        Assert.True(migrated.SystemPromptIsDefault);
        migrated.SystemPrompt = AppSettings.PriorDefaultSystemPromptOffline;
        Assert.True(migrated.SystemPromptIsDefault);
        migrated.SystemPrompt = AppSettings.LegacySystemPrompt;
        Assert.True(migrated.SystemPromptIsDefault);
        migrated.SystemPrompt = AppSettings.PreviousDefaultSystemPromptOnline;
        Assert.True(migrated.SystemPromptIsDefault);
        migrated.SystemPrompt = AppSettings.PreviousDefaultSystemPromptOffline;
        Assert.True(migrated.SystemPromptIsDefault);

        migrated.SystemPrompt = "My own custom prompt.";
        Assert.False(migrated.SystemPromptIsDefault);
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
    public void EnginesFolder_Default_IsEnginesNextToRuntime()
    {
        Assert.Equal("Engines", SettingsService.DefaultEnginesFolderName);

        var expected = SettingsService.ResolveRuntimePath(SettingsService.DefaultEnginesFolderName);
        Assert.Equal(expected, SettingsService.ResolveFolderForLoad(null, SettingsService.DefaultEnginesFolderName));
        Assert.Equal("Engines", SettingsService.ToStoredPath(expected));
        Assert.Equal("Engines", SettingsService.DisplayPath(expected));
    }

    [Fact]
    public void ModelsFolder_Default_IsModelsNextToRuntime()
    {
        Assert.Equal("Models", SettingsService.DefaultModelsFolderName);

        var expected = SettingsService.ResolveRuntimePath(SettingsService.DefaultModelsFolderName);
        Assert.Equal(expected, SettingsService.ResolveFolderForLoad(null, SettingsService.DefaultModelsFolderName));
        Assert.Equal("Models", SettingsService.ToStoredPath(expected));
        Assert.Equal("Models", SettingsService.DisplayPath(expected));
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
            var exeBytes = new byte[128];
            exeBytes[0] = (byte)'M';
            exeBytes[1] = (byte)'Z';
            File.WriteAllBytes(llamaExe, exeBytes);

            var settings = new AppSettings
            {
                BasaltExePath = "C:\\bad\0basalt.exe",
                ModelsFolder = "C:\\bad\0models",
                LastModelPath = "C:\\bad\0model.basalt",
                LlamaExePath = llamaExe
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
