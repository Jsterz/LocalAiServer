using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAiServer.Services.Harness;

/// <summary>Stores full tool output on disk so chat history only needs a compact reference.</summary>
public interface IArtifactStore
{
    Task<ArtifactRef> SaveAsync(string kind, string fileName, byte[] content, CancellationToken ct);

    Task<ArtifactRef> SaveTextAsync(string kind, string fileName, string text, CancellationToken ct);
}

/// <summary>Compact reference to a saved artifact; <see cref="RelativePath"/> is relative to the store root using forward slashes.</summary>
public sealed record ArtifactRef(string Id, string RelativePath, string Kind, long Bytes);

/// <summary>
/// File-backed artifact store under one root folder. Creates the folder on demand,
/// never overwrites an existing artifact (adds -1, -2, ... suffixes) and refuses
/// paths that could escape the root.
/// </summary>
public sealed class ArtifactStore : IArtifactStore
{
    private const int MaxCollisionSuffix = 10_000;

    public ArtifactStore(string rootFolder)
    {
        if (string.IsNullOrWhiteSpace(rootFolder))
        {
            throw new ArgumentException("Artifact root folder is required.", nameof(rootFolder));
        }

        RootFolder = Path.GetFullPath(rootFolder.Trim());
    }

    public string RootFolder { get; }

    public async Task<ArtifactRef> SaveAsync(string kind, string fileName, byte[] content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        ct.ThrowIfCancellationRequested();

        var safeKind = SanitizeSegment(kind, "artifact");
        var safeName = SanitizeFileName(fileName);
        if (safeName.Length == 0)
        {
            safeName = "artifact";
        }

        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

        var kindFolder = Path.Combine(RootFolder, safeKind);
        var rootWithSeparator = RootFolder.EndsWith(Path.DirectorySeparatorChar)
            ? RootFolder
            : RootFolder + Path.DirectorySeparatorChar;

        var extension = Path.GetExtension(safeName);
        var stem = Path.GetFileNameWithoutExtension(safeName);
        if (stem.Length == 0)
        {
            stem = "artifact";
        }

        Directory.CreateDirectory(kindFolder);

        for (var suffix = 0; suffix <= MaxCollisionSuffix; suffix++)
        {
            ct.ThrowIfCancellationRequested();

            var candidateName = suffix == 0 ? safeName : $"{stem}-{suffix}{extension}";
            var candidatePath = Path.GetFullPath(Path.Combine(kindFolder, candidateName));
            if (!candidatePath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("Artifact path escapes the artifact root.");
            }

            FileStream stream;
            try
            {
                stream = new FileStream(candidatePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            }
            catch (IOException) when (File.Exists(candidatePath))
            {
                continue;
            }

            try
            {
                await using (stream)
                {
                    await stream.WriteAsync(content.AsMemory(), ct);
                }
            }
            catch
            {
                // Never leave a partial artifact behind.
                try { File.Delete(candidatePath); } catch { }
                throw;
            }

            var relative = $"{safeKind}/{Path.GetFileName(candidatePath)}";
            return new ArtifactRef(id, relative, safeKind, content.LongLength);
        }

        throw new IOException("Could not allocate a unique artifact file name.");
    }

    public Task<ArtifactRef> SaveTextAsync(string kind, string fileName, string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        return SaveAsync(kind, fileName, Encoding.UTF8.GetBytes(text), ct);
    }

    private static string SanitizeSegment(string? value, string fallback)
    {
        var name = SanitizeFileName(value);
        return name.Length == 0 ? fallback : name;
    }

    private static string SanitizeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return "";
        }

        // Keep only the last path segment so no directory traversal can survive.
        var name = Path.GetFileName(fileName.Replace('\\', '/').Trim());
        if (name is "." or "..")
        {
            return "";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            builder.Append(Array.IndexOf(invalid, ch) >= 0 || ch == '/' || ch == '\\' ? '_' : ch);
        }

        return builder.ToString().Trim().TrimEnd('.');
    }
}
