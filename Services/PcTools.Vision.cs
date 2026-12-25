using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAiServer.Services;

/// <summary>
/// Tier-3 vision core: block-tile planner + capture. A scan splits a monitor (or a
/// normalized focus crop over that monitor) into a small overlapping cols x rows grid,
/// then captures and encodes each tile one at a time from a single native screenshot,
/// so only one native bitmap and one tile/resized bitmap are alive at once. Every block
/// is bounded in pixels and image tokens; each block image gets its own registered view
/// whose normalized 0-1000 coordinates map back to screen pixels inside that block's
/// bounds. Tier-1 overview and tier-2 crop capture behavior is unchanged.
/// </summary>
public static partial class PcTools
{
    public const int DefaultBlockDetailMaxSide = 1024;
    public const int MinBlockDetailMaxSide = 512;
    public const int MaxBlockDetailMaxSide = 1600;
    public const int DefaultMaxTotalImageTokens = 2400;
    public const int DefaultMaxBlocks = 6;
    public const int MaxBlocksLimit = 9;
    public const int MaxBlockGridDimension = 3;
    public const double DefaultBlockOverlapPercent = 8;
    private const long BlockJpegQuality = 65;
    private const int MinBlockLongestSide = 32;
    internal const double MinMotionSeconds = 0.5;
    internal const double MaxMotionSeconds = 5.0;

    internal static double NormalizeMotionSeconds(double requested) =>
        double.IsNaN(requested) || requested <= 0
            ? 0
            : Math.Round(Math.Clamp(requested, MinMotionSeconds, MaxMotionSeconds), 1);

    internal static string FormatMotionVerdict(double changedFraction, double seconds)
    {
        var pct = (Math.Clamp(changedFraction, 0, 1) * 100).ToString("0.0", CultureInfo.InvariantCulture);
        var sec = seconds.ToString("0.0#", CultureInfo.InvariantCulture);
        if (changedFraction >= 0.02)
        {
            return $"Motion: {pct}% of pixels changed in {sec}s — content is visibly changing (video, animation or loading is active).";
        }

        if (changedFraction >= 0.002)
        {
            return $"Motion: {pct}% of pixels changed in {sec}s — slight visible change (the page may still be settling or animating).";
        }

        return $"Motion: {pct}% of pixels changed in {sec}s — the content looks static (paused, finished loading, or not started).";
    }

    internal static async Task<(double ChangedFraction, bool Measured)> MeasureRectMotionAsync(
        Rectangle bounds, double seconds, CancellationToken cancellationToken)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return (0, false);
        var before = CaptureRectFingerprint(bounds);
        if (before is null) return (0, false);
        await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
        var after = CaptureRectFingerprint(bounds);
        if (after is null) return (0, false);
        return (before.Value.ChangeFraction(after.Value), true);
    }

    /// <summary>One planned tile before capture: grid position, monitor-relative normalized rect and screen pixels.</summary>
    internal readonly record struct BlockTile(
        int Column,
        int Row,
        string BlockId,
        ScreenshotCrop Crop,
        Rectangle ScreenBounds);

    /// <summary>Metadata for one captured block image (index/id, view, normalized rect, screen bounds, output size, tokens, label).</summary>
    internal sealed record ScreenBlock(
        string BlockId,
        int Column,
        int Row,
        string ViewId,
        ScreenshotCrop NormalizedRect,
        Rectangle ScreenBounds,
        int OutputWidth,
        int OutputHeight,
        int ImageTokens,
        string Label);

    /// <summary>One encoded block image paired with its block id.</summary>
    internal sealed record BlockImage(string BlockId, string ImageDataUri, int Width, int Height, int ImageTokens);

    /// <summary>Result of a block scan: text manifest + per-block metadata and images.</summary>
    internal sealed record ScreenshotScan(
        string Region,
        Rectangle MonitorBounds,
        string Text,
        IReadOnlyList<ScreenBlock> Blocks,
        IReadOnlyList<BlockImage> Images,
        int TotalImageTokens,
        bool BudgetReduced,
        string BudgetNote);

    internal static int NormalizeBlockDetailMaxSide(int requested) =>
        requested <= 0 ? DefaultBlockDetailMaxSide : Math.Clamp(requested, MinBlockDetailMaxSide, MaxBlockDetailMaxSide);

    internal static int NormalizeMaxTotalImageTokens(int requested) =>
        requested <= 0 ? DefaultMaxTotalImageTokens : requested;

    /// <summary>
    /// Token budget for a block scan given the active context window: caps the
    /// requested image budget to roughly 1/8 of the context (default 2400 max), and
    /// returns 0 (manifest-only scan) for very tight windows below 2048 tokens.
    /// </summary>
    internal static int BlockTokenBudgetForContext(int requestedCap, int contextTokens)
    {
        var cap = NormalizeMaxTotalImageTokens(requestedCap);
        if (contextTokens <= 0) return cap;
        if (contextTokens < 2048) return 0;
        return Math.Min(cap, Math.Max(64, contextTokens / 8));
    }

    internal static int NormalizeMaxBlocks(int requested) =>
        requested <= 0 ? DefaultMaxBlocks : Math.Clamp(requested, 1, MaxBlocksLimit);

    internal static double NormalizeBlockOverlapPercent(double requested) =>
        double.IsFinite(requested) ? Math.Clamp(requested, 0, 50) : DefaultBlockOverlapPercent;

    /// <summary>Clamps an optional focus crop to valid normalized 0-1000 bounds (null means the whole monitor).</summary>
    internal static ScreenshotCrop ClampBlockFocus(ScreenshotCrop? focus)
    {
        if (focus is not { } f) return new ScreenshotCrop(0, 0, 1000, 1000);
        var x = double.IsFinite(f.X) ? Math.Clamp(f.X, 0, 999) : 0;
        var y = double.IsFinite(f.Y) ? Math.Clamp(f.Y, 0, 999) : 0;
        var w = double.IsFinite(f.Width) ? Math.Clamp(f.Width, 1, 1000 - x) : 1000 - x;
        var h = double.IsFinite(f.Height) ? Math.Clamp(f.Height, 1, 1000 - y) : 1000 - y;
        return new ScreenshotCrop(x, y, w, h);
    }

    /// <summary>Physical pixel rect the scan focuses on: the whole monitor when omitted/full, else the clamped crop.</summary>
    internal static Rectangle ResolveBlockFocusBounds(Rectangle monitorBounds, ScreenshotCrop? focus)
    {
        if (focus is null) return monitorBounds;
        var clamped = ClampBlockFocus(focus);
        if (Math.Abs(clamped.X) < 0.001 && Math.Abs(clamped.Y) < 0.001 &&
            Math.Abs(clamped.Width - 1000) < 0.001 && Math.Abs(clamped.Height - 1000) < 0.001)
        {
            return monitorBounds;
        }
        return clamped.ToBounds(monitorBounds);
    }

    /// <summary>
    /// Pure tiling planner: splits <paramref name="monitorBounds"/> (or its normalized
    /// <paramref name="focus"/> crop, default full monitor) into a cols x rows grid of
    /// overlapping tiles. Tiles are non-duplicated, clamped inside the monitor, overlap
    /// each inner neighbor edge by the overlap percentage (clamped at monitor edges),
    /// and together cover every pixel of the focus region. Grids are capped by
    /// <paramref name="maxBlocks"/> (default 6, configurable up to 9).
    /// </summary>
    internal static bool TryPlanScreenshotBlocks(
        Rectangle monitorBounds,
        ScreenshotCrop? focus,
        int cols,
        int rows,
        double overlapPercent,
        int maxBlocks,
        out List<BlockTile> tiles,
        out Rectangle focusBounds,
        out string error)
    {
        tiles = new List<BlockTile>();
        focusBounds = default;
        error = "";
        if (monitorBounds.Width <= 0 || monitorBounds.Height <= 0)
        {
            error = $"monitor bounds must be positive (got {monitorBounds.Width}x{monitorBounds.Height}).";
            return false;
        }
        if (cols < 1 || cols > MaxBlockGridDimension || rows < 1 || rows > MaxBlockGridDimension)
        {
            error = $"cols and rows must each be between 1 and {MaxBlockGridDimension} (got {cols}x{rows}).";
            return false;
        }
        var cap = NormalizeMaxBlocks(maxBlocks);
        if (cols * rows > cap)
        {
            error = $"cols x rows = {cols * rows} blocks exceeds the cap of {cap} blocks; reduce cols/rows.";
            return false;
        }

        var overlap = NormalizeBlockOverlapPercent(overlapPercent);
        focusBounds = ResolveBlockFocusBounds(monitorBounds, focus);
        if (focusBounds.Width <= 0 || focusBounds.Height <= 0)
        {
            error = "the focus crop is empty after clamping to the monitor.";
            return false;
        }

        var fLeft = focusBounds.Left;
        var fTop = focusBounds.Top;
        var fW = focusBounds.Width;
        var fH = focusBounds.Height;

        // Shared boundary formula: start[c] = floor(c*W/cols), end[c] = ceil((c+1)*W/cols).
        // floor <= ceil guarantees adjacent base tiles touch or overlap, never gap.
        var startsX = new int[cols];
        var endsX = new int[cols];
        for (var c = 0; c < cols; c++)
        {
            startsX[c] = fLeft + (int)Math.Floor((double)c * fW / cols);
            endsX[c] = fLeft + (int)Math.Ceiling((double)(c + 1) * fW / cols);
        }
        var startsY = new int[rows];
        var endsY = new int[rows];
        for (var r = 0; r < rows; r++)
        {
            startsY[r] = fTop + (int)Math.Floor((double)r * fH / rows);
            endsY[r] = fTop + (int)Math.Ceiling((double)(r + 1) * fH / rows);
        }

        for (var r = 0; r < rows; r++)
        {
            var baseH = Math.Max(1, endsY[r] - startsY[r]);
            var oy = (int)Math.Round(baseH * overlap / 100.0, MidpointRounding.AwayFromZero);
            for (var c = 0; c < cols; c++)
            {
                var baseW = Math.Max(1, endsX[c] - startsX[c]);
                var ox = (int)Math.Round(baseW * overlap / 100.0, MidpointRounding.AwayFromZero);

                var x0 = startsX[c] - (c > 0 ? ox : 0);
                var x1 = endsX[c] + (c < cols - 1 ? ox : 0);
                var y0 = startsY[r] - (r > 0 ? oy : 0);
                var y1 = endsY[r] + (r < rows - 1 ? oy : 0);
                x0 = Math.Max(monitorBounds.Left, x0);
                y0 = Math.Max(monitorBounds.Top, y0);
                x1 = Math.Min(monitorBounds.Right, x1);
                y1 = Math.Min(monitorBounds.Bottom, y1);
                if (x1 <= x0) x1 = Math.Min(monitorBounds.Right, x0 + 1);
                if (y1 <= y0) y1 = Math.Min(monitorBounds.Bottom, y0 + 1);

                var rect = Rectangle.FromLTRB(x0, y0, x1, y1);
                if (rect.Width <= 0 || rect.Height <= 0) continue;
                var normalized = ScreenshotCrop.FromBounds(monitorBounds, rect);
                var blockId = $"{(char)('A' + c)}{r + 1}";
                tiles.Add(new BlockTile(c, r, blockId, normalized, rect));
            }
        }

        if (tiles.Count == 0)
        {
            error = "no blocks could be planned for the focus region.";
            return false;
        }
        return true;
    }

    /// <summary>Scales a tile to at most normalized <paramref name="detailMaxSide"/> (bilinear/bicubic up to 4x like tier-2 crops).</summary>
    internal static (int Width, int Height) ComputeBlockOutputSize(int tileWidth, int tileHeight, int detailMaxSide) =>
        ComputeCropSize(tileWidth, tileHeight, NormalizeBlockDetailMaxSide(detailMaxSide));

    /// <summary>
    /// Fits one block image into <paramref name="remainingTokens"/>: keeps the base size
    /// when it fits, else reduces resolution proportionally until the estimated tokens fit.
    /// Returns (0,0,0) when even the minimum useful block cannot fit.
    /// </summary>
    internal static (int Width, int Height, int Tokens) FitBlockToTokenBudget(int baseWidth, int baseHeight, int remainingTokens)
    {
        if (baseWidth <= 0 || baseHeight <= 0 || remainingTokens <= 0) return (0, 0, 0);
        var baseTokens = ChatClient.EstimateImageTokens(baseWidth, baseHeight);
        if (baseTokens <= remainingTokens) return (baseWidth, baseHeight, baseTokens);

        var maxPixels = (long)remainingTokens * ChatClient.ImagePixelsPerToken;
        var area = (double)baseWidth * baseHeight;
        var scale = Math.Sqrt(Math.Max(1.0, maxPixels) / Math.Max(1.0, area));
        var w = Math.Max(1, (int)Math.Floor(baseWidth * scale));
        var h = Math.Max(1, (int)Math.Floor(baseHeight * scale));
        var tokens = ChatClient.EstimateImageTokens(w, h);
        while (tokens > remainingTokens && (w > 1 || h > 1))
        {
            if (w >= h && w > 1) w--;
            else if (h > 1) h--;
            else break;
            tokens = ChatClient.EstimateImageTokens(w, h);
        }
        if (tokens > remainingTokens) return (0, 0, 0);
        if (Math.Max(w, h) < MinBlockLongestSide) return (0, 0, 0);
        return (w, h, tokens);
    }

    /// <summary>
    /// Pure budget planner: computes the output size and token cost of each tile in order
    /// without ever exceeding <paramref name="maxTotalImageTokens"/> (default 2400). Blocks
    /// that no longer fit are omitted (fewer blocks returned).
    /// </summary>
    internal static IReadOnlyList<(int Width, int Height, int Tokens)> PlanBlockBudget(
        IReadOnlyList<(int Width, int Height)> tilePixels,
        int detailMaxSide,
        int maxTotalImageTokens)
    {
        var detail = NormalizeBlockDetailMaxSide(detailMaxSide);
        var remaining = NormalizeMaxTotalImageTokens(maxTotalImageTokens);
        var plan = new List<(int Width, int Height, int Tokens)>(tilePixels.Count);
        foreach (var (pw, ph) in tilePixels)
        {
            if (pw <= 0 || ph <= 0) break;
            var baseSize = ComputeCropSize(pw, ph, detail);
            var fit = FitBlockToTokenBudget(baseSize.Width, baseSize.Height, remaining);
            if (fit.Width <= 0 || fit.Tokens <= 0) break;
            remaining -= fit.Tokens;
            plan.Add(fit);
        }
        return plan;
    }

    /// <summary>Maps a normalized 0-1000 point in a block image to screen pixels using that block's bounds.</summary>
    internal static (int X, int Y) MapBlockPoint(BlockTile block, double x, double y) =>
        MapNormalizedToScreen(x, y, block.ScreenBounds);

    /// <summary>Maps a normalized 0-1000 point in a block image to screen pixels using that block's bounds.</summary>
    internal static (int X, int Y) MapBlockPoint(ScreenBlock block, double x, double y) =>
        MapNormalizedToScreen(x, y, block.ScreenBounds);

    /// <summary>Short human-readable block label (geometry only; no secrets).</summary>
    internal static string DescribeBlock(string blockId, int column, int row, Rectangle screenBounds, ScreenshotCrop normalized) =>
        $"block {blockId} (column {column + 1}, row {row + 1}): screen rect origin {screenBounds.X},{screenBounds.Y} " +
        $"size {screenBounds.Width}x{screenBounds.Height}; monitor-normalized {DescribeCrop(normalized)}. " +
        "The image carries a labelled 10x10 grid: lines mark normalized 100-900 (x labels along the top, y labels down the left)";

    /// <summary>
    /// Maps a screen pixel inside <paramref name="viewBounds"/> to the matching pixel
    /// in a captured image of that view, or null when the geometry is degenerate or
    /// the point is outside the view.
    /// </summary>
    internal static (int X, int Y)? MapScreenPointToImage(
        Rectangle viewBounds, int imageWidth, int imageHeight, int screenX, int screenY)
    {
        if (imageWidth < 2 || imageHeight < 2 || viewBounds.Width < 2 || viewBounds.Height < 2) return null;
        if (!viewBounds.Contains(screenX, screenY)) return null;
        var x = (int)Math.Round((screenX - viewBounds.Left) * (double)(imageWidth - 1) / (viewBounds.Width - 1));
        var y = (int)Math.Round((screenY - viewBounds.Top) * (double)(imageHeight - 1) / (viewBounds.Height - 1));
        return (Math.Clamp(x, 0, imageWidth - 1), Math.Clamp(y, 0, imageHeight - 1));
    }

    /// <summary>Draws a hollow red/white target ring and crosshair centered at (x,y).</summary>
    internal static void DrawPointerMarker(Bitmap bitmap, int x, int y)
    {
        if (bitmap.Width < 24 || bitmap.Height < 24) return;
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var clip = new Region(new Rectangle(0, 0, bitmap.Width, bitmap.Height));
        g.SetClip(clip, CombineMode.Replace);
        using var whitePen = new Pen(Color.White, 4f);
        using var redPen = new Pen(Color.FromArgb(255, 230, 30, 30), 2f);
        const int radius = 9;
        var ringBox = new Rectangle(x - radius, y - radius, radius * 2, radius * 2);
        g.DrawEllipse(whitePen, ringBox);
        g.DrawEllipse(redPen, ringBox);
        var directions = new[] { (1, 0), (-1, 0), (0, 1), (0, -1) };
        foreach (var (dx, dy) in directions)
            g.DrawLine(whitePen, x + dx * 12, y + dy * 12, x + dx * 20, y + dy * 20);
        foreach (var (dx, dy) in directions)
            g.DrawLine(redPen, x + dx * 12, y + dy * 12, x + dx * 20, y + dy * 20);
    }

    /// <summary>Draws a labelled 10x10 normalized grid in place on a screenshot (ASCII labels 100-900).</summary>
    internal static void DrawNormalizedGrid(Bitmap bitmap)
    {
        if (bitmap.Width < 8 || bitmap.Height < 8) return;
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.None;
        using var linePen = new Pen(Color.FromArgb(110, 0, 160, 255), 1f);
        using var labelBack = new SolidBrush(Color.FromArgb(150, 0, 0, 0));
        using var labelText = new SolidBrush(Color.White);
        var fontSize = Math.Clamp(Math.Min(bitmap.Width, bitmap.Height) / 32f, 8f, 13f);
        using var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);

        void DrawLabel(string text, int left, int top)
        {
            var size = g.MeasureString(text, font);
            var w = (int)Math.Ceiling(size.Width) + 1;
            var h = (int)Math.Ceiling(size.Height) + 1;
            var rx = Math.Clamp(left, 0, Math.Max(0, bitmap.Width - w));
            var ry = Math.Clamp(top, 0, Math.Max(0, bitmap.Height - h));
            g.FillRectangle(labelBack, rx, ry, w, h);
            g.DrawString(text, font, labelText, rx, ry);
        }

        for (var i = 1; i <= 9; i++)
        {
            var x = (int)Math.Round(i * (bitmap.Width - 1) / 10.0);
            var y = (int)Math.Round(i * (bitmap.Height - 1) / 10.0);
            g.DrawLine(linePen, x, 0, x, bitmap.Height - 1);
            g.DrawLine(linePen, 0, y, bitmap.Width - 1, y);
            var label = (i * 100).ToString(System.Globalization.CultureInfo.InvariantCulture);
            DrawLabel(label, x + 2, 1);
            DrawLabel(label, 1, y + 2);
        }
    }

    /// <summary>
    /// Computes the image-space rectangle of the browser chrome band (tabs/address/bookmarks)
    /// at the top of a window screenshot. The band always starts at the top of the returned image
    /// (or at the visible window's top when the crop starts above the window).
    /// </summary>
    internal static Rectangle ComputeChromeBandImageRect(Rectangle visibleWindow, Rectangle imageBounds,
        int imageWidth, int imageHeight, int? contentTopScreen)
    {
        if (imageBounds.Width <= 0 || imageBounds.Height <= 0) return Rectangle.Empty;
        var bandBottom = contentTopScreen ?? (visibleWindow.Top + Math.Min(visibleWindow.Height * 18 / 100, 160));
        if (bandBottom <= imageBounds.Top) return Rectangle.Empty;
        bandBottom = Math.Min(bandBottom, imageBounds.Bottom);
        var bandStart = Math.Max(imageBounds.Top, visibleWindow.Top);
        var startPx = (int)Math.Round(Math.Max(0, bandStart - imageBounds.Top) * (double)imageHeight / imageBounds.Height);
        startPx = Math.Clamp(startPx, 0, imageHeight);
        var heightPx = (int)Math.Round((bandBottom - bandStart) * (double)imageHeight / imageBounds.Height);
        heightPx = Math.Clamp(heightPx, 0, imageHeight);
        if (heightPx < 6) return Rectangle.Empty;
        return new Rectangle(0, startPx, imageWidth, heightPx);
    }

    /// <summary>Overlays a red-hatched band (with a warning label when large enough) over browser chrome.</summary>
    internal static void DrawChromeBand(Bitmap bitmap, Rectangle bandPixels)
    {
        var rect = Rectangle.Intersect(bandPixels, new Rectangle(0, 0, bitmap.Width, bitmap.Height));
        if (rect.Height < 4 || rect.Width < 1) return;
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.None;
        using var hatch = new HatchBrush(HatchStyle.ForwardDiagonal,
            Color.FromArgb(210, 225, 70, 70), Color.FromArgb(80, 0, 0, 0));
        g.FillRectangle(hatch, rect);
        if (rect.Height < 16 || rect.Width < 170) return;
        var fontSize = Math.Clamp(rect.Height / 3f, 10f, 13f);
        using var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
        using var textBack = new SolidBrush(Color.FromArgb(160, 0, 0, 0));
        using var textBrush = new SolidBrush(Color.White);
        const string text = "browser controls - not clickable";
        var size = g.MeasureString(text, font);
        var x = rect.Left + 4;
        var y = rect.Top + 4;
        var w = Math.Min((int)Math.Ceiling(size.Width) + 1, Math.Max(0, rect.Right - 4 - x));
        var h = Math.Min((int)Math.Ceiling(size.Height) + 1, Math.Max(0, rect.Bottom - 4 - y));
        if (w > 0 && h > 0) g.FillRectangle(textBack, x, y, w, h);
        g.DrawString(text, font, textBrush, x, y);
    }

    private static ScreenshotScan EmptyBlockScan(string region, Rectangle monitorBounds, string text) =>
        new(region, monitorBounds, text, Array.Empty<ScreenBlock>(), Array.Empty<BlockImage>(), 0, false, "");

    /// <summary>
    /// Captures the monitor once natively and returns a block scan: a text manifest plus
    /// one JPEG data URI per block, each block cropped/scaled/encoded sequentially with
    /// disposal (one native + one tile/resized bitmap alive at a time). Block resolution
    /// is capped at <paramref name="detailMaxSide"/> (default 1024, clamped 512-1600) and
    /// total estimated image tokens never exceed <paramref name="maxTotalImageTokens"/>
    /// (default 2400; caller may lower). Each returned block registers its own view_id.
    /// </summary>
    internal static async Task<ScreenshotScan> CaptureScreenshotBlocksAsync(
        string? region,
        ScreenshotCrop? focus = null,
        int cols = 2,
        int rows = 2,
        double overlapPercent = DefaultBlockOverlapPercent,
        int detailMaxSide = DefaultBlockDetailMaxSide,
        int maxTotalImageTokens = DefaultMaxTotalImageTokens,
        int maxBlocks = DefaultMaxBlocks,
        CancellationToken cancellationToken = default,
        bool manifestOnly = false,
        Rectangle? monitorBoundsOverride = null)
    {
        var effectiveRegion = string.IsNullOrWhiteSpace(region) ? "primary" : region.Trim();
        var monitorBounds = monitorBoundsOverride ?? GetScreenBounds(effectiveRegion);
        if (!TryPlanScreenshotBlocks(monitorBounds, focus, cols, rows, overlapPercent, maxBlocks,
                out var tiles, out var focusBounds, out var planError))
        {
            return EmptyBlockScan(effectiveRegion, monitorBounds, $"Error: cannot take block screenshot: {planError}");
        }

        var detailSide = NormalizeBlockDetailMaxSide(detailMaxSide);
        var tokenCap = NormalizeMaxTotalImageTokens(maxTotalImageTokens);
        if (manifestOnly)
        {
            var note = $"Budget: tight context can fit no block images (cap {tokenCap}); returning the manifest only. " +
                       "Use screenshot with crop_* or a higher max_total_image_tokens.";
            var onlyManifest = new System.Text.StringBuilder();
            onlyManifest.Append("Error: screenshot_blocks returned no block images to stay within the context budget. ")
                .Append($"Block screenshot of the {RegionLabel(effectiveRegion)} screen: {cols}x{rows} grid planned ")
                .Append($"{tiles.Count} block(s) for focus {DescribeCrop(ClampBlockFocus(focus))} ")
                .Append($"(origin {focusBounds.X},{focusBounds.Y} size {focusBounds.Width}x{focusBounds.Height} native pixels). ")
                .Append(note);
            foreach (var tile in tiles)
            {
                onlyManifest.Append($"\n- {tile.BlockId}: planned {DescribeBlock(tile.BlockId, tile.Column, tile.Row, tile.ScreenBounds, tile.Crop)} (no image returned: budget).");
            }
            VisionLog?.Invoke(
                $"[app] screenshot blocks capture 0/{tiles.Count} blocks (manifest only, tight context budget cap {tokenCap})");
            return new ScreenshotScan(effectiveRegion, monitorBounds, onlyManifest.ToString(),
                Array.Empty<ScreenBlock>(), Array.Empty<BlockImage>(), 0, true, note);
        }
        var tilePixels = tiles.Select(t => (Width: t.ScreenBounds.Width, Height: t.ScreenBounds.Height)).ToList();
        var budgetPlan = PlanBlockBudget(tilePixels, detailSide, tokenCap);
        var baseSizes = new List<(int Width, int Height)>(tilePixels.Count);
        foreach (var (pw, ph) in tilePixels) baseSizes.Add(ComputeCropSize(pw, ph, detailSide));

        var dropped = tiles.Count - budgetPlan.Count;
        var shrunk = false;
        for (var i = 0; i < budgetPlan.Count; i++)
        {
            if (budgetPlan[i].Width != baseSizes[i].Width || budgetPlan[i].Height != baseSizes[i].Height) shrunk = true;
        }
        var budgetReduced = dropped > 0 || shrunk;
        var budgetNote = "";
        if (dropped > 0)
        {
            budgetNote = $"Budget: omitted {dropped} of {tiles.Count} block(s) to stay within max_total_image_tokens={tokenCap} " +
                         $"and returned {budgetPlan.Count} block(s).";
        }
        else if (shrunk)
        {
            budgetNote = $"Budget: reduced block resolution to stay within max_total_image_tokens={tokenCap}.";
        }

        var blocks = new List<ScreenBlock>();
        var images = new List<BlockImage>();
        var captured = new List<(BlockTile Tile, string DataUri, int Width, int Height, int Tokens)>();
        var totalTokens = 0;
        int nativeWidth = 0, nativeHeight = 0;
        long encodeMs = 0;
        var keptCount = Math.Min(budgetPlan.Count, tiles.Count);

        try
        {
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var native = new Bitmap(Math.Max(1, monitorBounds.Width), Math.Max(1, monitorBounds.Height));
                using (var graphics = Graphics.FromImage(native))
                {
                    graphics.CopyFromScreen(monitorBounds.Left, monitorBounds.Top, 0, 0, monitorBounds.Size, CopyPixelOperation.SourceCopy);
                }
                nativeWidth = native.Width;
                nativeHeight = native.Height;

                var encoder = ImageCodecInfo.GetImageEncoders().First(e =>
                    string.Equals(e.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase));
                var parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, BlockJpegQuality);

                for (var i = 0; i < keptCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var tile = tiles[i];
                    var target = budgetPlan[i];
                    var rel = new Rectangle(
                        tile.ScreenBounds.X - monitorBounds.X,
                        tile.ScreenBounds.Y - monitorBounds.Y,
                        tile.ScreenBounds.Width,
                        tile.ScreenBounds.Height);
                    rel.Intersect(new Rectangle(0, 0, native.Width, native.Height));
                    if (rel.Width <= 0 || rel.Height <= 0) continue;

                    Bitmap? cropped = null;
                    Bitmap? resized = null;
                    try
                    {
                        cropped = native.Clone(rel, native.PixelFormat);
                        Bitmap source;
                        if (target.Width != cropped.Width || target.Height != cropped.Height)
                        {
                            resized = new Bitmap(target.Width, target.Height);
                            using var g = Graphics.FromImage(resized);
                            g.InterpolationMode = target.Width > cropped.Width || target.Height > cropped.Height
                                ? InterpolationMode.HighQualityBicubic
                                : InterpolationMode.Bilinear;
                            g.DrawImage(cropped, 0, 0, resized.Width, resized.Height);
                            source = resized;
                        }
                        else
                        {
                            source = cropped;
                        }

                        DrawNormalizedGrid(source);
                        using var stream = new MemoryStream();
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        source.Save(stream, encoder, parameters);
                        watch.Stop();
                        encodeMs += watch.ElapsedMilliseconds;
                        var dataUri = "data:image/jpeg;base64," + Convert.ToBase64String(stream.ToArray());
                        ImageCostRegistry.Register(dataUri, source.Width, source.Height);
                        var tokens = ChatClient.EstimateImageTokens(source.Width, source.Height);
                        totalTokens += tokens;

                        captured.Add((tile, dataUri, source.Width, source.Height, tokens));
                    }
                    finally
                    {
                        resized?.Dispose();
                        cropped?.Dispose();
                    }
                }
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return EmptyBlockScan(effectiveRegion, monitorBounds, $"Error: block screenshot capture failed: {ex.Message}");
        }

        if (captured.Count > 0)
        {
            var entries = captured
                .Select(c => new BrowserViewGroupEntry(effectiveRegion, c.Tile.Crop, c.Tile.ScreenBounds, monitorBounds))
                .ToArray();
            var views = RegisterScreenshotViewGroup(entries);
            for (var i = 0; i < captured.Count; i++)
            {
                var c = captured[i];
                var viewId = i < views.Count ? views[i].ViewId : "";
                var label = DescribeBlock(c.Tile.BlockId, c.Tile.Column, c.Tile.Row, c.Tile.ScreenBounds, c.Tile.Crop);
                blocks.Add(new ScreenBlock(c.Tile.BlockId, c.Tile.Column, c.Tile.Row, viewId, c.Tile.Crop,
                    c.Tile.ScreenBounds, c.Width, c.Height, c.Tokens, label));
                images.Add(new BlockImage(c.Tile.BlockId, c.DataUri, c.Width, c.Height, c.Tokens));
            }
        }

        var focusCrop = ClampBlockFocus(focus);
        var manifest = new System.Text.StringBuilder();
        manifest.Append($"Block screenshot of the {RegionLabel(effectiveRegion)} screen: {cols}x{rows} grid, ")
            .Append($"{blocks.Count} of {tiles.Count} block(s) returned, {totalTokens} image tokens (cap {tokenCap}), ")
            .Append($"native {nativeWidth}x{nativeHeight}, encode {encodeMs}ms, focus {DescribeCrop(focusCrop)} ")
            .Append($"(origin {focusBounds.X},{focusBounds.Y} size {focusBounds.Width}x{focusBounds.Height} native pixels).");
        if (!string.IsNullOrEmpty(budgetNote)) manifest.Append(' ').Append(budgetNote);
        manifest.Append(" Each block is a separate image in the listed order and has its own view_id: ")
            .Append("pass this block's view_id with click_at/scroll_at/mouse_move aimed from that block; ")
            .Append("coordinates are normalized 0-1000 across that block image (0,0 top-left). ")
            .Append("A newer screenshot/scan or any action makes these view_ids stale and they are rejected.");
        foreach (var block in blocks)
        {
            manifest.Append($"\n- {block.BlockId}: {ScreenshotBlockViewHint(block.ViewId)} {block.Label}; " +
                            $"shown at {block.OutputWidth}x{block.OutputHeight} ({block.ImageTokens} image tokens).");
        }

        VisionLog?.Invoke(
            $"[app] screenshot blocks capture {blocks.Count}/{tiles.Count} blocks, {totalTokens} image tokens (cap {tokenCap}), " +
            $"native {nativeWidth}x{nativeHeight}, encode {encodeMs}ms");

        return new ScreenshotScan(
            effectiveRegion,
            monitorBounds,
            manifest.ToString(),
            blocks,
            images,
            totalTokens,
            budgetReduced,
            budgetNote);
    }
}
