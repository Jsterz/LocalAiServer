using System;
using System.Collections.Generic;
using System.Linq;

namespace LocalAiServer.Services;

/// <summary>One LAN network-chat client session (from the page's persistent client id).</summary>
public sealed class WebClientSession
{
    public required string Id { get; init; }
    public string Ip { get; set; } = "";
    public string Device { get; set; } = "";
    public string UserAgent { get; set; } = "";
    public DateTime FirstSeen { get; set; }
    public DateTime LastSeen { get; set; }
    public int Messages { get; set; }
    public long CharsStreamed { get; set; }
    public bool IsGenerating { get; set; }
}

/// <summary>
/// Process-wide usage counters feeding the Status tab: chat request counts/latency,
/// token usage when a provider reports it, and LAN browser sessions. Thread-safe;
/// updated by <see cref="ChatClient"/> and <see cref="WebChatServer"/> from any thread.
/// </summary>
public static class AppStatusService
{
    private static readonly object Gate = new();

    // Chat requests (desktop + browser, local + remote).
    public static int ChatRequests { get; private set; }
    public static int ChatErrors { get; private set; }
    public static long? LastLatencyMs { get; private set; }
    public static DateTime? LastChatAt { get; private set; }
    public static string LastChatTarget { get; private set; } = "";
    public static long PromptCharsSent { get; private set; }
    public static long ReplyCharsReceived { get; private set; }

    // Token usage reported by the provider (last request), when available.
    public static long? LastPromptTokens { get; private set; }
    public static long? LastCompletionTokens { get; private set; }
    public static long TotalPromptTokens { get; private set; }
    public static long TotalCompletionTokens { get; private set; }

    /// <summary>
    /// Drops the "last request" token counters shown by the Status context gauge, without
    /// touching the run totals. Called when the conversation is cleared so the gauge does
    /// not keep displaying a prompt from the discarded conversation until the next request.
    /// </summary>
    public static void ResetLastTokenUsage()
    {
        lock (Gate)
        {
            LastPromptTokens = null;
            LastCompletionTokens = null;
        }
    }

    // LAN web totals.
    public static long WebMessages { get; private set; }
    public static long WebCharsStreamed { get; private set; }
    public static int WebActiveGenerations { get; private set; }

    private static readonly Dictionary<string, WebClientSession> Sessions = new(StringComparer.OrdinalIgnoreCase);

    private static int _webClearEpoch;

    /// <summary>
    /// Bumped whenever the desktop chat is cleared; browser pages include it in their
    /// status poll and drop their own history when it changes, so Clear really does
    /// forget the conversation everywhere.
    /// </summary>
    public static int WebClearEpoch
    {
        get { lock (Gate) return _webClearEpoch; }
    }

    /// <summary>Forgets all remembered LAN browser sessions and bumps <see cref="WebClearEpoch"/>.</summary>
    public static void ClearWebSessions()
    {
        lock (Gate)
        {
            Sessions.Clear();
            _webClearEpoch++;
        }
    }

    public static void RecordChatStarted(string targetLabel, long promptChars)
    {
        lock (Gate)
        {
            ChatRequests++;
            LastChatTarget = targetLabel ?? "";
            PromptCharsSent += Math.Max(0, promptChars);
        }
    }

    public static void RecordChatCompleted(long latencyMs, long replyChars, long? promptTokens, long? completionTokens, bool isError)
    {
        lock (Gate)
        {
            LastLatencyMs = Math.Max(0, latencyMs);
            LastChatAt = DateTime.Now;
            ReplyCharsReceived += Math.Max(0, replyChars);
            if (isError) ChatErrors++;
            if (promptTokens is not null)
            {
                LastPromptTokens = promptTokens.Value;
                TotalPromptTokens += promptTokens.Value;
            }
            if (completionTokens is not null)
            {
                LastCompletionTokens = completionTokens.Value;
                TotalCompletionTokens += completionTokens.Value;
            }
        }
    }

    /// <summary>Creates/refreshes a web session and returns it (caller supplies identity from headers).</summary>
    public static WebClientSession WebSessionSeen(string id, string ip, string userAgent)
    {
        var safeId = SanitizeId(id);
        var now = DateTime.Now;
        lock (Gate)
        {
            if (!Sessions.TryGetValue(safeId, out var session))
            {
                session = new WebClientSession { Id = safeId, FirstSeen = now };
                Sessions[safeId] = session;
            }
            session.Ip = ip ?? "";
            session.UserAgent = Truncate(userAgent ?? "", 160);
            session.Device = DescribeDevice(userAgent ?? "");
            session.LastSeen = now;
            return session;
        }
    }

    public static void WebMessageSent(string id, long streamedChars)
    {
        var safeId = SanitizeId(id);
        lock (Gate)
        {
            WebMessages++;
            WebCharsStreamed += Math.Max(0, streamedChars);
            if (Sessions.TryGetValue(safeId, out var session))
            {
                session.Messages++;
                session.CharsStreamed += Math.Max(0, streamedChars);
                session.LastSeen = DateTime.Now;
            }
        }
    }

    public static void WebCharsAdded(string id, long streamedChars)
    {
        var safeId = SanitizeId(id);
        lock (Gate)
        {
            WebCharsStreamed += Math.Max(0, streamedChars);
            if (Sessions.TryGetValue(safeId, out var session))
            {
                session.CharsStreamed += Math.Max(0, streamedChars);
                session.LastSeen = DateTime.Now;
            }
        }
    }

    public static void WebGenerationStarted(string id)
    {
        var safeId = SanitizeId(id);
        lock (Gate)
        {
            WebActiveGenerations++;
            if (Sessions.TryGetValue(safeId, out var session))
            {
                session.IsGenerating = true;
                session.LastSeen = DateTime.Now;
            }
        }
    }

    public static void WebGenerationEnded(string id)
    {
        var safeId = SanitizeId(id);
        lock (Gate)
        {
            if (WebActiveGenerations > 0) WebActiveGenerations--;
            if (Sessions.TryGetValue(safeId, out var session))
            {
                session.IsGenerating = false;
                session.LastSeen = DateTime.Now;
            }
        }
    }

    /// <summary>Snapshot of sessions, most-recently-active first. Stale entries (24 h+) are dropped here.</summary>
    public static List<WebClientSession> WebSessionsSnapshot()
    {
        lock (Gate)
        {
            var cutoff = DateTime.Now.AddHours(-24);
            foreach (var stale in Sessions.Values
                         .Where(s => s.LastSeen < cutoff && !s.IsGenerating)
                         .Select(s => s.Id).ToList())
            {
                Sessions.Remove(stale);
            }
            return Sessions.Values
                           .OrderByDescending(s => s.LastSeen)
                           .Select(s => new WebClientSession
                           {
                               Id = s.Id,
                               Ip = s.Ip,
                               Device = s.Device,
                               UserAgent = s.UserAgent,
                               FirstSeen = s.FirstSeen,
                               LastSeen = s.LastSeen,
                               Messages = s.Messages,
                               CharsStreamed = s.CharsStreamed,
                               IsGenerating = s.IsGenerating
                           })
                           .ToList();
        }
    }

    public static int WebSessionCount
    {
        get { lock (Gate) return Sessions.Count; }
    }

    private static string SanitizeId(string? id)
    {
        var trimmed = (id ?? "").Trim();
        if (trimmed.Length == 0) return "unknown";
        var kept = new string(trimmed.Take(64).Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray());
        return kept.Length == 0 ? "unknown" : kept;
    }

    private static string DescribeDevice(string userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return "Unknown device";
        var ua = userAgent;
        var os = ua.Contains("Windows NT") ? "Windows"
            : ua.Contains("iPhone") ? "iPhone"
            : ua.Contains("iPad") ? "iPad"
            : ua.Contains("Android") ? "Android"
            : ua.Contains("Mac OS X") || ua.Contains("Macintosh") ? "macOS"
            : ua.Contains("Linux") ? "Linux"
            : "Other";
        var browser = ua.Contains("Edg/") ? "Edge"
            : ua.Contains("OPR/") || ua.Contains("Opera") ? "Opera"
            : ua.Contains("Firefox") ? "Firefox"
            : ua.Contains("Chrome/") || ua.Contains("CriOS") ? "Chrome"
            : ua.Contains("Safari") ? "Safari"
            : "";
        var kind = ua.Contains("Mobile") || ua.Contains("Android") && !ua.Contains("Tablet") ? "phone"
            : ua.Contains("iPad") || ua.Contains("Tablet") ? "tablet"
            : "computer";
        return browser.Length > 0 ? $"{kind} · {browser} · {os}" : $"{kind} · {os}";
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max];
}
