using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAiServer.Services.Harness.Tools;

/// <summary>
/// File and content tools migrated out of the legacy switch: read/list/search tools are
/// ReadOnly (and available in network chat), write/edit/delete/download/open tools require
/// approval. Folder restriction and result text match the previous switch cases.
/// </summary>
public static class FileTools
{
    public static IReadOnlyList<ITool> All() =>
    [
        Create(
            "list_directory",
            "List the files and folders in a directory on the user's PC.",
            """{"type":"object","properties":{"path":{"type":"string","description":"Folder path (default: the user profile folder)"}}}""",
            RiskLevel.ReadOnly, networkAvailable: true,
            (args, context, _) =>
            {
                var path = Str(args, "path");
                context.Log?.Invoke($"[app] list_directory: {path}");
                var allowedFolders = context.AllowedFolders;
                if (allowedFolders is not null && string.IsNullOrWhiteSpace(path))
                {
                    return Task.FromResult(Text(
                        "Error: a path is required. Network chat can only read inside: " +
                        string.Join(", ", allowedFolders)));
                }

                return Task.FromResult(Text(PcTools.ListDirectory(path, allowedFolders)));
            }),

        Create(
            "find_files",
            "Search a folder tree on the user's PC for files whose names match a pattern such as '*.pdf' or '*report*'.",
            """{"type":"object","properties":{"folder":{"type":"string","description":"Folder to search in"},"pattern":{"type":"string","description":"File name pattern, e.g. *.pdf or *report*"}},"required":["folder","pattern"]}""",
            RiskLevel.ReadOnly, networkAvailable: true,
            (args, context, _) =>
            {
                var folder = Str(args, "folder");
                var pattern = Str(args, "pattern");
                context.Log?.Invoke($"[app] find_files: \"{pattern}\" in {folder}");
                return Task.FromResult(Text(PcTools.FindFiles(folder, pattern, context.AllowedFolders)));
            }),

        Create(
            "read_text_file",
            "Read the text content of a text file on the user's PC (notes, code, logs, config).",
            """{"type":"object","properties":{"path":{"type":"string","description":"Full path of the text file"}},"required":["path"]}""",
            RiskLevel.ReadOnly, networkAvailable: true,
            (args, context, _) =>
            {
                var filePath = Str(args, "path");
                context.Log?.Invoke($"[app] read_text_file: {filePath}");
                return Task.FromResult(Text(PcTools.ReadTextFile(filePath, context.AllowedFolders)));
            }),

        Create(
            "get_file_info",
            "Get metadata for one file or folder on the user's PC: full path, size, created/modified/accessed timestamps, attributes and read-only state. READ-ONLY.",
            """{"type":"object","properties":{"path":{"type":"string","description":"Full path of the file or folder"}},"required":["path"]}""",
            RiskLevel.ReadOnly, networkAvailable: true,
            (args, context, _) =>
            {
                var filePath = Str(args, "path");
                context.Log?.Invoke($"[app] get_file_info: {filePath}");
                return Task.FromResult(Text(PcTools.GetFileInfo(filePath, context.AllowedFolders)));
            }),

        Create(
            "search_text_files",
            "Search the text contents of files under a folder on the user's PC and return matching file:line snippets. Use this to find code, logs, notes or configuration by content before reading whole files; results are bounded. READ-ONLY.",
            """{"type":"object","properties":{"folder":{"type":"string","description":"Folder to search recursively"},"query":{"type":"string","description":"Text to find in file contents"},"pattern":{"type":"string","description":"Optional file name wildcard, e.g. *.cs or *.log (default *)"},"max_results":{"type":"integer","description":"Maximum matching lines to return (default 50, max 200)"},"case_sensitive":{"type":"boolean","description":"True for a case-sensitive search (default false)"}},"required":["folder","query"]}""",
            RiskLevel.ReadOnly, networkAvailable: true,
            (args, context, _) =>
            {
                var folder = Str(args, "folder");
                var query = Str(args, "query");
                var pattern = Str(args, "pattern");
                var maxResults = (int)Num(args, "max_results", 50);
                var caseSensitive = Bool(args, "case_sensitive");
                context.Log?.Invoke($"[app] search_text_files: \"{query}\" in {folder} pattern={pattern}");
                return Task.FromResult(Text(
                    PcTools.SearchTextFiles(folder, query, pattern, maxResults, caseSensitive, context.AllowedFolders)));
            }),

        Create(
            "write_text_file",
            "Create a new text file or completely overwrite an existing one with the given content. The user is asked to confirm before anything is written.",
            """{"type":"object","properties":{"path":{"type":"string","description":"Full path of the file to create or overwrite"},"content":{"type":"string","description":"The full text content to write"}},"required":["path","content"]}""",
            RiskLevel.RequiresApproval, networkAvailable: false,
            (args, context, _) =>
            {
                var path = Str(args, "path");
                var content = Str(args, "content");
                context.Log?.Invoke($"[app] write_text_file: {path}");
                return Task.FromResult(Text(PcTools.WriteTextFile(path, content)));
            }),

        Create(
            "edit_text_file",
            "Replace an exact snippet of text in an existing file. old_text must occur exactly once in the file. The user is asked to confirm before editing.",
            """{"type":"object","properties":{"path":{"type":"string","description":"Full path of the file to edit"},"old_text":{"type":"string","description":"The exact text to find and replace"},"new_text":{"type":"string","description":"The text to replace it with"}},"required":["path","old_text","new_text"]}""",
            RiskLevel.RequiresApproval, networkAvailable: false,
            (args, context, _) =>
            {
                var path = Str(args, "path");
                var oldText = Str(args, "old_text");
                var newText = Str(args, "new_text");
                context.Log?.Invoke($"[app] edit_text_file: {path}");
                return Task.FromResult(Text(PcTools.EditTextFile(path, oldText, newText)));
            }),

        Create(
            "append_text_file",
            "Append text to the end of a file on the user's PC, creating the file and parent folders if needed. The user is asked to confirm before appending.",
            """{"type":"object","properties":{"path":{"type":"string","description":"Full path of the file"},"content":{"type":"string","description":"Text to append"}},"required":["path","content"]}""",
            RiskLevel.RequiresApproval, networkAvailable: false,
            (args, context, _) =>
            {
                var path = Str(args, "path");
                var content = Str(args, "content");
                context.Log?.Invoke($"[app] append_text_file: {path}");
                return Task.FromResult(Text(PcTools.AppendTextFile(path, content)));
            }),

        Create(
            "copy_file",
            "Copy a file to a new location on the user's PC. Fails if the destination exists unless overwrite is true. The user is asked to confirm first.",
            """{"type":"object","properties":{"source":{"type":"string","description":"Full path of the existing source file"},"destination":{"type":"string","description":"Full path of the copy to create"},"overwrite":{"type":"boolean","description":"True to replace an existing destination file (default false)"}},"required":["source","destination"]}""",
            RiskLevel.RequiresApproval, networkAvailable: false,
            (args, context, _) =>
            {
                var source = Str(args, "source");
                var destination = Str(args, "destination");
                var overwrite = Bool(args, "overwrite");
                context.Log?.Invoke($"[app] copy_file: {source} -> {destination}");
                return Task.FromResult(Text(PcTools.CopyFile(source, destination, overwrite)));
            }),

        Create(
            "move_file",
            "Move or rename a file on the user's PC. Fails if the destination exists unless overwrite is true. The user is asked to confirm first.",
            """{"type":"object","properties":{"source":{"type":"string","description":"Full path of the existing source file"},"destination":{"type":"string","description":"New full path (folder and file name)"},"overwrite":{"type":"boolean","description":"True to replace an existing destination file (default false)"}},"required":["source","destination"]}""",
            RiskLevel.RequiresApproval, networkAvailable: false,
            (args, context, _) =>
            {
                var source = Str(args, "source");
                var destination = Str(args, "destination");
                var overwrite = Bool(args, "overwrite");
                context.Log?.Invoke($"[app] move_file: {source} -> {destination}");
                return Task.FromResult(Text(PcTools.MoveFile(source, destination, overwrite)));
            }),

        Create(
            "delete_file",
            "Permanently delete a file from the user's PC. The user is asked to confirm before anything is deleted.",
            """{"type":"object","properties":{"path":{"type":"string","description":"Full path of the file to delete"}},"required":["path"]}""",
            RiskLevel.RequiresApproval, networkAvailable: false,
            (args, context, _) =>
            {
                var path = Str(args, "path");
                context.Log?.Invoke($"[app] delete_file: {path}");
                return Task.FromResult(Text(PcTools.DeleteFile(path)));
            }),

        Create(
            "create_directory",
            "Create a folder (including parent folders) on the user's PC. The user is asked to confirm before creating it.",
            """{"type":"object","properties":{"path":{"type":"string","description":"Full path of the folder to create"}},"required":["path"]}""",
            RiskLevel.RequiresApproval, networkAvailable: false,
            (args, context, _) =>
            {
                var path = Str(args, "path");
                context.Log?.Invoke($"[app] create_directory: {path}");
                return Task.FromResult(Text(PcTools.CreateDirectory(path)));
            }),

        Create(
            "download_file",
            "Download a file from a URL to a destination path on the user's PC. If url is omitted, generates a random 1 MiB test file at the destination instead. The user is asked to confirm before downloading.",
            """{"type":"object","properties":{"url":{"type":"string","description":"The URL to download (omit to generate a 1 MiB test file)"},"destination":{"type":"string","description":"Full path where the file should be saved"}},"required":["destination"]}""",
            RiskLevel.RequiresApproval, networkAvailable: false,
            async (args, context, ct) =>
            {
                var url = Str(args, "url");
                var destination = Str(args, "destination");
                context.Log?.Invoke($"[app] download_file: {destination}");
                return Text(await PcTools.DownloadFileAsync(url, destination, ct));
            }),

        Create(
            "open_file",
            "Open a local file or folder on the user's PC with its default Windows application (for example a document in its editor or a folder in File Explorer). The user is asked to confirm before opening.",
            """{"type":"object","properties":{"path":{"type":"string","description":"Full path of the file or folder to open"}},"required":["path"]}""",
            RiskLevel.RequiresApproval, networkAvailable: false,
            (args, context, _) =>
            {
                var path = Str(args, "path");
                context.Log?.Invoke($"[app] open_file: {path}");
                return Task.FromResult(Text(PcTools.OpenFile(path)));
            })
    ];

    private static ITool Create(
        string name,
        string description,
        string parametersJson,
        RiskLevel risk,
        bool networkAvailable,
        Func<JsonElement, ToolContext, CancellationToken, Task<ToolResult>> execute)
    {
        using var document = JsonDocument.Parse(parametersJson);
        var parameters = document.RootElement.Clone();
        return new FileTool(new ToolDefinition(name, description, parameters), risk, networkAvailable, execute);
    }

    private static ToolResult Text(string text) => new(true, text);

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

    private static bool Bool(JsonElement args, string name)
    {
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value))
        {
            if (value.ValueKind == JsonValueKind.True) return true;
            if (value.ValueKind == JsonValueKind.String &&
                bool.TryParse(value.GetString(), out var parsed))
            {
                return parsed;
            }
        }

        return false;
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

    private sealed class FileTool : ITool
    {
        private readonly Func<JsonElement, ToolContext, CancellationToken, Task<ToolResult>> _execute;

        public FileTool(
            ToolDefinition definition,
            RiskLevel risk,
            bool networkAvailable,
            Func<JsonElement, ToolContext, CancellationToken, Task<ToolResult>> execute)
        {
            Definition = definition;
            Risk = risk;
            NetworkAvailable = networkAvailable;
            _execute = execute;
        }

        public string Name => Definition.Name;

        public string Description => Definition.Description;

        public ToolDefinition Definition { get; }

        public RiskLevel Risk { get; }

        public bool AlwaysAsk => false;

        public bool NetworkAvailable { get; }

        public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken) =>
            _execute(args, context, cancellationToken);
    }
}
