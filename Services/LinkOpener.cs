using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace LocalAiServer.Services;

/// <summary>What kind of action a chat link needs: browser, expanded image viewer, or download.</summary>
public enum LinkKind
{
    Web,
    Image,
    File
}

/// <summary>
/// Opens links found in chat messages. Only http/https URLs are accepted.
/// Web links go to the default browser, image links load into the expanded
/// image viewer, and file links download to the user's Downloads folder
/// (documents then open in their default app; executables are downloaded only).
/// </summary>
public static class LinkOpener
{
    private const long MaxImageBytes = 25 * 1024 * 1024;
    private const long MaxDownloadBytes = 500L * 1024 * 1024;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".tif", ".tiff", ".avif"
    };

    private static readonly HashSet<string> FileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".zip", ".rar", ".7z", ".tar", ".gz", ".doc", ".docx", ".xls", ".xlsx",
        ".ppt", ".pptx", ".csv", ".txt", ".md", ".rtf", ".odt", ".ods", ".odp",
        ".mp3", ".mp4", ".wav", ".mov", ".avi", ".mkv",
        ".exe", ".msi", ".dmg", ".pkg", ".iso", ".apk", ".jar",
        ".json", ".xml", ".log", ".ps1", ".bat", ".cmd", ".sh"
    };

    /// <summary>Extensions downloaded but never auto-opened.</summary>
    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".bat", ".cmd", ".ps1", ".scr", ".com", ".vbs", ".js",
        ".jar", ".apk", ".dmg", ".pkg", ".sh"
    };

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        return client;
    }

    public static bool IsHttpUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https";

    public static LinkKind Classify(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return LinkKind.Web;
        var extension = Path.GetExtension(uri.AbsolutePath);
        if (ImageExtensions.Contains(extension)) return LinkKind.Image;
        if (FileExtensions.Contains(extension)) return LinkKind.File;
        return LinkKind.Web;
    }

    public static bool IsSafeToOpenAfterDownload(string path) =>
        !ExecutableExtensions.Contains(Path.GetExtension(path));

    public static void OpenInBrowser(string url)
    {
        if (!IsHttpUrl(url)) throw new InvalidOperationException("Only http/https links can be opened.");
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    public static void OpenFile(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    /// <summary>Display name for a URL (last path segment, unescaped), or "download".</summary>
    public static string FileNameFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "download";
        var segment = uri.Segments.Length > 0 ? uri.Segments[^1].Trim('/') : "";
        string name;
        try { name = Uri.UnescapeDataString(segment); }
        catch { name = segment; }

        foreach (var ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_');
        name = name.Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(name) || name == "/" ? "download" : name;
    }

    /// <summary>Downloads <paramref name="url"/> into the user's Downloads folder (suffixing on clashes).</summary>
    public static async Task<string> DownloadAsync(string url, CancellationToken cancellationToken = default)
    {
        var downloads = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return await DownloadAsync(url, Http, downloads, MaxDownloadBytes, cancellationToken);
    }

    /// <summary>
    /// Downloads <paramref name="url"/> into <paramref name="downloadsFolder"/> with a byte cap.
    /// A failed, cancelled, timed out, or oversized download removes only the partial file it created.
    /// </summary>
    internal static async Task<string> DownloadAsync(
        string url,
        HttpClient client,
        string downloadsFolder,
        long maxDownloadBytes,
        CancellationToken cancellationToken)
    {
        if (!IsHttpUrl(url)) throw new InvalidOperationException("Only http/https links can be downloaded.");

        Directory.CreateDirectory(downloadsFolder);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var token = timeout.Token;

        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long declaredLength && declaredLength > maxDownloadBytes)
        {
            throw new InvalidOperationException("The file is too large to download.");
        }

        FileStream? file = null;
        string? createdPath = null;
        try
        {
            file = CreateUniqueFile(downloadsFolder, FileNameFromUrl(url));
            createdPath = file.Name;
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(), token)) > 0)
            {
                total += read;
                if (total > maxDownloadBytes)
                {
                    throw new InvalidOperationException("The file is too large to download.");
                }

                await file.WriteAsync(buffer.AsMemory(0, read), token);
            }

            await file.DisposeAsync();
            file = null;
            return createdPath;
        }
        catch
        {
            if (file is not null)
            {
                try { await file.DisposeAsync(); }
                catch { }
            }

            if (createdPath is not null)
            {
                try { File.Delete(createdPath); }
                catch { }
            }

            throw;
        }
    }

    /// <summary>Fetches an image URL and decodes it for the expanded viewer.</summary>
    public static async Task<BitmapImage> LoadImageAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!IsHttpUrl(url)) throw new InvalidOperationException("Only http/https image links can be opened.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));

        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxImageBytes)
        {
            throw new InvalidOperationException("The image is too large to open in chat.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var collected = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
        {
            if (collected.Length + read > MaxImageBytes)
            {
                throw new InvalidOperationException("The image is too large to open in chat.");
            }

            collected.Write(buffer, 0, read);
        }

        return ChatController.LoadBitmap(collected.ToArray());
    }

    private static FileStream CreateUniqueFile(string folder, string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var suffix = 0; ; suffix++)
        {
            var candidate = suffix == 0
                ? Path.Combine(folder, fileName)
                : Path.Combine(folder, $"{name} ({suffix}){extension}");
            try
            {
                return new FileStream(
                    candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            }
            catch (IOException) when (File.Exists(candidate))
            {
                // Another file took this name; try the next numeric suffix.
            }
        }
    }
}
