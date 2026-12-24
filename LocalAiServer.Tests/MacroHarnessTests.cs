using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using LocalAiServer.Services.Harness;
using LocalAiServer.Services.Harness.Tools;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Slice 8: macros exposed as harness tools (list_macros/run_macro), their policy
/// metadata, unknown-name behavior, catalog text and per-macro confirmation policy.
/// </summary>
public sealed class MacroHarnessTests
{
    private sealed class FakeClipboard : IMacroClipboard
    {
        public string? Stored;
        public string? GetText() => Stored;
        public void SetText(string text) => Stored = text;
    }

    private static ITool Tool(string name) => MacroTools.All().Single(t => t.Name == name);

    private static ToolContext CreateContext(
        Action<string> log,
        Func<string, string, bool, CancellationToken, Task<bool>>? confirm = null)
    {
        return new ToolContext(
            confirm: confirm ?? ((_, _, _, _) => Task.FromResult(true)),
            log: log,
            allowedFolders: null,
            networkReadOnly: false,
            artifacts: null!,
            settings: new AppSettings());
    }

    [Fact]
    public void MacroTools_Metadata_MatchesPolicyRules()
    {
        var list = Tool("list_macros");
        Assert.Equal(RiskLevel.ReadOnly, list.Risk);
        Assert.False(list.NetworkAvailable);

        var run = Tool("run_macro");
        Assert.Equal(RiskLevel.RequiresApproval, run.Risk);
        Assert.False(run.NetworkAvailable);
    }

    [Fact]
    public async Task ListMacros_ReturnsCatalogAndLogs()
    {
        var logs = new List<string>();
        using var doc = JsonDocument.Parse("{}");
        var result = await Tool("list_macros").ExecuteAsync(doc.RootElement.Clone(), CreateContext(logs.Add), CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Contains(ToolMacros.CatalogText(), result.Summary);
        foreach (var macro in ToolMacros.All)
        {
            Assert.Contains(macro.Name, result.Summary);
            Assert.Contains(macro.Summary, result.Summary);
        }
        Assert.Contains("Next: call run_macro", result.Summary);
        Assert.Contains(logs, line => line == "[app] list_macros");
    }

    [Fact]
    public async Task RunMacro_UnknownName_ReturnsOkFalseWithExistingErrorText()
    {
        var logs = new List<string>();
        var confirms = 0;
        using var doc = JsonDocument.Parse("{\"name\":\"no_such_macro\"}");
        var result = await Tool("run_macro").ExecuteAsync(
            doc.RootElement.Clone(),
            CreateContext(logs.Add, (_, _, _, _) => { confirms++; return Task.FromResult(true); }),
            CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(ToolMacros.UnknownMacroMessage("no_such_macro"), result.Summary);
        Assert.Contains("unknown macro", result.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("list_macros", result.Summary);
        Assert.Equal(0, confirms);
        Assert.Contains(logs, line => line.Contains("macro no_such_macro", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RunMacro_MalformedArguments_ReturnsOkFalseWithoutConfirming()
    {
        var logs = new List<string>();
        var confirms = 0;
        using var doc = JsonDocument.Parse("{\"name\":\"open_bookmark\",\"arguments\":\"{bad json\"}");
        var result = await Tool("run_macro").ExecuteAsync(
            doc.RootElement.Clone(),
            CreateContext(logs.Add, (_, _, _, _) => { confirms++; return Task.FromResult(true); }),
            CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("invalid", result.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("list_macros", result.Summary);
        Assert.Equal(0, confirms);
    }

    [Fact]
    public async Task RunMacro_ConfirmationMirrorsPerMacroPolicyAtCallTime()
    {
        var logs = new List<string>();
        var search = new Func<string, CancellationToken, Task<IReadOnlyList<MacroSearchResult>>>(
            (_, _) => Task.FromResult<IReadOnlyList<MacroSearchResult>>(Array.Empty<MacroSearchResult>()));
        var readOnlyContext = new MacroContext { Log = logs.Add, SearchAsync = search };

        var readOnlyConfirms = 0;
        bool? readOnlyAlwaysAsk = null;
        var previous = MacroTools.MacroContextFactory.Value;
        try
        {
            MacroTools.MacroContextFactory.Value = () => readOnlyContext;
            using var readOnlyArgs = JsonDocument.Parse("{\"name\":\"news_brief\",\"arguments\":\"{\\\"topic\\\":\\\"local ai\\\"}\"}");
            var readOnly = await Tool("run_macro").ExecuteAsync(
                readOnlyArgs.RootElement.Clone(),
                CreateContext(logs.Add, (_, _, alwaysAsk, _) =>
                {
                    readOnlyConfirms++;
                    readOnlyAlwaysAsk = alwaysAsk;
                    return Task.FromResult(true);
                }),
                CancellationToken.None);
            Assert.True(readOnly.Ok);
            Assert.Equal(0, readOnlyConfirms);
            Assert.Null(readOnlyAlwaysAsk);
            Assert.Contains("No http/https search results", readOnly.Summary);

            var clipboard = new FakeClipboard { Stored = "some clipboard text" };
            var alwaysAskContext = new MacroContext { Log = logs.Add, Clipboard = clipboard };
            MacroTools.MacroContextFactory.Value = () => alwaysAskContext;
            var alwaysAskConfirms = 0;
            var capturedAction = "";
            var capturedDetail = "";
            var capturedAlwaysAsk = false;
            using var clipboardArgs = JsonDocument.Parse("{\"name\":\"clipboard_read\",\"arguments\":\"{}\"}");
            var sensitive = await Tool("run_macro").ExecuteAsync(
                clipboardArgs.RootElement.Clone(),
                CreateContext(logs.Add, (action, detail, alwaysAsk, _) =>
                {
                    alwaysAskConfirms++;
                    capturedAction = action;
                    capturedDetail = detail;
                    capturedAlwaysAsk = alwaysAsk;
                    return Task.FromResult(true);
                }),
                CancellationToken.None);

            Assert.True(sensitive.Ok);
            Assert.Equal(1, alwaysAskConfirms);
            Assert.Equal("Run macro clipboard_read", capturedAction);
            Assert.True(capturedAlwaysAsk);
            Assert.Contains("Clipboard text", sensitive.Summary);
            Assert.False(string.IsNullOrWhiteSpace(capturedDetail));
        }
        finally
        {
            MacroTools.MacroContextFactory.Value = previous;
        }
    }
}
