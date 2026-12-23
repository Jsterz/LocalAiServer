using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class ScreenshotBlocksTests
{
    private static readonly (int Cols, int Rows)[] ValidGrids =
    {
        (1, 1), (1, 2), (2, 1), (2, 2), (2, 3), (3, 2)
    };

    private static readonly PcTools.ScreenshotCrop?[] FocusCases =
    {
        null,
        new PcTools.ScreenshotCrop(0, 0, 500, 500),
        new PcTools.ScreenshotCrop(250, 150, 500, 750),
        new PcTools.ScreenshotCrop(700, 600, 500, 700),
        new PcTools.ScreenshotCrop(-100, -50, 3000, 4000),
        new PcTools.ScreenshotCrop(0, 0, 1000, 1000)
    };

    private static void AssertCoverage(Rectangle focus, List<PcTools.BlockTile> tiles, string context)
    {
        Assert.True(focus.Width > 0 && focus.Height > 0, $"{context}: focus empty");
        for (var y = focus.Top; y < focus.Bottom; y++)
        {
            var intervals = tiles
                .Where(t => y >= t.ScreenBounds.Top && y < t.ScreenBounds.Bottom)
                .Select(t => (Left: t.ScreenBounds.Left, Right: t.ScreenBounds.Right))
                .OrderBy(i => i.Left)
                .ToList();
            Assert.True(intervals.Count > 0, $"{context}: row {y} has no tiles");
            var coveredTo = focus.Left;
            foreach (var (left, right) in intervals)
            {
                if (left > coveredTo) break;
                if (right > coveredTo) coveredTo = right;
            }
            Assert.True(coveredTo >= focus.Right, $"{context}: row {y} only covered to x={coveredTo} (focus right {focus.Right})");
        }
    }

    [Fact]
    public void Tiling_CoversFocus_ForGridsFocusAndOverlaps()
    {
        var monitors = new[]
        {
            new Rectangle(0, 0, 1920, 1080),
            new Rectangle(-1920, 0, 2560, 1440),
            new Rectangle(120, 80, 1366, 768),
            new Rectangle(10, -40, 120, 90)
        };
        var overlaps = new[] { 0.0, PcTools.DefaultBlockOverlapPercent, 25.0 };

        foreach (var monitor in monitors)
        {
            foreach (var focus in FocusCases)
            {
                foreach (var (cols, rows) in ValidGrids)
                {
                    foreach (var overlap in overlaps)
                    {
                        var context = $"monitor {monitor} focus {focus?.ToString() ?? "null"} grid {cols}x{rows} overlap {overlap}";
                        Assert.True(PcTools.TryPlanScreenshotBlocks(monitor, focus, cols, rows, overlap, PcTools.DefaultMaxBlocks,
                            out var tiles, out var focusBounds, out var error), $"{context}: {error}");

                        Assert.Equal(cols * rows, tiles.Count);
                        Assert.Equal(PcTools.ResolveBlockFocusBounds(monitor, focus), focusBounds);
                        Assert.True(monitor.Contains(focusBounds), $"{context}: focus bounds {focusBounds} outside monitor");
                        Assert.Equal(cols * rows, tiles.Select(t => t.BlockId).Distinct().Count());
                        Assert.Equal(cols * rows, tiles.Select(t => t.ScreenBounds).Distinct().Count());

                        foreach (var tile in tiles)
                        {
                            // Clamped inside the monitor (Rectangle.Contains includes left/top, excludes right/bottom).
                            Assert.True(monitor.Contains(tile.ScreenBounds), $"{context}: tile {tile.BlockId} {tile.ScreenBounds} outside monitor");
                            Assert.True(tile.ScreenBounds.Width > 0 && tile.ScreenBounds.Height > 0, context);
                            // Normalized monitor-relative rect clamped to 0-1000.
                            Assert.InRange(tile.Crop.X, 0, 1000);
                            Assert.InRange(tile.Crop.Y, 0, 1000);
                            Assert.True(tile.Crop.Width > 0 && tile.Crop.Height > 0, context);
                            Assert.True(tile.Crop.X + tile.Crop.Width <= 1000.0001, $"{context}: crop x+w > 1000 ({tile.Crop})");
                            Assert.True(tile.Crop.Y + tile.Crop.Height <= 1000.0001, $"{context}: crop y+h > 1000 ({tile.Crop})");
                        }

                        AssertCoverage(focusBounds, tiles, context);

                        if (overlap > 0)
                        {
                            foreach (var tile in tiles)
                            {
                                var right = tiles.FirstOrDefault(t => t.Row == tile.Row && t.Column == tile.Column + 1);
                                if (right.BlockId is not null)
                                {
                                    Assert.True(tile.ScreenBounds.Right > right.ScreenBounds.Left,
                                        $"{context}: horizontal neighbors {tile.BlockId}/{right.BlockId} do not overlap");
                                }
                                var below = tiles.FirstOrDefault(t => t.Column == tile.Column && t.Row == tile.Row + 1);
                                if (below.BlockId is not null)
                                {
                                    Assert.True(tile.ScreenBounds.Bottom > below.ScreenBounds.Top,
                                        $"{context}: vertical neighbors {tile.BlockId}/{below.BlockId} do not overlap");
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public void Tiling_OverlapIsClampedAtMonitorEdges_AndZeroOverlapStillCovers()
    {
        var monitor = new Rectangle(0, 0, 640, 480);
        Assert.True(PcTools.TryPlanScreenshotBlocks(monitor, new PcTools.ScreenshotCrop(0, 0, 100, 100),
            2, 2, 50, 6, out var edgeTiles, out var edgeFocus, out var error), error);
        foreach (var tile in edgeTiles)
        {
            Assert.True(monitor.Contains(tile.ScreenBounds));
            Assert.True(tile.ScreenBounds.Width < monitor.Width);
            Assert.True(tile.ScreenBounds.Height < monitor.Height);
        }
        AssertCoverage(edgeFocus, edgeTiles, "edge clamp");

        Assert.True(PcTools.TryPlanScreenshotBlocks(monitor, null, 3, 2, 0, 6,
            out var tiles, out var focus, out error), error);
        Assert.Equal(6, tiles.Count);
        AssertCoverage(focus, tiles, "zero overlap");
    }

    [Fact]
    public void Planner_ValidatesGridAndBlockCap()
    {
        var monitor = new Rectangle(0, 0, 1600, 900);
        Assert.False(PcTools.TryPlanScreenshotBlocks(monitor, null, 0, 2, 8, 6, out _, out _, out var colsError));
        Assert.Contains("cols and rows", colsError);
        Assert.False(PcTools.TryPlanScreenshotBlocks(monitor, null, 2, 4, 8, 6, out _, out _, out var rowsError));
        Assert.Contains("cols and rows", rowsError);
        Assert.False(PcTools.TryPlanScreenshotBlocks(monitor, null, 3, 3, 8, PcTools.DefaultMaxBlocks, out _, out _, out var capError));
        Assert.Contains("exceeds the cap", capError);
        Assert.Contains("6", capError);

        // maxBlocks is configurable up to 9.
        Assert.True(PcTools.TryPlanScreenshotBlocks(monitor, null, 3, 3, 8, 9, out var nine, out _, out var okError), okError);
        Assert.Equal(9, nine.Count);
        Assert.False(PcTools.TryPlanScreenshotBlocks(monitor, null, 4, 4, 8, 20, out _, out _, out var gridError));
        Assert.Contains("cols and rows", gridError);
        Assert.False(PcTools.TryPlanScreenshotBlocks(Rectangle.Empty, null, 2, 2, 8, 6, out _, out _, out var monitorError));
        Assert.Contains("monitor bounds", monitorError);

        Assert.Equal(6, PcTools.NormalizeMaxBlocks(0));
        Assert.Equal(6, PcTools.NormalizeMaxBlocks(-3));
        Assert.Equal(3, PcTools.NormalizeMaxBlocks(3));
        Assert.Equal(9, PcTools.NormalizeMaxBlocks(20));
        Assert.Equal(8, PcTools.NormalizeBlockOverlapPercent(double.NaN));
        Assert.Equal(0, PcTools.NormalizeBlockOverlapPercent(-5));
        Assert.Equal(50, PcTools.NormalizeBlockOverlapPercent(500));
    }

    [Fact]
    public void BlockIds_AreColumnLetterPlusRow_AndLabelsDescribeGeometry()
    {
        var monitor = new Rectangle(100, 50, 1200, 800);
        Assert.True(PcTools.TryPlanScreenshotBlocks(monitor, null, 2, 3, 8, 6,
            out var tiles, out _, out var error), error);

        var ids = tiles.Select(t => t.BlockId).ToArray();
        Assert.Equal(new[] { "A1", "B1", "A2", "B2", "A3", "B3" }, ids);
        foreach (var tile in tiles)
        {
            Assert.Equal(tile.Row + 1, int.Parse(tile.BlockId[1..]));
            Assert.Equal((char)('A' + tile.Column), tile.BlockId[0]);
            var label = PcTools.DescribeBlock(tile.BlockId, tile.Column, tile.Row, tile.ScreenBounds, tile.Crop);
            Assert.Contains(tile.BlockId, label);
            Assert.Contains($"{tile.ScreenBounds.Width}x{tile.ScreenBounds.Height}", label);
            Assert.Contains($"{tile.ScreenBounds.X},{tile.ScreenBounds.Y}", label);
        }

        // Top-left tile starts at the monitor origin; the bottom-right tile reaches the far corner.
        var first = tiles.First(t => t.BlockId == "A1");
        Assert.Equal(monitor.Left, first.ScreenBounds.Left);
        Assert.Equal(monitor.Top, first.ScreenBounds.Top);
        Assert.Equal(0, first.Crop.X, 3);
        Assert.Equal(0, first.Crop.Y, 3);
        var last = tiles.First(t => t.BlockId == "B3");
        Assert.Equal(monitor.Right, last.ScreenBounds.Right);
        Assert.Equal(monitor.Bottom, last.ScreenBounds.Bottom);
    }

    [Fact]
    public void MapBlockPoint_MapsBlockNormalizedCoordinatesIntoBlockScreenBounds()
    {
        var monitor = new Rectangle(-1920, 40, 2560, 1440);
        Assert.True(PcTools.TryPlanScreenshotBlocks(monitor, null, 2, 2, 8, 6,
            out var tiles, out _, out var error), error);

        foreach (var tile in tiles)
        {
            var b = tile.ScreenBounds;
            Assert.Equal(PcTools.MapNormalizedToScreen(0, 0, b), PcTools.MapBlockPoint(tile, 0, 0));
            Assert.Equal((b.Left, b.Top), PcTools.MapBlockPoint(tile, 0, 0));
            Assert.Equal((b.Right - 1, b.Bottom - 1), PcTools.MapBlockPoint(tile, 1000, 1000));
            Assert.Equal((b.Left, b.Bottom - 1), PcTools.MapBlockPoint(tile, 0, 1000));

            var center = PcTools.MapBlockPoint(tile, 500, 500);
            Assert.True(b.Contains(center.X, center.Y), $"center {center} outside {b}");
            Assert.InRange(center.X, b.Left + b.Width / 2 - 1, b.Left + b.Width / 2 + 1);
            Assert.InRange(center.Y, b.Top + b.Height / 2 - 1, b.Top + b.Height / 2 + 1);

            // Out-of-range coordinates clamp to the block edges.
            Assert.Equal((b.Left, b.Top), PcTools.MapBlockPoint(tile, -50, -50));
            Assert.Equal((b.Right - 1, b.Bottom - 1), PcTools.MapBlockPoint(tile, 1500, 1500));

            // The ScreenBlock model uses the same bounds mapping.
            var block = new PcTools.ScreenBlock(tile.BlockId, tile.Column, tile.Row, "v1", tile.Crop, b, 1024, 576, 100, "label");
            Assert.Equal(PcTools.MapBlockPoint(tile, 250, 750), PcTools.MapBlockPoint(block, 250, 750));
            Assert.Equal(PcTools.MapBlockPoint(tile, 250, 750), PcTools.MapNormalizedToScreen(250, 750, b));
        }

        // Every block covers a disjoint position in the monitor except overlap bands, and A1/B1 map into left/right halves.
        var a1 = tiles.First(t => t.BlockId == "A1");
        var b1 = tiles.First(t => t.BlockId == "B1");
        var a1Point = PcTools.MapBlockPoint(a1, 500, 500);
        var b1Point = PcTools.MapBlockPoint(b1, 500, 500);
        Assert.True(a1Point.X < b1Point.X);
    }

    [Fact]
    public void DetailMaxSide_NormalizedAndClampedPerBlock()
    {
        Assert.Equal(1024, PcTools.NormalizeBlockDetailMaxSide(0));
        Assert.Equal(1024, PcTools.NormalizeBlockDetailMaxSide(-10));
        Assert.Equal(512, PcTools.NormalizeBlockDetailMaxSide(300));
        Assert.Equal(512, PcTools.NormalizeBlockDetailMaxSide(512));
        Assert.Equal(1200, PcTools.NormalizeBlockDetailMaxSide(1200));
        Assert.Equal(1600, PcTools.NormalizeBlockDetailMaxSide(2000));

        Assert.Equal((1024, 576), PcTools.ComputeBlockOutputSize(1920, 1080, 1024));
        Assert.Equal((1024, 576), PcTools.ComputeBlockOutputSize(1920, 1080, 0));
        // Tiny blocks upscale like tier-2 crops (up to 4x), still capped at the max side.
        Assert.Equal((400, 200), PcTools.ComputeBlockOutputSize(100, 50, 1024));
        // 4x upscale cap applies even when the max side is larger.
        Assert.Equal((400, 200), PcTools.ComputeBlockOutputSize(100, 50, 512));

        var sizes = new[] { (1920, 1080), (2560, 1080), (100, 50), (4000, 300), (1280, 720), (300, 900) };
        foreach (var detail in new[] { 0, 300, 512, 700, 1024, 1600, 4000 })
        {
            var cap = PcTools.NormalizeBlockDetailMaxSide(detail);
            foreach (var (w, h) in sizes)
            {
                var (ow, oh) = PcTools.ComputeBlockOutputSize(w, h, detail);
                Assert.InRange(ow, 1, cap);
                Assert.InRange(oh, 1, cap);
            }
        }
    }

    [Fact]
    public void PlanBlockBudget_HonorsTokenCap_ByReducingResolutionOrDroppingBlocks()
    {
        var bigTiles = Enumerable.Repeat((1920, 1080), 6).ToList();

        // Default cap 2400: the first blocks get full detail; the rest shrink/drop, never exceeding the cap.
        var plan = PcTools.PlanBlockBudget(bigTiles, 1024, PcTools.DefaultMaxTotalImageTokens);
        Assert.NotEmpty(plan);
        Assert.True(plan.Count < bigTiles.Count, "expected fewer full blocks under the default token cap");
        Assert.True(plan.Sum(p => p.Tokens) <= PcTools.DefaultMaxTotalImageTokens);
        foreach (var (w, h, tokens) in plan)
        {
            Assert.True(w > 0 && h > 0);
            Assert.Equal(ChatClient.EstimateImageTokens(w, h), tokens);
            Assert.True(Math.Max(w, h) <= 1024);
        }
        // The plan's tokens reflect reduced resolution where needed rather than overrunning the cap.
        var fullTokens = ChatClient.EstimateImageTokens(1024, 576);
        Assert.Equal(fullTokens, plan[0].Tokens);

        // A huge cap returns every block at full detail.
        var full = PcTools.PlanBlockBudget(bigTiles, 1024, 100000);
        Assert.Equal(6, full.Count);
        Assert.All(full, p => Assert.Equal((1024, 576, fullTokens), p));

        // Small tiles all fit at 512 detail under the default cap.
        var smallTiles = Enumerable.Repeat((400, 300), 6).ToList();
        var small = PcTools.PlanBlockBudget(smallTiles, 512, PcTools.DefaultMaxTotalImageTokens);
        Assert.Equal(6, small.Count);
        Assert.All(small, p => Assert.Equal((512, 384), (p.Width, p.Height)));
        Assert.True(small.Sum(p => p.Tokens) <= PcTools.DefaultMaxTotalImageTokens);

        // A very low caller cap is honored exactly and never exceeded; blocks are dropped when they no longer fit.
        foreach (var cap in new[] { 1, 5, 50, 200, 500, 1200 })
        {
            var tight = PcTools.PlanBlockBudget(bigTiles, 1024, cap);
            Assert.NotEmpty(tight);
            Assert.True(tight.Sum(p => p.Tokens) <= cap, $"cap {cap} exceeded: {tight.Sum(p => p.Tokens)}");
            Assert.All(tight, p => Assert.Equal(ChatClient.EstimateImageTokens(p.Width, p.Height), p.Tokens));
            Assert.All(tight, p => Assert.InRange(Math.Max(p.Width, p.Height), 32, 1024));
        }

        // Zero/negative cap falls back to the default 2400, not "unlimited".
        Assert.Equal(PcTools.DefaultMaxTotalImageTokens, PcTools.NormalizeMaxTotalImageTokens(0));
        Assert.Equal(PcTools.DefaultMaxTotalImageTokens, PcTools.NormalizeMaxTotalImageTokens(-1));
        Assert.Equal(777, PcTools.NormalizeMaxTotalImageTokens(777));
        var fallback = PcTools.PlanBlockBudget(bigTiles, 1024, 0);
        Assert.True(fallback.Sum(p => p.Tokens) <= PcTools.DefaultMaxTotalImageTokens);

        // FitBlockToTokenBudget returns zero when nothing can fit.
        Assert.Equal((0, 0, 0), PcTools.FitBlockToTokenBudget(1024, 576, 0));
        Assert.Equal((0, 0, 0), PcTools.FitBlockToTokenBudget(0, 576, 100));
    }

    [Fact]
    public void PlannedBlocks_FeedBudgetPlan_WithinDefaultCaps()
    {
        var monitor = new Rectangle(0, 0, 3840, 2160);
        Assert.True(PcTools.TryPlanScreenshotBlocks(monitor, null, 3, 2, 8, 6,
            out var tiles, out var focus, out var error), error);
        var pixels = tiles.Select(t => (t.ScreenBounds.Width, t.ScreenBounds.Height)).ToList();
        var plan = PcTools.PlanBlockBudget(pixels, PcTools.DefaultBlockDetailMaxSide, PcTools.DefaultMaxTotalImageTokens);
        Assert.NotEmpty(plan);
        Assert.True(plan.Count <= tiles.Count);
        Assert.True(plan.Sum(p => p.Tokens) <= PcTools.DefaultMaxTotalImageTokens);
        foreach (var (w, h, _) in plan)
        {
            Assert.InRange(w, 1, PcTools.DefaultBlockDetailMaxSide);
            Assert.InRange(h, 1, PcTools.DefaultBlockDetailMaxSide);
        }
        Assert.Equal(6, tiles.Count);
        Assert.Equal(monitor, focus);
    }

    private static readonly ChatTarget Target =
        new("http://127.0.0.1:0/v1/chat/completions", null, "local", false, "Local");

    [Fact]
    public void ToolResult_SingleAndMultiImages_AreBackwardCompatible()
    {
        var single = new ToolResult("single", "data:image/jpeg;base64,U0lOR0xF", ImageWidth: 640, ImageHeight: 360);
        Assert.Null(single.Images);
        var singleImages = ChatClient.ExtractResultImages(single);
        Assert.Single(singleImages);
        Assert.Equal("data:image/jpeg;base64,U0lOR0xF", singleImages[0].ImageDataUri);
        Assert.Equal(640, singleImages[0].ImageWidth);

        var multi = new ToolResult("blocks", Images: new[]
        {
            new ToolImage("data:image/jpeg;base64,QTE=", 1024, 576, 563),
            new ToolImage("data:image/jpeg;base64,QTI=", 512, 288, 141)
        });
        Assert.Null(multi.ImageDataUri);
        var multiImages = ChatClient.ExtractResultImages(multi);
        Assert.Equal(2, multiImages.Count);
        Assert.Equal(1024, multiImages[0].ImageWidth);
        Assert.Equal(141, multiImages[1].ImageTokens);
    }

    [Fact]
    public async Task ChatClient_MultiImageScan_IsSentInOneRound_AndReplacedByNextScreenshot()
    {
        const string scanA = "data:image/jpeg;base64,U0NBTkFBQQ==";
        const string scanB = "data:image/jpeg;base64,U0NBTkJCQg==";
        const string shot = "data:image/jpeg;base64,U0hPVENDQw==";
        var handler = new ScriptedStreamHandler(
            ToolCallSse("call-scan", "screenshot_blocks", "{\"cols\":2,\"rows\":1}"),
            ToolCallSse("call-shot", "screenshot", "{}"),
            ContentSse("done"));
        using var chat = new ChatClient(new ResourceStore(), handler);
        var scanResult = new ToolResult("manifest A/B", Images: new[]
        {
            new ToolImage(scanA, 1024, 576, 563),
            new ToolImage(scanB, 1024, 576, 563)
        });
        var shotResult = new ToolResult("single shot", shot, ImageWidth: 1280, ImageHeight: 720);

        await foreach (var _ in chat.StreamWithToolsAsync(
                           Target,
                           new[] { new ChatTurn("user", "read the small label", Array.Empty<string>()) },
                           new AppSettings(),
                           (call, _) => Task.FromResult(call.Name == "screenshot_blocks" ? scanResult : shotResult),
                           CancellationToken.None))
        {
        }

        Assert.Equal(3, handler.RequestBodies.Count);
        var afterScan = handler.RequestBodies[1];
        Assert.Contains(scanA, afterScan);
        Assert.Contains(scanB, afterScan);
        var afterShot = handler.RequestBodies[2];
        Assert.Contains(shot, afterShot);
        Assert.DoesNotContain(scanA, afterShot);
        Assert.DoesNotContain(scanB, afterShot);
    }

    [Fact]
    public void BlockTokenBudgetForContext_CapsTightWindows_AndFallsBackToManifestOnly()
    {
        Assert.Equal(PcTools.DefaultMaxTotalImageTokens, PcTools.BlockTokenBudgetForContext(0, 32768));
        Assert.Equal(2048, PcTools.BlockTokenBudgetForContext(2400, 16384));
        Assert.Equal(512, PcTools.BlockTokenBudgetForContext(2400, 4096));
        Assert.Equal(300, PcTools.BlockTokenBudgetForContext(300, 16384));
        Assert.Equal(0, PcTools.BlockTokenBudgetForContext(2400, 1024));
    }

    [Fact]
    public async Task CaptureBlocks_ManifestOnly_ReturnsBudgetErrorWithoutImages()
    {
        var scan = await PcTools.CaptureScreenshotBlocksAsync(
            "primary", null, 2, 2, 8, 1024, 200, 6, CancellationToken.None,
            manifestOnly: true, monitorBoundsOverride: new Rectangle(0, 0, 1920, 1080));

        Assert.Empty(scan.Images);
        Assert.Empty(scan.Blocks);
        Assert.True(scan.BudgetReduced);
        Assert.Contains("manifest only", scan.BudgetNote, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Error:", scan.Text);
        Assert.Contains("Budget:", scan.Text);
        Assert.Contains("A1", scan.Text);
        Assert.Contains("B2", scan.Text);
    }

    [Fact]
    public void BuildScreenshotBlocksResult_CarriesEveryImageAndManifest()
    {
        var blocks = new List<PcTools.ScreenBlock>
        {
            new("A1", 0, 0, "v1", new PcTools.ScreenshotCrop(0, 0, 500, 500), new Rectangle(0, 0, 960, 540),
                1024, 576, 563, "block A1 label"),
            new("B1", 1, 0, "v2", new PcTools.ScreenshotCrop(500, 0, 500, 500), new Rectangle(960, 0, 960, 540),
                1024, 576, 563, "block B1 label")
        };
        var images = new List<PcTools.BlockImage>
        {
            new("A1", "data:image/jpeg;base64,QTE=", 1024, 576, 563),
            new("B1", "data:image/jpeg;base64,QjE=", 1024, 576, 563)
        };
        var scan = new PcTools.ScreenshotScan("primary", new Rectangle(0, 0, 1920, 1080),
            "manifest with v1/v2", blocks, images, 1126, false, "");

        var result = ChatController.BuildScreenshotBlocksResult(scan);

        Assert.Equal("manifest with v1/v2", result.Text);
        Assert.Null(result.ImageDataUri);
        Assert.NotNull(result.Images);
        Assert.Equal(2, result.Images!.Count);
        Assert.Equal("data:image/jpeg;base64,QTE=", result.Images[0].ImageDataUri);
        Assert.Equal("data:image/jpeg;base64,QjE=", result.Images[1].ImageDataUri);
        Assert.Equal(563, result.Images[0].ImageTokens);
        Assert.Equal(576, result.Images[0].ImageHeight);

        var manifestOnly = ChatController.BuildScreenshotBlocksResult(
            scan with { Images = Array.Empty<PcTools.BlockImage>(), Blocks = Array.Empty<PcTools.ScreenBlock>() });
        Assert.Null(manifestOnly.Images);
        Assert.Null(manifestOnly.ImageDataUri);
    }

    [Fact]
    public async Task ScreenshotBlocksHandler_ValidationAndNetworkChatReadOnly()
    {
        using var server = new EngineServerManager();
        var controller = new ChatController(
            new SettingsService(), server, new ResourceStore(), () => "test-model", () => null, _ => { });

        var badFocus = await controller.ExecuteToolAsync(
            new ToolCall("1", "screenshot_blocks", "{\"focus_x\":1500}"), CancellationToken.None);
        Assert.StartsWith("Error:", badFocus.Text);
        Assert.Contains("focus_*", badFocus.Text);
        Assert.Null(badFocus.Images);

        Assert.Contains("screenshot_blocks", ChatClient.BrowserReadToolNames);
        var browserTools = ChatClient.BrowserToolNamesForTests(new AppSettings(), false);
        Assert.Contains("screenshot_blocks", browserTools);
        var browserBadFocus = await controller.ExecuteBrowserReadToolAsync(
            new ToolCall("2", "screenshot_blocks", "{\"focus_x\":1500}"), CancellationToken.None);
        Assert.DoesNotContain("not available in network chat", browserBadFocus.Text);
        Assert.Contains("focus_*", browserBadFocus.Text);
    }

    [Fact]
    public void ToolContract_HintAndGuards_ExposeScreenshotBlocksTiers()
    {
        var tools = ChatClient.ToolContractsJsonForTests();
        var hint = ChatClient.BuildToolHint(new AppSettings(), hasResources: true);

        Assert.Contains("\"name\":\"screenshot_blocks\"", tools);
        foreach (var arg in new[]
                 {
                     "monitor", "region", "focus_x", "focus_y", "focus_width", "focus_height",
                     "cols", "rows", "overlap", "detail_max_side", "max_total_image_tokens"
                 })
        {
            Assert.Contains($"\"{arg}\"", tools);
        }
        Assert.Contains("overview screenshot first", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("screenshot_blocks", hint);
        Assert.Contains("crop_*", hint);
        Assert.Contains("own view_id", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never request more blocks than needed", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("blocks may be slower", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("bounded in pixels/tokens", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("overview screenshot first", tools, StringComparison.OrdinalIgnoreCase);

        Assert.True(ChatClient.IsDuplicateGuardExempt("screenshot_blocks"));
        Assert.True(ChatClient.IsConsecutiveObservationGuarded("screenshot_blocks"));
        Assert.False(ChatClient.IsProgressCall(
            new ToolCall("1", "screenshot_blocks", "{}"), new ToolResult("manifest"),
            new Dictionary<int, string>()));

        var repoRoot = FindRepoRoot();
        var controller = File.ReadAllText(Path.Combine(repoRoot, "Services", "ChatController.cs"));
        Assert.Contains("case \"screenshot_blocks\":", controller);
        Assert.Contains("[app] screenshot_blocks:", controller);
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LocalAiServer.csproj")))
        {
            directory = directory.Parent;
        }
        return directory?.FullName ?? throw new InvalidOperationException("LocalAiServer.csproj was not found.");
    }

    private static string ToolCallSse(string id, string name, string argumentsJson)
    {
        var chunks = new object[]
        {
            new
            {
                choices = new object[]
                {
                    new
                    {
                        delta = new
                        {
                            tool_calls = new object[]
                            {
                                new
                                {
                                    index = 0,
                                    id,
                                    type = "function",
                                    function = new { name, arguments = argumentsJson }
                                }
                            }
                        }
                    }
                }
            },
            new { choices = new object[] { new { delta = new { }, finish_reason = "tool_calls" } } }
        };
        return string.Concat(chunks.Select(c => "data: " + JsonSerializer.Serialize(c) + "\n\n")) + "data: [DONE]\n\n";
    }

    private static string ContentSse(string content)
    {
        var chunks = new object[]
        {
            new { choices = new object[] { new { delta = new { content } } } },
            new { choices = new object[] { new { delta = new { }, finish_reason = "stop" } } }
        };
        return string.Concat(chunks.Select(c => "data: " + JsonSerializer.Serialize(c) + "\n\n")) + "data: [DONE]\n\n";
    }

    private sealed class ScriptedStreamHandler : HttpMessageHandler
    {
        private readonly Queue<string> _responses;

        public ScriptedStreamHandler(params string[] responses)
        {
            _responses = new Queue<string>(responses);
        }

        public List<string> RequestBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            RequestBodies.Add(body);
            if (_responses.Count == 0) throw new InvalidOperationException("Unexpected extra chat request.");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responses.Dequeue(), Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
