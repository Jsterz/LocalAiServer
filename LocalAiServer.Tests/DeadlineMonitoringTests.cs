using System.Collections.Generic;
using System.Threading;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class DeadlineMonitoringTests
{
    [Fact]
    public void AgentDeadlineTracker_RecordsTruncatesAndCollapsesProgressReason()
    {
        using var tracker = new AgentDeadlineTracker(60, CancellationToken.None);

        Assert.Equal("", tracker.LastProgressReason);

        tracker.ReportProgress("update_plan step 2 -> done");
        Assert.Equal("update_plan step 2 -> done", tracker.LastProgressReason);

        tracker.ReportProgress("  many   spaces\n here ");
        Assert.Equal("many spaces here", tracker.LastProgressReason);

        tracker.ReportProgress(new string('x', 200));
        var capped = tracker.LastProgressReason;
        Assert.Equal(120, capped.Length);
        Assert.Equal(new string('x', 120), capped);

        tracker.ReportProgress();
        Assert.Equal(capped, tracker.LastProgressReason);

        tracker.ReportProgress("");
        Assert.Equal(capped, tracker.LastProgressReason);
    }

    [Fact]
    public void DescribeProgressReason_FormatsPlanCandidateAndMacroCalls()
    {
        Assert.Equal(
            "update_plan step 3 -> in_progress",
            ChatClient.DescribeProgressReason(new ToolCall("1", "update_plan", "{\"step\":3,\"status\":\"in_progress\"}")));
        Assert.Equal(
            "candidate_result success",
            ChatClient.DescribeProgressReason(new ToolCall("2", "candidate_result", "{\"status\":\"success\"}")));
        Assert.Equal(
            "run_macro list_bookmark_sites",
            ChatClient.DescribeProgressReason(new ToolCall("3", "run_macro", "{\"name\":\"list_bookmark_sites\"}")));
        Assert.Equal(
            "open_url",
            ChatClient.DescribeProgressReason(new ToolCall("4", "open_url", "{}")));
        Assert.Equal(
            "update_plan",
            ChatClient.DescribeProgressReason(new ToolCall("5", "update_plan", "{}")));
    }

    [Fact]
    public void RetrieveForRequest_LogsNoMatch_AndMatch()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path);
        var logs = new List<string>();

        TrainingIntegration.RetrieveForRequest(store, "search and play konosuba episode 1", logs.Add);
        Assert.Contains(logs, line => line.Contains("[app] training: no skill matched for request", System.StringComparison.Ordinal));

        logs.Clear();
        store.RecordOutcome(new TaskOutcome
        {
            Kind = OutcomeKind.VerifiedSuccess,
            IntentKey = "acme-export-invoices",
            Site = "acme.example",
            Host = "acme.example",
            Title = "Export invoices to PDF",
            TaskPattern = "export invoices",
            ExampleRequests = new List<string> { "export invoices to pdf" }
        });

        TrainingIntegration.RetrieveForRequest(store, "export invoices to pdf", logs.Add);
        Assert.Contains(logs, line => line.Contains("[app] training: matched skill acme-export-invoices", System.StringComparison.Ordinal));
    }
}
