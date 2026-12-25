using System;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class WindowChangeDetectionTests
{
    [Theory]
    [InlineData(0.003, true, true)]
    [InlineData(0.003, false, false)]
    [InlineData(0.006, true, true)]
    [InlineData(0.006, false, true)]
    [InlineData(0.002, true, false)]
    [InlineData(0.005, false, false)]
    public void IsSignificantChange_RespectsScopedThreshold(double fraction, bool windowScoped, bool expected)
    {
        Assert.Equal(expected, PcTools.IsSignificantChange(fraction, windowScoped));
    }

    [Fact]
    public void ChangeFraction_TwoChangedPixelsOfHundred_IsPointZeroTwo()
    {
        const int width = 10;
        const int height = 10;
        const int stride = 40;
        var first = new byte[stride * height];
        var second = new byte[stride * height];
        for (var i = 0; i < first.Length; i++) first[i] = 100;
        Array.Copy(first, second, first.Length);

        // Change two pixels (4 bytes each) by a large amount.
        for (var pixel = 0; pixel < 2; pixel++)
        {
            var offset = pixel * 4;
            second[offset] = 255;
            second[offset + 1] = 255;
            second[offset + 2] = 255;
        }

        var a = new PcTools.ScreenFingerprint(first, stride, width, height);
        var b = new PcTools.ScreenFingerprint(second, stride, width, height);
        Assert.Equal(0.02, a.ChangeFraction(b), 9);
    }

    [Fact]
    public void FormatWindowChangeNote_PositiveFraction_ReportsPercent()
    {
        Assert.Equal(" Changed 1.2% of the window's pixels.",
            PcTools.FormatWindowChangeNote(0.012, true));
    }

    [Fact]
    public void FormatWindowChangeNote_ZeroFractionNoChange_ReportsHint()
    {
        var note = PcTools.FormatWindowChangeNote(0, false);
        Assert.Contains("did not visibly change", note);
        Assert.Contains("crop_*", note);
    }

    [Fact]
    public void FormatWindowChangeNote_NullFraction_IsEmpty()
    {
        Assert.Equal("", PcTools.FormatWindowChangeNote(null, null));
    }

    [Fact]
    public void SettlePollResult_ChangedFraction_DefaultsToNull()
    {
        var result = new PcTools.SettlePollResult(
            TimeSpan.Zero, false, null, false, null, default, 0);
        Assert.Null(result.ChangedFraction);
    }
}
