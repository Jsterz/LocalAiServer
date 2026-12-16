using System;
using System.Windows.Input;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Tests for the default quick-chat hotkey (<see cref="HotkeyGesture.DefaultGesture"/>),
/// parsing/display including the OemTilde backtick key, round-tripping, and load-time
/// migration of both previous stock defaults while preserving disabled/custom values.
/// </summary>
public sealed class HotkeyGestureTests
{
    [Fact]
    public void DefaultGesture_UsesCanonicalOemTilde_AndMatchesAppSettingsDefault()
    {
        Assert.Equal("Ctrl+Shift+OemTilde", HotkeyGesture.DefaultGesture);
        Assert.Equal(HotkeyGesture.DefaultGesture, new AppSettings().QuickChatHotkey);
    }

    [Fact]
    public void Parse_DefaultGesture_MapsModifiersAndOemTildeKey()
    {
        Assert.True(HotkeyGesture.TryParse(HotkeyGesture.DefaultGesture, out var modifiers, out var key));
        Assert.Equal(ModifierKeys.Control | ModifierKeys.Shift, modifiers);
        Assert.Equal(Key.OemTilde, key);
    }

    [Theory]
    [InlineData("Ctrl+Shift+OemTilde")]
    [InlineData("Ctrl+Shift+`")]
    [InlineData("control+shift+oemtilde")]
    public void Parse_CanonicalAndBacktickAlias_ProduceSameGesture(string gesture)
    {
        Assert.True(HotkeyGesture.TryParse(gesture, out var modifiers, out var key));
        Assert.Equal(ModifierKeys.Control | ModifierKeys.Shift, modifiers);
        Assert.Equal(Key.OemTilde, key);
    }

    [Fact]
    public void Parse_OemTilde_MapsToOem3VirtualKey()
    {
        Assert.Equal(0xC0, KeyInterop.VirtualKeyFromKey(Key.OemTilde));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("OemTilde")]
    [InlineData("Shift+OemTilde")]
    [InlineData("Ctrl+Shift+NotAKey")]
    public void TryParse_InvalidOrUnmodifiedGesture_ReturnsFalse(string? gesture)
    {
        Assert.False(HotkeyGesture.TryParse(gesture, out _, out _));
    }

    [Fact]
    public void FormatDisplay_ShowsBacktickKeycapForOemTilde()
    {
        const ModifierKeys modifiers = ModifierKeys.Control | ModifierKeys.Shift;

        Assert.Equal("Ctrl+Shift+`", HotkeyGesture.FormatDisplay(modifiers, Key.OemTilde));
        Assert.Equal("Ctrl+Shift+OemTilde", HotkeyGesture.Format(modifiers, Key.OemTilde));
        Assert.Equal("Ctrl+Shift+`", HotkeyGesture.DisplayFor(HotkeyGesture.DefaultGesture));
        Assert.Equal("Ctrl+Shift+`", HotkeyGesture.DisplayFor("Ctrl+Shift+`"));
        Assert.Equal("None (disabled)", HotkeyGesture.DisplayFor(""));
    }

    [Fact]
    public void DefaultGesture_RoundTripsThroughDisplayAndStoredForms()
    {
        Assert.True(HotkeyGesture.TryParse(HotkeyGesture.DefaultGesture, out var modifiers, out var key));

        var display = HotkeyGesture.FormatDisplay(modifiers, key);
        Assert.Equal("Ctrl+Shift+`", display);

        Assert.True(HotkeyGesture.TryParse(display, out var reparsedModifiers, out var reparsedKey));
        Assert.Equal(modifiers, reparsedModifiers);
        Assert.Equal(key, reparsedKey);
        Assert.Equal(HotkeyGesture.DefaultGesture, HotkeyGesture.Format(reparsedModifiers, reparsedKey));
        Assert.Equal(display, HotkeyGesture.FormatDisplay(reparsedModifiers, reparsedKey));

        // A hand-edited literal-backtick gesture parses to the same canonical stored form.
        Assert.True(HotkeyGesture.TryParse("Ctrl+Shift+`", out var aliasModifiers, out var aliasKey));
        Assert.Equal(modifiers, aliasModifiers);
        Assert.Equal(key, aliasKey);
        Assert.Equal(HotkeyGesture.DefaultGesture, HotkeyGesture.Format(aliasModifiers, aliasKey));
    }

    [Theory]
    [InlineData("Ctrl+Shift+S")]
    [InlineData("Control+Shift+S")]
    [InlineData("Ctrl+Win+Tab")]
    [InlineData("Ctrl+Windows+Tab")]
    public void NormalizeQuickChatHotkey_LegacyStockDefault_MigratesToCurrentDefault(string legacy)
    {
        var settings = new AppSettings { QuickChatHotkey = legacy };

        Assert.True(SettingsService.NormalizeQuickChatHotkey(settings));
        Assert.Equal(HotkeyGesture.DefaultGesture, settings.QuickChatHotkey);

        // The migrated value is stable across another load.
        Assert.False(SettingsService.NormalizeQuickChatHotkey(settings));
        Assert.Equal(HotkeyGesture.DefaultGesture, settings.QuickChatHotkey);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Ctrl+Alt+K")]
    [InlineData("Ctrl+Shift+A")]
    [InlineData("Ctrl+Shift+OemTilde")]
    [InlineData("Ctrl+Shift+`")]
    public void NormalizeQuickChatHotkey_DisabledOrCustomValue_IsPreserved(string stored)
    {
        var settings = new AppSettings { QuickChatHotkey = stored };

        Assert.False(SettingsService.NormalizeQuickChatHotkey(settings));
        Assert.Equal(stored, settings.QuickChatHotkey);
    }

    [Fact]
    public void NormalizeQuickChatHotkey_MissingOrInvalidValue_FallsBackToDefault()
    {
        var missing = new AppSettings { QuickChatHotkey = null! };
        Assert.True(SettingsService.NormalizeQuickChatHotkey(missing));
        Assert.Equal(HotkeyGesture.DefaultGesture, missing.QuickChatHotkey);

        var invalid = new AppSettings { QuickChatHotkey = "Ctrl+Shift+NotAKey" };
        Assert.True(SettingsService.NormalizeQuickChatHotkey(invalid));
        Assert.Equal(HotkeyGesture.DefaultGesture, invalid.QuickChatHotkey);
    }
}
