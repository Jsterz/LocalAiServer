using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LocalAiServer.Services;

/// <summary>
/// Finds basalt.exe on the PATH, next to the models folder, or in a common
/// manual-install location, in the usual release-archive layout
/// (&lt;root&gt;\basalt-vX.Y.Z-windows-x64\bin\basalt.exe).
/// </summary>
public static class BasaltLocator
{
    private const string ExeName = "basalt.exe";

    public static string? FindBasalt(string? modelsFolder, string? lastModelPath = null, string? enginesFolder = null)
    {
        // 1. PATH
        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var rawDir in pathVariable.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = rawDir.Trim().Trim('"');
            if (dir.Length == 0) continue;
            try
            {
                var candidate = Path.Combine(dir, ExeName);
                if (EngineCatalog.IsUsableExecutableFile(candidate)) return candidate;
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }

        // 2. Models folder, its parent, the last model's folder, and the common
        // manual-install locations (and release folders inside them). The common
        // roots matter when settings were reset (e.g. Clean deletes the settings
        // JSON, so the models folder falls back to %USERPROFILE%\models while
        // Basalt still sits in C:\Development\AiModel).
        var roots = new List<string>();

        void AddRoot(string? root)
        {
            if (!string.IsNullOrWhiteSpace(root) &&
                !roots.Contains(root, StringComparer.OrdinalIgnoreCase))
            {
                roots.Add(root);
            }
        }

        AddRoot(modelsFolder);
        try
        {
            if (!string.IsNullOrWhiteSpace(modelsFolder))
            {
                AddRoot(Path.GetDirectoryName(modelsFolder));
            }
        }
        catch
        {
            // Ignore malformed model folder paths.
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(lastModelPath))
            {
                var lastModelDir = Path.GetDirectoryName(lastModelPath);
                AddRoot(lastModelDir);
                AddRoot(Path.GetDirectoryName(lastModelDir));
            }
        }
        catch
        {
            // Ignore malformed last-model paths.
        }

        AddRoot(enginesFolder);
        AddRoot(@"C:\Basalt");
        AddRoot(@"C:\Development\AiModel");
        AddRoot(@"C:\Development");
        AddRoot(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Basalt"));

        foreach (var root in roots)
        {
            try
            {
                var direct = new[]
                {
                    Path.Combine(root, ExeName),
                    Path.Combine(root, "bin", ExeName)
                };

                foreach (var candidate in direct)
                {
                    if (EngineCatalog.IsUsableExecutableFile(candidate)) return candidate;
                }

                foreach (var dir in Directory.EnumerateDirectories(root, "basalt*").OrderByDescending(d => d))
                {
                    var nested = Path.Combine(dir, "bin", ExeName);
                    if (EngineCatalog.IsUsableExecutableFile(nested)) return nested;

                    nested = Path.Combine(dir, ExeName);
                    if (EngineCatalog.IsUsableExecutableFile(nested)) return nested;
                }
            }
            catch
            {
                // Ignore malformed roots and access errors; keep checking the rest.
            }
        }

        return null;
    }
}
