using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace LocalAiServer.Services;

/// <summary>One slash command advertised in chat / quick chat / network chat.</summary>
public sealed record ChatCommandInfo(string Name, string Usage, string Summary, bool NetworkChat);

/// <summary>
/// Pure slash-command catalog and helpers shared by the desktop chat controller
/// (main window + quick chat) and, for its read-only subset, the network chat page.
/// Parsing never throws; command handling keeps secrets out of logs.
/// </summary>
public static class ChatCommands
{
    public const string Prefix = "/";

    public static IReadOnlyList<ChatCommandInfo> All { get; } = new[]
    {
        new ChatCommandInfo("help", "/help", "Show this command list.", true),
        new ChatCommandInfo("export", "/export [chat|log|all]",
            "Write the chat transcript (default), server log, or both to the Log folder without a dialog. In network chat, downloads this conversation.", true),
        new ChatCommandInfo("clear", "/clear",
            "Clear the conversation (alias: /new).", true),
        new ChatCommandInfo("status", "/status",
            "Show engine/model/context, the last token speed and log usage.", true),
        new ChatCommandInfo("macros", "/macros",
            "List the built-in task macros with argument hints.", false),
        new ChatCommandInfo("macro", "/macro <name> [json]",
            "Run a built-in task macro directly, e.g. /macro play_playlist {\"name\":\"anime\",\"site\":\"youtube\"} (desktop/quick chat only; normal confirmations apply).", false),
        new ChatCommandInfo("train", "/train [status|start|stop]", "Run the generic self-training drills (desktop chat only): start, stop or show status.", false)
    };

    public static IReadOnlyDictionary<string, string> Aliases { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["new"] = "clear" };

    /// <summary>
    /// Parses "&lt;command&gt; &lt;args&gt;" text. Returns false for plain messages, a lone "/",
    /// or slash followed by a non-letter (so paths and math are not intercepted).
    /// </summary>
    public static bool TryParse(string? text, out string name, out string args)
    {
        name = "";
        args = "";
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length < 2 || trimmed[0] != '/') return false;

        var rest = trimmed[1..];
        var end = 0;
        while (end < rest.Length && !char.IsWhiteSpace(rest[end])) end++;
        var token = rest[..end];
        if (token.Length == 0 || !char.IsLetter(token[0])) return false;
        if (token.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '_' or '-'))) return false;

        name = token.ToLowerInvariant();
        args = rest[end..].Trim();
        return true;
    }

    /// <summary>Canonical command name for a case-insensitive alias or name; null when unknown.</summary>
    public static string? Resolve(string name)
    {
        var key = (name ?? "").Trim().ToLowerInvariant();
        if (Aliases.TryGetValue(key, out var alias)) return alias;
        return All.Any(command => string.Equals(command.Name, key, StringComparison.Ordinal))
            ? key
            : null;
    }

    public static string UnknownCommandText(string name) =>
        $"Unknown command /{(name ?? "").Trim().ToLowerInvariant()}. Type /help for the command list.";

    public static string HelpText(bool networkChat = false)
    {
        // One command per line: "• /usage — what it does". The old fixed-width
        // column padding relied on a monospace font; in the chat bubble's proportional
        // font the columns collapsed and long summaries wrapped back to the left edge,
        // making the list hard to read.
        var builder = new StringBuilder();
        builder.AppendLine(networkChat ? "Network chat commands:" : "Chat commands:");
        foreach (var command in All.Where(command => !networkChat || command.NetworkChat))
        {
            builder.AppendLine($"• {command.Usage} — {command.Summary}");
        }

        if (networkChat)
        {
            builder.AppendLine();
            builder.AppendLine("Macros (/macro, /macros) and host server-log export (/export log, /export all) are only available in desktop chat and quick chat.");
        }
        else
        {
            builder.AppendLine();
            builder.AppendLine("Examples: /export chat  ·  /export log  ·  /export all  ·  /macro play_playlist {\"name\":\"anime\"}");
        }
        return builder.ToString().TrimEnd();
    }

    /// <summary>Writes <paramref name="content"/> to a timestamped, non-overwriting file in <paramref name="folder"/>.</summary>
    public static bool TryWriteUniqueFile(
        string? folder, string baseName, string extension, string content, DateTime now,
        out string path, out string error)
    {
        path = "";
        error = "";
        try
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                error = "The Log folder is not configured.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(baseName))
            {
                error = "Export file name is empty.";
                return false;
            }
            var root = folder!.Trim();
            Directory.CreateDirectory(root);
            var safeBase = baseName.Trim();
            var safeExtension = extension.StartsWith('.') ? extension : "." + extension;
            var stamp = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var stem = safeBase + "-" + stamp;
            var candidate = Path.Combine(root, stem + safeExtension);
            var suffix = 2;
            while (File.Exists(candidate))
            {
                candidate = Path.Combine(root, stem + "-" + suffix.ToString(CultureInfo.InvariantCulture) + safeExtension);
                suffix++;
            }
            File.WriteAllText(candidate, content ?? "", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            path = candidate;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
