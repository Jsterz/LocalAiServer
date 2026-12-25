using System;
using System.IO;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Source contract tests for Slice 2 of the confirmation pause behavior: the agent
/// no-progress countdown pauses while an interactive confirmation popup is open and
/// resumes as soon as the dialog closes (or throws), and the chat countdown label
/// reports the paused state to the user.
/// </summary>
public sealed class ConfirmationPauseTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string ChatControllerCode =
        File.ReadAllText(Path.Combine(RepoRoot, "Services", "ChatController.cs"));
    private static readonly string ChatViewCode =
        File.ReadAllText(Path.Combine(RepoRoot, "ChatView.xaml.cs"));

    [Fact]
    public void ChatController_ConfirmToolAsync_PausesBeforeDialogAndResumesInFinally()
    {
        var start = ChatControllerCode.IndexOf("private async Task<bool> ConfirmToolAsync", StringComparison.Ordinal);
        Assert.True(start >= 0, "ConfirmToolAsync was not found.");

        var end = ChatControllerCode.IndexOf("private void RenderPlanActivity", start, StringComparison.Ordinal);
        Assert.True(end > start, "Could not delimit ConfirmToolAsync.");
        var body = ChatControllerCode[start..end];

        var pause = body.IndexOf("_agentDeadline?.Pause();", StringComparison.Ordinal);
        var dialog = body.IndexOf("ConfirmDialog.Ask(owner!, action, detail)", StringComparison.Ordinal);
        var resume = body.IndexOf("_agentDeadline?.Resume();", StringComparison.Ordinal);
        var finallyBlock = body.IndexOf("finally", StringComparison.Ordinal);

        Assert.True(pause >= 0, "ConfirmToolAsync must pause the agent deadline.");
        Assert.True(dialog >= 0, "ConfirmToolAsync must still ask the confirmation dialog.");
        Assert.True(resume >= 0, "ConfirmToolAsync must resume the agent deadline.");
        Assert.True(pause < dialog, "The deadline must be paused before the confirmation dialog is awaited.");
        Assert.True(resume > dialog, "The deadline must be resumed after the confirmation dialog call.");
        Assert.True(finallyBlock > dialog && resume > finallyBlock,
            "The deadline resume must be the first statement of the finally block.");

        // The pause happens only on the interactive path: after both early auto-approve returns.
        var bypassReturn = body.IndexOf("return true;", StringComparison.Ordinal);
        Assert.True(bypassReturn >= 0 && pause > bypassReturn,
            "The pause must happen after the bypass auto-approve early return.");
        var approvedReturn = body.IndexOf("return true;", bypassReturn + 1, StringComparison.Ordinal);
        Assert.True(approvedReturn > bypassReturn && pause > approvedReturn,
            "The pause must happen after the already-approved auto-approve early return.");
    }

    [Fact]
    public void ChatController_ExposesAgentDeadlinePaused()
    {
        Assert.Contains("public bool AgentDeadlinePaused => _agentDeadline?.IsPaused == true;", ChatControllerCode);
    }

    [Fact]
    public void ChatView_UpdateAgentDeadlineText_ShowsPausedMessage()
    {
        var start = ChatViewCode.IndexOf("private void UpdateAgentDeadlineText", StringComparison.Ordinal);
        Assert.True(start >= 0, "UpdateAgentDeadlineText was not found.");
        var end = ChatViewCode.IndexOf("private void SyncDraftFromController", start, StringComparison.Ordinal);
        Assert.True(end > start, "Could not delimit UpdateAgentDeadlineText.");
        var body = ChatViewCode[start..end];

        Assert.Contains("if (_controller.AgentDeadlinePaused)", body);
        Assert.Contains("AgentDeadlineText.Text = \"Timeout paused while waiting for your confirmation\";", body);
        Assert.Contains("(Brush)FindResource(\"LabelBrush\")", body);
        Assert.Contains("AgentDeadlineText.Visibility = Visibility.Visible;", body);

        // The paused message must be handled before the countdown is computed.
        var pausedCheck = body.IndexOf("AgentDeadlinePaused", StringComparison.Ordinal);
        var countdown = body.IndexOf("AgentDeadlineRemaining", StringComparison.Ordinal);
        Assert.True(pausedCheck >= 0 && countdown > pausedCheck,
            "The paused branch must run before the remaining-time countdown is rendered.");
    }

    [Fact]
    public void ChatView_ContainsPausedCountdownText()
    {
        Assert.Contains("Timeout paused while waiting for your confirmation", ChatViewCode);
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LocalAiServer.csproj")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException(
                $"LocalAiServer.csproj was not found in any parent directory of {AppContext.BaseDirectory}.");
        }

        return directory.FullName;
    }
}
