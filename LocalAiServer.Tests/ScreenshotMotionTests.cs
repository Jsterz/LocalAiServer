using System.Text.Json;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public class ScreenshotMotionTests
{
    [Fact]
    public void NormalizeMotionSeconds_ClampsAndDisables()
    {
        Assert.Equal(0.0, PcTools.NormalizeMotionSeconds(0));
        Assert.Equal(0.0, PcTools.NormalizeMotionSeconds(double.NaN));
        Assert.Equal(0.0, PcTools.NormalizeMotionSeconds(-2));
        Assert.Equal(0.5, PcTools.NormalizeMotionSeconds(0.1));
        Assert.Equal(5.0, PcTools.NormalizeMotionSeconds(10));
        Assert.Equal(1.5, PcTools.NormalizeMotionSeconds(1.54));
        Assert.Equal(1.6, PcTools.NormalizeMotionSeconds(1.56));
    }

    [Fact]
    public void FormatMotionVerdict_ClassifiesPlaybackStates()
    {
        var playing = PcTools.FormatMotionVerdict(0.05, 1.5);
        Assert.Contains("Motion: 5.0% of pixels changed in 1.5s", playing);
        Assert.Contains("visibly changing", playing);

        var settling = PcTools.FormatMotionVerdict(0.005, 2);
        Assert.Contains("0.5% of pixels changed in 2.0s", settling);
        Assert.Contains("slight visible change", settling);

        var still = PcTools.FormatMotionVerdict(0.0, 1);
        Assert.Contains("0.0% of pixels changed in 1.0s", still);
        Assert.Contains("static", still);

        var half = PcTools.FormatMotionVerdict(0.5, 2.5);
        Assert.Contains("50.0%", half);
        Assert.Contains("2.5s", half);
    }

    [Fact]
    public void ScreenshotTool_AdvertisesMotionSeconds()
    {
        using var document = JsonDocument.Parse(ChatClient.ToolContractsJsonForTests());
        JsonElement? screenshotFunction = null;

        void Find(JsonElement element)
        {
            if (screenshotFunction is not null) return;
            if (element.ValueKind == JsonValueKind.Object)
            {
                if (element.TryGetProperty("function", out var fn) &&
                    fn.ValueKind == JsonValueKind.Object &&
                    fn.TryGetProperty("name", out var name) &&
                    name.ValueKind == JsonValueKind.String &&
                    name.GetString() == "screenshot")
                {
                    screenshotFunction = fn;
                    return;
                }

                foreach (var property in element.EnumerateObject())
                {
                    Find(property.Value);
                    if (screenshotFunction is not null) return;
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    Find(item);
                    if (screenshotFunction is not null) return;
                }
            }
        }

        Find(document.RootElement);
        Assert.NotNull(screenshotFunction);
        var motion = screenshotFunction!.Value
            .GetProperty("parameters")
            .GetProperty("properties")
            .GetProperty("motion_seconds");
        Assert.Equal("number", motion.GetProperty("type").GetString());
        Assert.Contains("motion", motion.GetProperty("description").GetString()!.ToLowerInvariant());
    }
}
