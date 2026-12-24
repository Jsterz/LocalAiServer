using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DomainToolResult = LocalAiServer.Services.ToolResult;
using HarnessToolResult = LocalAiServer.Services.Harness.ToolResult;

namespace LocalAiServer.Services.Harness.Tools;

/// <summary>
/// PC system and observation tools migrated out of the legacy switch. All are ReadOnly
/// and available in network chat; screenshot keeps the existing PcTools vision path.
/// </summary>
public static class SystemTools
{
    internal static readonly AsyncLocal<Action<string?, DomainToolResult>?> ScreenshotRegionHook = new();

    private static readonly object[] RawDefinitions =
    [
        new
        {
            type = "function",
            function = new
            {
                name = "system_info",
                description = "Get detailed specifications of the user's PC: operating system, CPU, RAM (total, free and modules), GPU(s) including NVIDIA VRAM, motherboard, BIOS, disks and drive free space, and uptime. Use this whenever the user asks about this computer's hardware or specifications.",
                parameters = new { type = "object", properties = new { } }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "list_processes",
                description = "List running processes on the user's PC with PID, process name, memory use and main window title when present, ordered by memory use. Optionally filter by process name (e.g. 'chrome'). READ-ONLY.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        name = new { type = "string", description = "Optional process name filter (case-insensitive)" },
                        limit = new { type = "integer", description = "Maximum processes to list (default 50, max 200)" }
                    }
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "display_info",
                description = "Describe the PC's displays (every monitor: number, primary flag, resolution, position, working area), the default audio output and its current volume/mute, and the default browser. Use before moving windows/fullscreening anything on a multi-monitor setup, or before setting volume.",
                parameters = new { type = "object", properties = new { } }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "list_windows",
                description = "List the visible top-level windows on this PC (title, app/pid, position/size, state, which is active, and which monitor). Minimized windows are listed with the monitor they will restore on. Identify windows by title (the numbering can change as windows open/close). Use it before activate_window/move_window/set_window_state, or to check what is already open.",
                parameters = new { type = "object", properties = new { } }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "get_volume",
                description = "Get the default audio output's current master volume (0-100 percent) and mute state.",
                parameters = new { type = "object", properties = new { } }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "screenshot",
                description = "Take a screenshot and look at it (the image is returned to you to see). Every screenshot and action result returns a view_id bound to its region, crop, physical bounds, target window, task epoch and selected-tab identity. Call this before clicking anything and after actions that change the screen, to verify the result. Coordinates for click_at/scroll_at are normalized 0-1000 across the returned image and MUST be passed with that image's view_id: a newer screenshot/action image makes older view_ids stale and they are rejected (an older crop/view is never silently reused). Before choosing a monitor, read the live Display layout in the PC environment (it lists every monitor's app number, relative position, orientation, resolution, and Windows display number; do not assume a 3-monitor or portrait layout). Use monitor to target one physical display ('primary', '1', '2', ... for the 2nd monitor, etc., see display_info for the layout) or region 'virtual' for all monitors at once. The default is the PRIMARY monitor only: if the app/window you need is not visible there, it is most likely on another monitor (or behind this app), NOT failed to open - use open_url/open_application's reported monitor, or check list_windows (each window is labelled with its monitor) and display_info, activate the window, and screenshot its monitor. To read a small control (a dropdown label, a bookmark name), pass crop_x/crop_y/crop_width/crop_height (normalized 0-1000 over the chosen monitor) to get a zoomed view; the zoom/crop belongs to that returned view_id, so pass the view_id with click_at/scroll_at and omit crop_* (conflicting crop_* values are rejected). For a chained zoom (a tighter crop of the current image), pass view_id (the parent screenshot's view_id) together with crop_x/crop_y/crop_width/crop_height normalized 0-1000 over that parent view; the result carries a fresh view_id and parent_view_id, and stale/unknown parent view_ids are rejected. The overview is downscaled to a token-light cap while crops are taken from the native bitmap and upscaled within the cap. " + ChatClient.VisionTierGuidance,
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        region = new { type = "string", description = "Legacy screen choice: 'primary' (default) or 'virtual' (all monitors). Ignored when monitor is given." },
                        monitor = new { type = "string", description = "Which physical monitor: 'primary', '1', '2', … (1 = first/primary monitor; app monitor numbers, not Windows display numbers - see the live Display layout). Takes precedence over region." },
                        view_id = new { type = "string", description = "Optional parent view_id for chained zoom: with crop_*, the crop is normalized 0-1000 over that parent view's bounds instead of the full monitor. Stale/unknown view_ids are rejected. Omit for a normal screenshot." },
                        crop_x = new { type = "number", description = "Optional zoom crop: left edge, normalized 0-1000 over the chosen monitor (omit all crop_* for a full-monitor screenshot)" },
                        crop_y = new { type = "number", description = "Optional zoom crop: top edge, normalized 0-1000 over the chosen monitor" },
                        crop_width = new { type = "number", description = "Optional zoom crop: width in normalized units (default: to the monitor's right edge)" },
                        crop_height = new { type = "number", description = "Optional zoom crop: height in normalized units (default: to the monitor's bottom edge)" }
                    }
                }
            }
        },
    ];

    public static IReadOnlyList<ITool> All()
    {
        var definitions = BuildDefinitions();
        return
        [
            Create(definitions["system_info"], async (args, context, ct) =>
            {
                context.Log?.Invoke("[app] system_info");
                var result = new DomainToolResult(await PcTools.SystemInfoAsync(ct).ConfigureAwait(false));
                return Rich(context, result);
            }),

            Create(definitions["list_processes"], (args, context, ct) =>
            {
                var nameFilter = Str(args, "name");
                var limit = (int)Num(args, "limit", 50);
                context.Log?.Invoke($"[app] list_processes: name=\"{nameFilter}\" limit={limit}");
                var result = new DomainToolResult(PcTools.ListProcesses(nameFilter, limit));
                return Task.FromResult(Rich(context, result));
            }),

            Create(definitions["display_info"], async (args, context, ct) =>
            {
                context.Log?.Invoke("[app] display_info");
                var text = await Task.Run(() => EnvironmentProbe.Summary(), ct).ConfigureAwait(false);
                return Rich(context, new DomainToolResult(text));
            }),

            Create(definitions["list_windows"], (args, context, ct) =>
            {
                context.Log?.Invoke("[app] list_windows");
                var result = new DomainToolResult(WindowTools.ListWindows());
                return Task.FromResult(Rich(context, result));
            }),

            Create(definitions["get_volume"], async (args, context, ct) =>
            {
                context.Log?.Invoke("[app] get_volume");
                var volume = await Task.Run(() => AudioControl.GetVolume(), ct).ConfigureAwait(false);
                return Rich(context, new DomainToolResult(FormatVolume(volume)));
            }),

            Create(definitions["screenshot"], async (args, context, ct) =>
            {
                var result = await ExecuteScreenshotAsync(args, context, ct).ConfigureAwait(false);
                return Rich(context, result);
            })
        ];
    }

    internal static async Task<DomainToolResult> ExecuteScreenshotAsync(
        JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        if (!TryParseCrop(args, out var crop, out var cropError))
        {
            context.Log?.Invoke($"[app] screenshot: invalid crop_* ({cropError})");
            return new DomainToolResult(
                $"Error: invalid crop_* values: {cropError} Omit crop_* for a full-monitor screenshot.");
        }

        var monitor = Str(args, "monitor");
        var region = !string.IsNullOrWhiteSpace(monitor) ? monitor : Str(args, "region");
        var parentViewId = Str(args, "view_id");
        BrowserViewRecord? parentView = null;
        if (!string.IsNullOrWhiteSpace(parentViewId))
        {
            if (crop is null)
            {
                context.Log?.Invoke("[app] screenshot: chained zoom missing crop_*");
                return new DomainToolResult(
                    "Error: a chained zoom needs crop_x/crop_y/crop_width/crop_height normalized 0-1000 over the parent view. Pass crop_* together with view_id, or omit view_id for a full-monitor screenshot.");
            }

            if (!PcTools.TryResolveZoomParent(parentViewId, region, out var resolvedParent, out var parentError))
            {
                context.Log?.Invoke($"[app] screenshot: zoom parent rejected ({parentError})");
                return new DomainToolResult(parentError);
            }

            parentView = resolvedParent;
            region = resolvedParent.Region;
        }

        context.Log?.Invoke($"[app] screenshot: {(string.IsNullOrWhiteSpace(region) ? "primary" : region)}" +
                            (crop is { } zoom ? $" (zoomed {PcTools.DescribeCrop(zoom)}{(parentView is { } pv ? $" from view_id {pv.ViewId}" : "")})" : ""));
        var shot = await PcTools.CaptureScreenshotAsync(region, crop, parentView).ConfigureAwait(false);
        var imageTokens = ChatClient.EstimateImageTokens(shot.Width, shot.Height);
        context.Log?.Invoke($"[app] screenshot captured {shot.Width}x{shot.Height} (native {shot.NativeWidth}x{shot.NativeHeight}, encode {shot.EncodeMs}ms, image_tokens={imageTokens}, shown to the model)" +
                            (shot.Crop is { } taken ? $" (zoomed {PcTools.DescribeCrop(taken)} on {NormalizeRegion(region)})" : ""));
        var screenshotResult = new DomainToolResult(shot.Text, shot.ImageDataUri, ViewId: shot.ViewId,
            ImageWidth: shot.Width, ImageHeight: shot.Height);
        ScreenshotRegionHook.Value?.Invoke(region, screenshotResult);
        return screenshotResult;
    }

    private static Dictionary<string, ToolDefinition> BuildDefinitions()
    {
        var definitions = new Dictionary<string, ToolDefinition>(StringComparer.Ordinal);
        foreach (var raw in RawDefinitions)
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(raw));
            var function = document.RootElement.GetProperty("function");
            var name = function.TryGetProperty("name", out var nameElement) ? nameElement.GetString() ?? "" : "";
            var description = function.TryGetProperty("description", out var descriptionElement)
                ? descriptionElement.GetString() ?? ""
                : "";
            var parameters = function.TryGetProperty("parameters", out var parametersElement)
                ? parametersElement.Clone()
                : EmptyParameters();
            definitions[name] = new ToolDefinition(name, description, parameters);
        }

        return definitions;
    }

    private static JsonElement EmptyParameters()
    {
        using var document = JsonDocument.Parse("{\"type\":\"object\",\"properties\":{}}");
        return document.RootElement.Clone();
    }

    private static ITool Create(
        ToolDefinition definition,
        Func<JsonElement, ToolContext, CancellationToken, Task<HarnessToolResult>> execute) =>
        new SystemTool(definition, execute);

    private static HarnessToolResult Rich(ToolContext context, DomainToolResult result)
    {
        LocalAiServer.Services.Harness.BridgeCallStates.SetResult(context, result);
        return new HarnessToolResult(true, result.Text);
    }

    private static bool TryParseCrop(JsonElement args, out PcTools.ScreenshotCrop? crop, out string error)
    {
        crop = null;
        error = "";
        double? Opt(string name)
        {
            var value = Num(args, name, double.NaN);
            return double.IsFinite(value) ? value : null;
        }

        var x = Opt("crop_x");
        var y = Opt("crop_y");
        var width = Opt("crop_width");
        var height = Opt("crop_height");
        if (x is null && y is null && width is null && height is null) return true;
        if (!PcTools.ScreenshotCrop.TryNormalize(x, y, width, height, out var parsed, out error)) return false;
        crop = parsed;
        return true;
    }

    private static string NormalizeRegion(string? region) =>
        string.IsNullOrWhiteSpace(region) ? "primary" : region.Trim();

    private static string FormatVolume(AudioControl.VolumeState volume) =>
        volume.Success
            ? $"{volume.Device}: volume {volume.Percent:0}%, {(volume.Muted ? "muted" : "not muted")}."
            : $"Error: audio control failed ({volume.Error}). The volume could not be read/changed; continue without it or use run_command.";

    private static string Str(JsonElement args, string name)
    {
        if (args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? "";
        }

        return "";
    }

    private static double Num(JsonElement args, string name, double fallback)
    {
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value))
        {
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String &&
                double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return fallback;
    }

    private sealed class SystemTool : ITool
    {
        private readonly Func<JsonElement, ToolContext, CancellationToken, Task<HarnessToolResult>> _execute;

        public SystemTool(
            ToolDefinition definition,
            Func<JsonElement, ToolContext, CancellationToken, Task<HarnessToolResult>> execute)
        {
            Definition = definition;
            _execute = execute;
        }

        public string Name => Definition.Name;

        public string Description => Definition.Description;

        public ToolDefinition Definition { get; }

        public RiskLevel Risk => RiskLevel.ReadOnly;

        public bool AlwaysAsk => false;

        public bool NetworkAvailable => true;

        public Task<HarnessToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken) =>
            _execute(args, context, cancellationToken);
    }
}