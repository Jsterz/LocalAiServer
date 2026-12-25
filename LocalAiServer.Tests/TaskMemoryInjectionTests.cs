using System;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Covers idempotent task-memory injection into successful tool results so the candidate
/// and page ledgers survive truncation without being prepended twice.
/// </summary>
[Collection("TaskCandidateState")]
public sealed class TaskMemoryInjectionTests
{
    private static void ResetTaskState()
    {
        PcTools.ResetTaskPageHistory();
        PcTools.ResetTaskCandidateLoop();
    }

    [Fact]
    public void PrependTaskPageHistoryIfMissing_IsIdempotentAndAddsLedger()
    {
        ResetTaskState();
        try
        {
            PcTools.SetTaskCandidates(new[] { "siteA", "siteB" });

            var once = PcTools.PrependTaskPageHistoryIfMissing("plain result");
            Assert.StartsWith("Task candidates (", once, StringComparison.Ordinal);
            Assert.Contains("siteA", once, StringComparison.Ordinal);
            Assert.Contains("siteB", once, StringComparison.Ordinal);
            Assert.Contains("plain result", once, StringComparison.Ordinal);

            var twice = PcTools.PrependTaskPageHistoryIfMissing(once);
            Assert.Equal(once, twice);

            const string alreadyPrefixed = "Task candidates (x)\n\nbody";
            Assert.Equal(alreadyPrefixed, PcTools.PrependTaskPageHistoryIfMissing(alreadyPrefixed));

            ResetTaskState();
            Assert.Equal("plain result", PcTools.PrependTaskPageHistoryIfMissing("plain result"));
        }
        finally
        {
            ResetTaskState();
        }
    }
}
