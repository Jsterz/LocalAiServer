using System;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Status panel App usage presentation: the app's own working set (which excludes the
/// separately launched engine process) is gauged against the RAM still free, not total
/// physical RAM.
/// </summary>
public sealed class StatusViewTests
{
    [Fact]
    public void DescribeAppUsage_GaugesAgainstFreeRam()
    {
        const long appBytes = 512L * 1024 * 1024;
        const ulong freeRamBytes = 12UL * 1024 * 1024 * 1024;

        var usage = StatusView.DescribeAppUsage(appBytes, freeRamBytes);

        Assert.NotNull(usage.Fraction);
        Assert.Equal(appBytes / (double)freeRamBytes, usage.Fraction!.Value, 10);
        Assert.Contains("free RAM", usage.Value);
        Assert.Equal("4% of free", usage.Note);
    }

    [Fact]
    public void DescribeAppUsage_AppLargerThanFreeRam_ReportsOverBudgetFraction()
    {
        const long appBytes = 2L * 1024 * 1024 * 1024;
        const ulong freeRamBytes = 1UL * 1024 * 1024 * 1024;

        var usage = StatusView.DescribeAppUsage(appBytes, freeRamBytes);

        Assert.NotNull(usage.Fraction);
        Assert.Equal(2.0, usage.Fraction!.Value, 10);
        Assert.Equal("200% of free", usage.Note);
    }

    [Theory]
    [InlineData(0, 12UL * 1024 * 1024 * 1024)]
    [InlineData(512L * 1024 * 1024, 0)]
    public void DescribeAppUsage_MissingData_IsNotAvailable(long appBytes, ulong freeRamBytes)
    {
        var usage = StatusView.DescribeAppUsage(appBytes, freeRamBytes);

        Assert.Equal("not available", usage.Value);
        Assert.Null(usage.Note);
        Assert.Null(usage.Fraction);
    }
}
