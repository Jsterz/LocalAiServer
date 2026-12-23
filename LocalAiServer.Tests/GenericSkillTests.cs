using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Slice T1 tests: generic template skills (slots/action steps), derivation from
/// examples, merge/dedupe across slot values, template-aware retrieval/injection,
/// legacy JSON compatibility, reflection generalization and non-reusable skipping.
/// </summary>
public sealed class GenericSkillTests
{
    private static readonly DateTime T0 = new(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);

    private static TaskOutcome PlaylistOutcome(string playlist)
        => new()
        {
            Kind = OutcomeKind.VerifiedSuccess,
            Site = "youtube",
            Host = "www.youtube.com",
            Title = $"Play my {playlist} playlist",
            TaskPattern = $"play my {playlist} playlist",
            ExampleRequests = new List<string> { $"play my {playlist} playlist" },
            ActionSteps = new List<SkillActionStep>
            {
                new()
                {
                    Tool = "run_macro",
                    ArgumentsTemplate = $"name=play_playlist; playlist={playlist}; url=https://www.youtube.com/playlist?list=PL{playlist}12345",
                    Verify = "playback started"
                }
            }
        };

    [Fact]
    public void AnimeAndDisney_MergeIntoOneGenericTemplateSkill()
    {
        using var dir = new TestDirectory();
        var now = T0;
        var store = new TrainingStore(dir.Path, () => now);

        var first = store.RecordOutcome(PlaylistOutcome("anime"));
        now = T0.AddHours(1);
        var second = store.RecordOutcome(PlaylistOutcome("disney"));

        Assert.False(first.Ignored);
        Assert.False(second.Ignored);
        Assert.Equal(first.Skill!.Id, second.Skill!.Id);
        var skill = Assert.Single(store.ReadSkills());
        Assert.Equal("youtube.play_playlist", skill.TemplateKey);
        Assert.Equal("youtube-play-playlist", skill.IntentKey);
        Assert.Equal(TrainingStore.CurrentTemplateVersion, skill.TemplateVersion);
        Assert.Equal(2, skill.SuccessCount);
        Assert.Contains("play my anime playlist", skill.ExampleRequests);
        Assert.Contains("play my disney playlist", skill.ExampleRequests);
        Assert.Equal(2, skill.ExampleRequests.Count);

        var slot = Assert.Single(skill.Slots);
        Assert.Equal("playlist_name", slot.Name);
        Assert.Contains("anime", slot.Example);
        Assert.Contains("disney", slot.Example);

        var step = Assert.Single(skill.ActionSteps);
        Assert.Equal("run_macro", step.Tool);
        Assert.Contains("{playlist_name}", step.ArgumentsTemplate);
        Assert.Contains("{list}", step.ArgumentsTemplate);
        Assert.DoesNotContain("PLanime", step.ArgumentsTemplate);
        Assert.DoesNotContain("anime", step.ArgumentsTemplate, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("disney", step.ArgumentsTemplate, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("playback started", step.Verify);

        // Single skill file and generic title.
        Assert.Single(Directory.EnumerateFiles(store.SkillsPath, "*.json"));
        var json = File.ReadAllText(Path.Combine(store.SkillsPath, skill.Id + ".json"));
        Assert.Contains("\"templateKey\":\"youtube.play_playlist\"", json);
        Assert.Contains("\"templateVersion\":1", json);
        Assert.Contains("\"slots\"", json);
        Assert.Contains("\"actionSteps\"", json);
        Assert.DoesNotContain("Play my anime playlist", skill.Title);
    }

    [Fact]
    public void GenericTemplate_RetrievalExtractsCurrentSlot_AndInjectsProcedure()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path, () => T0);
        store.RecordOutcome(PlaylistOutcome("anime"));
        store.RecordOutcome(PlaylistOutcome("disney"));

        var injection = store.Retrieve("play my workout playlist");
        Assert.True(injection.HasInjection);
        Assert.NotNull(injection.PrimarySkill);
        Assert.Equal("youtube.play_playlist", injection.PrimarySkill!.TemplateKey);
        Assert.Contains("playlist_name=workout", injection.Text);
        Assert.Contains("{playlist_name}", injection.Text);
        Assert.True(injection.Text.Length <= TrainingStore.MaxInjectedChars);

        var search = store.Search("play my workout playlist");
        Assert.Single(search);
        Assert.Equal("youtube.play_playlist", search[0].TemplateKey);

        var unrelated = store.Retrieve("check tomorrow weather forecast");
        Assert.False(unrelated.HasInjection);
        Assert.Null(unrelated.PrimarySkill);
        Assert.Equal("", unrelated.Text);

        var wrongVerb = store.Retrieve("open my disney playlist");
        Assert.False(wrongVerb.HasInjection);
    }

    [Fact]
    public void OneOffNonReusableTask_IsNotStoredAsSkill_AndLogsSkip()
    {
        using var dir = new TestDirectory();
        var logs = new List<string>();
        var store = new TrainingStore(dir.Path, () => T0, logs.Add);

        var urlOnly = store.RecordOutcome(new TaskOutcome
        {
            Kind = OutcomeKind.VerifiedSuccess,
            Site = "unknown.example",
            Title = "Open one page",
            TaskPattern = "open https://unknown.example/abc123"
        });
        Assert.True(urlOnly.Ignored);
        Assert.Null(urlOnly.Skill);
        Assert.Empty(store.ReadSkills());
        Assert.Contains(logs, l => l.Contains("[app] training: skipped non-reusable", StringComparison.Ordinal));

        var pathOnly = store.RecordOutcome(new TaskOutcome
        {
            Kind = OutcomeKind.VerifiedSuccess,
            Title = "Open report",
            TaskPattern = @"open C:\Users\me\report.pdf"
        });
        Assert.True(pathOnly.Ignored);
        Assert.Empty(store.ReadSkills());
    }

    [Fact]
    public void LegacySkillJson_LoadsWithDefaults_AndStillRetrieves()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path, () => T0);
        File.WriteAllText(Path.Combine(store.SkillsPath, "legacy.json"),
            $$"""
            {"id":"legacy","intentKey":"youtube-play-my-anime-playlist","title":"Play my anime playlist","intentPattern":"play my anime playlist","exampleRequests":["play my anime playlist"],"site":"youtube","steps":[{"tool":"open_url","visibleLabel":"Playlist page","expectedState":"open"}],"successCount":2,"lastVerifiedUtc":"{{T0:O}}","lastUsedUtc":"{{T0:O}}"}
            """);

        var skills = store.ReadSkills();
        var skill = Assert.Single(skills);
        Assert.Equal("youtube-play-my-anime-playlist", skill.IntentKey);
        Assert.Equal("", skill.TemplateKey);
        Assert.Equal(TrainingStore.CurrentTemplateVersion, skill.TemplateVersion);
        Assert.Empty(skill.Slots);
        Assert.Empty(skill.ActionSteps);
        Assert.Equal(2, skill.SuccessCount);

        var legacyInjection = store.Retrieve("play my anime playlist");
        Assert.True(legacyInjection.HasInjection);
        Assert.Equal("legacy", legacyInjection.PrimarySkill!.Id);
        Assert.Contains("Playlist page", legacyInjection.Text);

        var unrelated = store.Retrieve("check tomorrow weather forecast");
        Assert.False(unrelated.HasInjection);

        // Missing new fields in older JSON deserialize to safe defaults.
        var parsed = JsonSerializer.Deserialize<SkillRecord>(
            """{"id":"x","intentKey":"k"}""",
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.NotNull(parsed);
        Assert.Equal(1, parsed!.TemplateVersion);
        Assert.NotNull(parsed.Slots);
        Assert.NotNull(parsed.ActionSteps);
    }

    [Fact]
    public void ReflectionLesson_GeneralizesSlotValuesUrlsAndSecrets()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path, () => T0);

        var result = store.RecordOutcome(new TaskOutcome
        {
            Kind = OutcomeKind.Failure,
            Reason = FailureReason.Actionable,
            Site = "youtube",
            Title = "Play my anime playlist",
            TaskPattern = "play my anime playlist",
            Lesson = "Click play on anime playlist at https://www.youtube.com/playlist?list=PLsecret999 password=hunter2",
            FailureMessage = "play button not found"
        });

        Assert.False(result.Ignored);
        var reflection = Assert.Single(store.ReadReflections());
        Assert.Equal("youtube-play-playlist", reflection.IntentKey);
        Assert.Equal(1, reflection.SeenCount);
        Assert.True(reflection.Draft);
        Assert.Equal(T0.AddDays(TrainingStore.DraftTtlDays), reflection.ExpiresUtc);
        Assert.Contains("{playlist_name}", reflection.Lesson);
        Assert.Contains("{list}", reflection.Lesson);
        Assert.Contains("[redacted]", reflection.Lesson);
        Assert.DoesNotContain("PLsecret999", reflection.Lesson);
        Assert.DoesNotContain("hunter2", reflection.Lesson);
    }

    [Fact]
    public void MultipleTemplates_PreferSiteMatch_ThenSuccessCount()
    {
        using var dir = new TestDirectory();
        var store = new TrainingStore(dir.Path, () => T0);

        TaskOutcome TemplateOutcome(string site, string template, string playlist) => new()
        {
            Kind = OutcomeKind.VerifiedSuccess,
            TemplateKey = template,
            Site = site,
            Title = $"Play my {playlist} playlist",
            TaskPattern = $"play my {playlist} playlist",
            ExampleRequests = new List<string> { $"play my {playlist} playlist" }
        };

        store.RecordOutcome(TemplateOutcome("youtube", "youtube.play_playlist", "anime"));
        store.RecordOutcome(TemplateOutcome("youtube", "youtube.play_playlist", "disney"));
        store.RecordOutcome(TemplateOutcome("spotify", "spotify.play_playlist", "focus"));

        var generic = store.Retrieve("play my workout playlist");
        Assert.NotNull(generic.PrimarySkill);
        Assert.Equal("youtube.play_playlist", generic.PrimarySkill!.TemplateKey);
        Assert.Contains("playlist_name=workout", generic.Text);

        var spotify = store.Retrieve("play my workout playlist on spotify");
        Assert.NotNull(spotify.PrimarySkill);
        Assert.Equal("spotify.play_playlist", spotify.PrimarySkill!.TemplateKey);
        Assert.Contains("playlist_name=workout", spotify.Text);
        Assert.True(spotify.Text.Length <= TrainingStore.MaxInjectedChars);
    }
}
