using System;
using System.Collections.Generic;
using System.Linq;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public class TrainingCurriculumTests
{
    [Fact]
    public void DefaultDrills_HaveUniqueIdsAndResolvedRequests()
    {
        var drills = TrainingCurriculum.DefaultDrills;
        Assert.Equal(15, drills.Count);

        var ids = drills.Select(d => d.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (var drill in drills)
        {
            Assert.False(string.IsNullOrWhiteSpace(drill.Id));
            Assert.False(string.IsNullOrWhiteSpace(drill.Group));
            Assert.False(string.IsNullOrWhiteSpace(drill.Title));
            Assert.False(string.IsNullOrWhiteSpace(drill.RequestTemplate));
            Assert.False(string.IsNullOrWhiteSpace(drill.SuccessCheck));

            var request = drill.BuildRequest();
            Assert.False(string.IsNullOrWhiteSpace(request));
            Assert.DoesNotContain("{", request);
            Assert.DoesNotContain("}", request);
        }
    }

    [Fact]
    public void DefaultDrills_CoverCommonComputerSkills()
    {
        var drills = TrainingCurriculum.DefaultDrills;
        var groups = drills.Select(d => d.Group).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = drills.Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var group in new[] { "Web", "Browser", "Media", "Mail", "Files", "Settings", "Reminders", "Productivity" })
            Assert.Contains(group, groups);

        foreach (var id in new[] { "web.search_info", "playlist.play_named", "site.search_and_play_episode", "mail.open_inbox", "files.find_and_open", "settings.open_page", "reminders.create" })
            Assert.Contains(id, ids);
    }

    [Fact]
    public void ChangeDrills_AreExactlyTheOptInOnes()
    {
        var changeIds = TrainingCurriculum.DefaultDrills
            .Where(d => d.Tier == TrainingDrillTier.Changes)
            .Select(d => d.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Equal(3, changeIds.Count);
        Assert.Contains("files.write_note", changeIds);
        Assert.Contains("reminders.create", changeIds);
        Assert.Contains("clipboard.copy_note", changeIds);
    }

    [Fact]
    public void BuildRequest_FillsSlotsAndHonoursOverrides()
    {
        var drill = TrainingCurriculum.DefaultDrills.Single(d => d.Id == "web.search_info");

        Assert.Equal(
            "Search the web for today's technology news and tell me the top result with its source.",
            drill.BuildRequest());

        var overrides = new Dictionary<string, string> { { "query", "quantum computing" } };
        Assert.Equal(
            "Search the web for quantum computing and tell me the top result with its source.",
            drill.BuildRequest(overrides));
    }

    [Fact]
    public void Grind_WebDirections_UsesBothSlots()
    {
        var drill = TrainingCurriculum.DefaultDrills.Single(d => d.Id == "web.directions");
        Assert.Contains("from London to Cambridge", drill.BuildRequest());
    }
}
