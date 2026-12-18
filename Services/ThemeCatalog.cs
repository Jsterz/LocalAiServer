using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace LocalAiServer.Services;

/// <summary>A named colour palette: the semantic brush keys used by App.xaml and the code-behind.</summary>
public sealed class ThemePalette
{
    public ThemePalette(string name, bool isDark, IReadOnlyDictionary<string, string> brushes)
    {
        Name = name;
        IsDark = isDark;
        Brushes = brushes;
    }

    public string Name { get; }

    /// <summary>True for dark themes (dark title bar, light text on dark surfaces).</summary>
    public bool IsDark { get; }

    /// <summary>Maps a resource key (e.g. "BgBrush") to its #RRGGBB colour.</summary>
    public IReadOnlyDictionary<string, string> Brushes { get; }
}

/// <summary>
/// The built-in colour themes shown in Settings -> General -> Theme. Default keeps the
/// original dark monochrome palette; the others follow the palette reference table
/// (background, surface/cards, primary text, muted text/borders, primary accent(s)).
/// </summary>
public static class ThemeCatalog
{
    public const string DefaultName = "Default";

    private static readonly ThemePalette[] ThemeList =
    [
        BuildDefault(),
        Build("OLED", isDark: true, background: "#000000", surface: "#1C1C1E", text: "#FFFFFF", muted: "#8E8E93", accent: "#0A84FF"),
        Build("Midnight", isDark: true, background: "#0F172A", surface: "#1E293B", text: "#F8FAFC", muted: "#94A3B8", accent: "#38BDF8"),
        Build("Light", isDark: false, background: "#FFFFFF", surface: "#F3F4F6", text: "#111827", muted: "#6B7280", accent: "#2563EB"),
        Build("Nordic", isDark: false, background: "#ECEFF4", surface: "#E5E9F0", text: "#2E3440", muted: "#4C566A", accent: "#88C0D0"),
        Build("Monochrome", isDark: false, background: "#FFFFFF", surface: "#FAFAFA", text: "#000000", muted: "#D4D4D8", accent: "#000000"),
        Build("Contrast", isDark: true, background: "#000000", surface: "#000000", text: "#FFFFFF", muted: "#FFFFFF", accent: "#FFD60A",
            danger: "#FF5555", success: "#00E676", warning: "#FFA726", border: "#FFFFFF"),
        Build("Cobalt", isDark: false, background: "#EFF6FF", surface: "#FFFFFF", text: "#172554", muted: "#64748B", accent: "#2563EB"),
        Build("Crimson", isDark: false, background: "#FEFFF0", surface: "#FFFFFF", text: "#450A0A", muted: "#9F8F8F", accent: "#DC2626"),
        Build("Botanical", isDark: false, background: "#F4F7F5", surface: "#FFFFFF", text: "#1A2E22", muted: "#6B7F73", accent: "#2E7D32"),
        Build("Solar", isDark: false, background: "#FECEC8", surface: "#FFFFFF", text: "#422006", muted: "#A66207", accent: "#EAB308"),
        Build("Espresso", isDark: false, background: "#F7F3EE", surface: "#EDE4D8", text: "#2C2825", muted: "#8C8275", accent: "#78350F"),
        Build("Sepia", isDark: false, background: "#FAF8F5", surface: "#F0ECE1", text: "#2C2825", muted: "#8C8275", accent: "#D97706"),
        Build("Amethyst", isDark: false, background: "#F5F3FF", surface: "#FFFFFF", text: "#2E1065", muted: "#7C3AED", accent: "#B85CE6"),
        Build("Citrus", isDark: false, background: "#FFF7ED", surface: "#FFFFFF", text: "#431407", muted: "#9A3412", accent: "#EA580C"),
        Build("Lagoon", isDark: false, background: "#F0FDFA", surface: "#FFFFFF", text: "#042F2E", muted: "#5F8D8B", accent: "#0D9488"),
        Build("Cyberpunk", isDark: true, background: "#0D0221", surface: "#190B36", text: "#F2E9E4", muted: "#7B6D8D", accent: "#FF2A85", accent2: "#05D9E8",
            danger: "#FF4D6D", success: "#00F5A0", warning: "#FFB020")
    ];

    private static readonly string[] Names = ThemeList.Select(theme => theme.Name).ToArray();

    public static IReadOnlyList<ThemePalette> Themes => ThemeList;

    public static IReadOnlyList<string> ThemeNames => Names;

    public static ThemePalette Default => ThemeList[0];

    /// <summary>Returns the canonical theme name, falling back to Default for empty/unknown values.</summary>
    public static string Normalize(string? name)
    {
        var trimmed = (name ?? "").Trim();
        foreach (var theme in ThemeList)
        {
            if (string.Equals(theme.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return theme.Name;
            }
        }

        return DefaultName;
    }

    public static ThemePalette Get(string? name)
    {
        var normalized = Normalize(name);
        return ThemeList.First(theme => string.Equals(theme.Name, normalized, StringComparison.Ordinal));
    }

    private static ThemePalette BuildDefault()
    {
        var colors = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["BgBrush"] = "#0A0A0A",
            ["SidebarBrush"] = "#0A0A0A",
            ["CardBrush"] = "#1A1A1A",
            ["CardSurfaceBrush"] = "#242424",
            ["CardHoverBrush"] = "#242424",
            ["BorderBrush"] = "#2B2B2B",
            ["TextBrush"] = "#FFFFFF",
            ["MutedBrush"] = "#D2D2D2",
            ["ComboPopupBrush"] = "#141414",
            ["ComboHoverBrush"] = "#333333",
            ["ComboSelectedBrush"] = "#4D4D4D",
            ["InputBorderBrush"] = "#3F3F3F",
            ["LabelBrush"] = "#9E9E9E",
            ["AccentBrush"] = "#EDEDED",
            ["AccentForegroundBrush"] = "#111111",
            ["Accent2Brush"] = "#2F80ED",
            ["SelectionBrush"] = "#4D4D4D",
            ["UserBubbleBrush"] = "#2E2E2E",
            ["DangerBrush"] = "#E5484D",
            ["SuccessBrush"] = "#3DD68C",
            ["WarningBrush"] = "#F5A623",
            ["ErrorBubbleBrush"] = "#2E1215",
            ["ErrorBorderBrush"] = "#6E2A30",
            ["InputBackgroundBrush"] = "#000000",
            ["ScrollbarThumbBrush"] = "#3A3A3A",
            ["ToggleTrackBrush"] = "#3A3A3A",
            ["ToggleKnobBrush"] = "#FFFFFF",
            ["ToggleOnBrush"] = "#2F80ED",
            ["ToggleKnobOnBrush"] = "#FFFFFF",
            ["LogBackgroundBrush"] = "#0C0C0C",
            ["LogTextBrush"] = "#D9D9D9",
            ["ChatHeaderBrush"] = "#B5B5B5",
            ["ImageThumbnailBrush"] = "#131313",
            ["WarningBannerBrush"] = "#2A2100",
            ["WarningBannerBorderBrush"] = "#7A5C14",
            ["WarningBannerTextBrush"] = "#E8B93E",
            ["SuccessPillBrush"] = "#14351F",
            ["WarningPillBrush"] = "#3A2E12",
            ["ErrorPillBrush"] = "#3A1F24",
            ["NeutralPillBrush"] = "#2B2B2B",
            ["BadgeBrush"] = "#2E2E2E",
            ["InfoBannerBrush"] = "#1B2A3A",
            ["InfoBannerBorderBrush"] = "#33506E",
            ["InfoBannerTextBrush"] = "#7FB3E8",
            ["StepBadgeBrush"] = "#4B3F72",
            ["StepBadgeForegroundBrush"] = "#FFFFFF",
            ["HoverOverlayBrush"] = "#FFFFFF",
            ["MeterBrush"] = "#EDEDED",
            ["MeterTrackBrush"] = "#444444",
            ["LinkBrush"] = "#FFFFFF",
            ["TabInactiveBrush"] = "#1F1F1F",
            ["TabSettingsBrush"] = "#2F2F33",
            ["TabSettingsBorderBrush"] = "#5A5A62",
            ["TabStatusBrush"] = "#1B2A38",
            ["TabStatusBorderBrush"] = "#2F5F8F",
            ["TabAboutBrush"] = "#2B243F",
            ["TabAboutBorderBrush"] = "#4B3F72"
        };

        return new ThemePalette(DefaultName, isDark: true, colors);
    }

    private static ThemePalette Build(
        string name,
        bool isDark,
        string background,
        string surface,
        string text,
        string muted,
        string accent,
        string? accent2 = null,
        string? danger = null,
        string? success = null,
        string? warning = null,
        string? border = null)
    {
        accent2 ??= accent;
        danger ??= isDark ? "#F87171" : "#DC2626";
        success ??= isDark ? "#3DD68C" : "#15803D";
        warning ??= isDark ? "#F5A623" : "#B45309";

        var accentForeground = ChooseContrastText(accent);
        var accent2Foreground = ChooseContrastText(accent2);
        var borderColor = border ?? muted;
        var inputBorder = Blend(surface, muted, isDark ? 0.70 : 0.70);
        var cardHover = Blend(surface, text, isDark ? 0.07 : 0.05);
        var inputBackground = isDark ? Blend(background, "#000000", 0.35) : Blend(background, surface, 0.35);
        var comboPopup = isDark ? Blend(surface, background, 0.35) : surface;
        var comboHover = Blend(surface, text, isDark ? 0.08 : 0.06);
        var comboSelected = Blend(surface, accent, isDark ? 0.28 : 0.18);
        var selection = Blend(surface, accent, isDark ? 0.40 : 0.25);
        var userBubble = Blend(surface, accent, isDark ? 0.14 : 0.10);
        var errorBubble = Blend(surface, danger, isDark ? 0.16 : 0.10);
        var errorBorder = Blend(surface, danger, isDark ? 0.55 : 0.45);
        var toggleTrack = Blend(surface, muted, isDark ? 0.35 : 0.45);
        var toggleKnob = ChooseContrastText(toggleTrack);
        var logBackground = isDark ? Blend(background, surface, 0.35) : Blend(background, surface, 0.50);
        var logText = Blend(text, muted, 0.25);
        var chatHeader = Blend(text, muted, 0.45);
        var imageThumbnail = Blend(background, surface, 0.55);
        var warningBanner = Blend(surface, warning, isDark ? 0.15 : 0.10);
        var warningBannerBorder = Blend(surface, warning, isDark ? 0.50 : 0.40);
        var warningBannerText = warning;
        var successPill = Blend(surface, success, isDark ? 0.20 : 0.14);
        var warningPill = Blend(surface, warning, isDark ? 0.18 : 0.14);
        var errorPill = Blend(surface, danger, isDark ? 0.18 : 0.12);
        var neutralPill = Blend(surface, muted, isDark ? 0.25 : 0.18);
        var badge = Blend(surface, text, isDark ? 0.08 : 0.06);
        var infoBanner = Blend(surface, accent, isDark ? 0.18 : 0.08);
        var infoBannerBorder = Blend(surface, accent, isDark ? 0.45 : 0.30);
        var infoBannerText = isDark ? Blend(accent, text, 0.20) : Blend(accent, text, 0.35);
        var meterTrack = Blend(surface, muted, 0.22);
        var scrollbarThumb = Blend(surface, muted, isDark ? 0.45 : 0.40);
        var tabInactive = Blend(surface, background, 0.20);
        var tabSettings = Blend(surface, text, isDark ? 0.14 : 0.08);
        var tabSettingsBorder = Blend(surface, text, isDark ? 0.35 : 0.22);
        var tabStatus = Blend(surface, "#2563EB", isDark ? 0.25 : 0.12);
        var tabStatusBorder = Blend(surface, "#2563EB", isDark ? 0.50 : 0.40);
        var tabAbout = Blend(surface, "#7C3AED", isDark ? 0.25 : 0.12);
        var tabAboutBorder = Blend(surface, "#7C3AED", isDark ? 0.50 : 0.40);

        var colors = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["BgBrush"] = Hex(background),
            ["SidebarBrush"] = Hex(background),
            ["CardBrush"] = Hex(surface),
            ["CardSurfaceBrush"] = Hex(surface),
            ["CardHoverBrush"] = cardHover,
            ["BorderBrush"] = Hex(borderColor),
            ["TextBrush"] = Hex(text),
            ["MutedBrush"] = Hex(muted),
            ["ComboPopupBrush"] = comboPopup,
            ["ComboHoverBrush"] = comboHover,
            ["ComboSelectedBrush"] = comboSelected,
            ["InputBorderBrush"] = inputBorder,
            ["LabelBrush"] = Hex(muted),
            ["AccentBrush"] = Hex(accent),
            ["AccentForegroundBrush"] = accentForeground,
            ["Accent2Brush"] = Hex(accent2),
            ["SelectionBrush"] = selection,
            ["UserBubbleBrush"] = userBubble,
            ["DangerBrush"] = Hex(danger),
            ["SuccessBrush"] = Hex(success),
            ["WarningBrush"] = Hex(warning),
            ["ErrorBubbleBrush"] = errorBubble,
            ["ErrorBorderBrush"] = errorBorder,
            ["InputBackgroundBrush"] = inputBackground,
            ["ScrollbarThumbBrush"] = scrollbarThumb,
            ["ToggleTrackBrush"] = toggleTrack,
            ["ToggleKnobBrush"] = toggleKnob,
            ["ToggleOnBrush"] = Hex(accent2),
            ["ToggleKnobOnBrush"] = accent2Foreground,
            ["LogBackgroundBrush"] = logBackground,
            ["LogTextBrush"] = logText,
            ["ChatHeaderBrush"] = chatHeader,
            ["ImageThumbnailBrush"] = imageThumbnail,
            ["WarningBannerBrush"] = warningBanner,
            ["WarningBannerBorderBrush"] = warningBannerBorder,
            ["WarningBannerTextBrush"] = warningBannerText,
            ["SuccessPillBrush"] = successPill,
            ["WarningPillBrush"] = warningPill,
            ["ErrorPillBrush"] = errorPill,
            ["NeutralPillBrush"] = neutralPill,
            ["BadgeBrush"] = badge,
            ["InfoBannerBrush"] = infoBanner,
            ["InfoBannerBorderBrush"] = infoBannerBorder,
            ["InfoBannerTextBrush"] = infoBannerText,
            ["StepBadgeBrush"] = Hex(accent),
            ["StepBadgeForegroundBrush"] = accentForeground,
            ["HoverOverlayBrush"] = isDark ? "#FFFFFF" : "#000000",
            ["MeterBrush"] = Hex(accent),
            ["MeterTrackBrush"] = meterTrack,
            ["LinkBrush"] = Hex(accent),
            ["TabInactiveBrush"] = tabInactive,
            ["TabSettingsBrush"] = tabSettings,
            ["TabSettingsBorderBrush"] = tabSettingsBorder,
            ["TabStatusBrush"] = tabStatus,
            ["TabStatusBorderBrush"] = tabStatusBorder,
            ["TabAboutBrush"] = tabAbout,
            ["TabAboutBorderBrush"] = tabAboutBorder
        };

        return new ThemePalette(name, isDark, colors);
    }

    private static string Hex(string value)
    {
        var rgb = Parse(value);
        return $"#{rgb.R:X2}{rgb.G:X2}{rgb.B:X2}";
    }

    private static string Blend(string first, string second, double amount)
    {
        var a = Parse(first);
        var b = Parse(second);
        amount = Math.Clamp(amount, 0, 1);
        byte Mix(byte x, byte y) => (byte)Math.Round(x + (y - x) * amount, MidpointRounding.AwayFromZero);
        return $"#{Mix(a.R, b.R):X2}{Mix(a.G, b.G):X2}{Mix(a.B, b.B):X2}";
    }

    private static string ChooseContrastText(string background)
    {
        var luminance = RelativeLuminance(Parse(background));
        var whiteContrast = 1.05 / (luminance + 0.05);
        var darkContrast = (luminance + 0.05) / (RelativeLuminance(new Rgb(0x11, 0x11, 0x11)) + 0.05);
        return whiteContrast >= darkContrast ? "#FFFFFF" : "#111111";
    }

    private static double RelativeLuminance(Rgb color)
    {
        static double Linear(byte channel)
        {
            var value = channel / 255.0;
            return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }

    private static Rgb Parse(string hex)
    {
        var value = (hex ?? "").Trim().TrimStart('#');
        if (value.Length == 3)
        {
            value = string.Concat(value[0], value[0], value[1], value[1], value[2], value[2]);
        }

        if (value.Length != 6 ||
            !byte.TryParse(value.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) ||
            !byte.TryParse(value.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) ||
            !byte.TryParse(value.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            throw new FormatException($"Invalid theme colour '{hex}'.");
        }

        return new Rgb(r, g, b);
    }

    private readonly record struct Rgb(byte R, byte G, byte B);
}
