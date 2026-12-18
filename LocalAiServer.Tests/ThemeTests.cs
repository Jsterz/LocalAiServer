using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class ThemeTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string MainWindowCode = File.ReadAllText(Path.Combine(RepoRoot, "MainWindow.xaml.cs"));
    private static readonly XDocument MainWindowXaml = XDocument.Load(Path.Combine(RepoRoot, "MainWindow.xaml"));

    [Fact]
    public void Catalog_ExposesDefaultAndAllReferenceThemes_InOrder()
    {
        Assert.Equal(
            new[]
            {
                "Default", "OLED", "Midnight", "Light", "Nordic", "Monochrome",
                "Contrast", "Cobalt", "Crimson", "Botanical", "Solar", "Espresso",
                "Sepia", "Amethyst", "Citrus", "Lagoon", "Cyberpunk"
            },
            ThemeCatalog.ThemeNames);
        Assert.Equal("Default", ThemeCatalog.Default.Name);
        Assert.Equal("Default", new AppSettings().Theme);
    }

    [Fact]
    public void DefaultPalette_MatchesOriginalAppPalette()
    {
        var brushes = ThemeCatalog.Default.Brushes;

        Assert.Equal("#0A0A0A", brushes["BgBrush"]);
        Assert.Equal("#1A1A1A", brushes["CardBrush"]);
        Assert.Equal("#242424", brushes["CardSurfaceBrush"]);
        Assert.Equal("#2B2B2B", brushes["BorderBrush"]);
        Assert.Equal("#FFFFFF", brushes["TextBrush"]);
        Assert.Equal("#D2D2D2", brushes["MutedBrush"]);
        Assert.Equal("#EDEDED", brushes["AccentBrush"]);
        Assert.Equal("#111111", brushes["AccentForegroundBrush"]);
        Assert.Equal("#2F80ED", brushes["Accent2Brush"]);
    }

    [Theory]
    [InlineData("OLED", true, "#000000", "#1C1C1E", "#FFFFFF", "#8E8E93", "#0A84FF", "#0A84FF")]
    [InlineData("Midnight", true, "#0F172A", "#1E293B", "#F8FAFC", "#94A3B8", "#38BDF8", "#38BDF8")]
    [InlineData("Light", false, "#FFFFFF", "#F3F4F6", "#111827", "#6B7280", "#2563EB", "#2563EB")]
    [InlineData("Nordic", false, "#ECEFF4", "#E5E9F0", "#2E3440", "#4C566A", "#88C0D0", "#88C0D0")]
    [InlineData("Monochrome", false, "#FFFFFF", "#FAFAFA", "#000000", "#D4D4D8", "#000000", "#000000")]
    [InlineData("Contrast", true, "#000000", "#000000", "#FFFFFF", "#FFFFFF", "#FFD60A", "#FFD60A")]
    [InlineData("Cobalt", false, "#EFF6FF", "#FFFFFF", "#172554", "#64748B", "#2563EB", "#2563EB")]
    [InlineData("Crimson", false, "#FEFFF0", "#FFFFFF", "#450A0A", "#9F8F8F", "#DC2626", "#DC2626")]
    [InlineData("Botanical", false, "#F4F7F5", "#FFFFFF", "#1A2E22", "#6B7F73", "#2E7D32", "#2E7D32")]
    [InlineData("Solar", false, "#FECEC8", "#FFFFFF", "#422006", "#A66207", "#EAB308", "#EAB308")]
    [InlineData("Espresso", false, "#F7F3EE", "#EDE4D8", "#2C2825", "#8C8275", "#78350F", "#78350F")]
    [InlineData("Sepia", false, "#FAF8F5", "#F0ECE1", "#2C2825", "#8C8275", "#D97706", "#D97706")]
    [InlineData("Amethyst", false, "#F5F3FF", "#FFFFFF", "#2E1065", "#7C3AED", "#B85CE6", "#B85CE6")]
    [InlineData("Citrus", false, "#FFF7ED", "#FFFFFF", "#431407", "#9A3412", "#EA580C", "#EA580C")]
    [InlineData("Lagoon", false, "#F0FDFA", "#FFFFFF", "#042F2E", "#5F8D8B", "#0D9488", "#0D9488")]
    [InlineData("Cyberpunk", true, "#0D0221", "#190B36", "#F2E9E4", "#7B6D8D", "#FF2A85", "#05D9E8")]
    public void Palette_MatchesReferenceTable(
        string name,
        bool isDark,
        string background,
        string surface,
        string text,
        string muted,
        string accent,
        string accent2)
    {
        var palette = ThemeCatalog.Get(name);

        Assert.Equal(name, palette.Name);
        Assert.Equal(isDark, palette.IsDark);
        Assert.Equal(background, palette.Brushes["BgBrush"]);
        Assert.Equal(background, palette.Brushes["SidebarBrush"]);
        Assert.Equal(surface, palette.Brushes["CardBrush"]);
        Assert.Equal(surface, palette.Brushes["CardSurfaceBrush"]);
        Assert.Equal(text, palette.Brushes["TextBrush"]);
        Assert.Equal(muted, palette.Brushes["MutedBrush"]);
        Assert.Equal(muted, palette.Brushes["BorderBrush"]);
        Assert.Equal(muted, palette.Brushes["LabelBrush"]);
        Assert.Equal(accent, palette.Brushes["AccentBrush"]);
        Assert.Equal(accent2, palette.Brushes["Accent2Brush"]);
    }

    [Theory]
    [InlineData(null, "Default")]
    [InlineData("", "Default")]
    [InlineData("NotATheme", "Default")]
    [InlineData("oled", "OLED")]
    [InlineData("  Nordic ", "Nordic")]
    public void Normalize_ReturnsCanonicalName_OrDefault(string? input, string expected)
    {
        Assert.Equal(expected, ThemeCatalog.Normalize(input));
    }

    [Fact]
    public void Settings_RoundTripTheme()
    {
        var original = new AppSettings { Theme = "Cyberpunk" };
        var json = JsonSerializer.Serialize(original);
        var loaded = JsonSerializer.Deserialize<AppSettings>(json);

        Assert.NotNull(loaded);
        Assert.Equal("Cyberpunk", loaded!.Theme);
    }

    [Fact]
    public void MainWindow_ExposesThemeComboBelowQuickChatHotkey_AndPersistsSelection()
    {
        var combo = MainWindowXaml.Descendants()
            .FirstOrDefault(element => (string?)element.Attribute(Xaml + "Name") == "ThemeCombo");
        Assert.NotNull(combo);
        Assert.Equal("ThemeCombo_SelectionChanged", (string?)combo!.Attribute("SelectionChanged"));

        var hotkeyButton = MainWindowXaml.Descendants()
            .FirstOrDefault(element => (string?)element.Attribute(Xaml + "Name") == "QuickChatHotkeyBtn");
        Assert.NotNull(hotkeyButton);
        var elements = MainWindowXaml.Descendants().ToList();
        Assert.True(elements.IndexOf(hotkeyButton!) < elements.IndexOf(combo));

        Assert.Contains("ThemeCombo_SelectionChanged", MainWindowCode);
        Assert.Contains("settings.Theme = themeName;", MainWindowCode);
        Assert.Contains("ThemeManager.Apply(themeName);", MainWindowCode);
        Assert.Contains("settings.Theme = defaults.Theme;", MainWindowCode);
        Assert.Contains("ThemeManager.Apply(settings.Theme);", MainWindowCode);
    }

    [Fact]
    public void AppXaml_ThemeBrushesAreReferencedDynamically()
    {
        var appXaml = File.ReadAllText(Path.Combine(RepoRoot, "App.xaml"));
        foreach (var key in new[] { "BgBrush", "CardBrush", "CardSurfaceBrush", "TextBrush", "MutedBrush", "BorderBrush", "AccentBrush", "AccentForegroundBrush" })
        {
            var staticReference = $"StaticResource {key}";
            Assert.DoesNotContain(staticReference, appXaml);
        }
        foreach (var file in Directory.GetFiles(RepoRoot, "*.xaml"))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("{StaticResource BgBrush}", text);
            Assert.DoesNotContain("{StaticResource TextBrush}", text);
            Assert.DoesNotContain("{StaticResource CardBrush}", text);
        }
    }

    private static string FindRepoRoot()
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

        return directory.FullName;
    }
}
