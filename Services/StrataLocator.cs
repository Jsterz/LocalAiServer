using System;
using System.IO;
using System.Linq;

namespace LocalAiServer.Services;

/// <summary>
/// Finds the Strata CLI installed by the app (under the Engines folder) or by
/// Strata's own Windows installer (under %LOCALAPPDATA%\Strata\terminal\current).
/// </summary>
public static class StrataLocator
{
    private static readonly string[] LauncherNames = ["strata.exe", "strata.cmd"];

    public static string? FindStrata(string? enginesFolder, string? persistedPath = null)
    {
        if (!string.IsNullOrWhiteSpace(persistedPath) && EngineCatalog.IsUsableExecutableFile(persistedPath))
        {
            return persistedPath;
        }

        // Prefer the folder the app installs engines into, so a fresh install
        // there is picked over an older system-wide copy.
        try
        {
            if (!string.IsNullOrWhiteSpace(enginesFolder) && Directory.Exists(enginesFolder))
            {
                foreach (var name in LauncherNames)
                {
                    var found = Directory.EnumerateFiles(enginesFolder, name, SearchOption.AllDirectories)
                        .FirstOrDefault(EngineCatalog.IsUsableExecutableFile);
                    if (found is not null) return found;
                }
            }
        }
        catch
        {
            // A malformed/removed engine folder must not break detection.
        }

        var fromPath = FindOnPath();
        if (fromPath is not null) return fromPath;

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var installedDir = Path.Combine(localAppData, "Strata", "terminal", "current", "bin");
        foreach (var name in LauncherNames)
        {
            var installed = Path.Combine(installedDir, name);
            if (EngineCatalog.IsUsableExecutableFile(installed)) return installed;
        }

        return null;
    }

    private static string? FindOnPath()
    {
        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var rawDir in pathVariable.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = rawDir.Trim().Trim('"');
            if (dir.Length == 0) continue;
            foreach (var name in LauncherNames)
            {
                try
                {
                    var candidate = Path.Combine(dir, name);
                    if (EngineCatalog.IsUsableExecutableFile(candidate)) return candidate;
                }
                catch
                {
                    // Ignore malformed PATH entries.
                }
            }
        }

        return null;
    }
}
