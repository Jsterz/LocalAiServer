using System;
using System.Reflection;

namespace LocalAiServer;

/// <summary>App identity shown on the About page. The version text is derived from the assembly version.</summary>
public static class AppInfo
{
    public const string DeveloperName = "Jonathan Wong";

    public const string DeveloperTitle = "Embedded Firmware Developer · Melbourne, Australia";

    public const string WebsiteUrl = "https://jonathanwongpl.com/";

    /// <summary>Default filename for exported chat transcripts (desktop and quick-chat windows).</summary>
    public const string ChatExportFileName = "LocalAiServer-chat.txt";

    /// <summary>Default filename for exported app/server/system logs (main and status windows).</summary>
    public const string SystemLogExportFileName = "LocalAiServer-system.log";

    /// <summary>Display version, e.g. "v0.3" for assembly version 0.3.0 (a non-zero third part is kept: "v0.2.1").</summary>
    public static string VersionText { get; } = FormatVersion();

    private static string FormatVersion()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 1);
        var major = Math.Max(0, version.Major);
        var minor = Math.Max(0, version.Minor);
        var build = Math.Max(0, version.Build);
        return build == 0 ? $"v{major}.{minor}" : $"v{major}.{minor}.{build}";
    }
}
