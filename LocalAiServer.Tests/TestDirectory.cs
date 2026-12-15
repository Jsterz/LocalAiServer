using System;
using System.IO;

namespace LocalAiServer.Tests;

/// <summary>
/// A unique temp directory for a single test: created under
/// %TEMP%\LocalAiServer.Tests and recursively removed again on Dispose.
/// Later tests reuse this helper whenever they need real files on disk.
/// </summary>
internal sealed class TestDirectory : IDisposable
{
    /// <summary>Full path of the directory, which exists from the constructor onwards.</summary>
    public string Path { get; }

    public TestDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "LocalAiServer.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch
        {
            // Best effort: locked or read-only leftovers must never fail a test run.
        }
    }
}
