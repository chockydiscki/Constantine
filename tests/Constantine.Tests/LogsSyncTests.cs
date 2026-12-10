using System;
using System.Linq;
using System.Text.Json;
using Constantine.Core;
using Xunit;

namespace Constantine.Tests;

public sealed class LogsSyncTests
{
    private static readonly string SampleHash = CharacterIdentity.ComputeContentIdHash(987654321UL);

    [Fact]
    public void LogsCategoriesMatchWebsiteKeysAndOrder()
    {
        string[] keys = ProgressionCategories.Logs.Select(static c => c.Key).ToArray();
        Assert.Equal(
            ["achievements", "sightseeing", "blue_mage_spells", "triple_triad_npcs"],
            keys);

        string[] labels = ProgressionCategories.Logs.Select(static c => c.Label).ToArray();
        Assert.Equal(
            ["Achievements", "Sightseeing log", "Blue Mage spells", "Triple Triad opponents"],
            labels);
    }

    [Fact]
    public void NotReadyAchievementsCategoryIsOmittedRatherThanSentEmpty()
    {
        RawCharacterCapture capture = new()
        {
            CapturedAt = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero),
            GameVersion = "2026.11.25.0000.0000",
            CharacterHash = SampleHash,
            CharacterName = "Warrior OfLight",
            HomeWorld = "Behemoth",
            Categories =
            [
                CategoryReadResult.NotLoaded(ProgressionCategories.Achievements),
                CategoryReadResult.Loaded(ProgressionCategories.Sightseeing, [2162688u, 2162689u]),
                CategoryReadResult.Loaded(ProgressionCategories.BlueMageSpells, [1u, 2u]),
                CategoryReadResult.Loaded(ProgressionCategories.TripleTriadNpcs, [2293762u]),
            ],
        };

        CharacterSyncSnapshot fullSnapshot = SnapshotBuilder.BuildFullSnapshot(capture);
        string json = CharacterSyncJsonSerializer.SerializeCompact(fullSnapshot);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement categories = doc.RootElement.GetProperty("categories");
        Assert.False(categories.TryGetProperty(ProgressionCategories.Achievements, out _));

        JsonElement sightseeing = categories.GetProperty(ProgressionCategories.Sightseeing);
        Assert.False(sightseeing.TryGetProperty("completed", out _));
        Assert.Equal([2162688u, 2162689u], sightseeing.GetProperty("unlocked").EnumerateArray().Select(e => e.GetUInt32()).ToArray());

        JsonElement blueMage = categories.GetProperty(ProgressionCategories.BlueMageSpells);
        Assert.Equal([1u, 2u], blueMage.GetProperty("unlocked").EnumerateArray().Select(e => e.GetUInt32()).ToArray());

        JsonElement tripleTriad = categories.GetProperty(ProgressionCategories.TripleTriadNpcs);
        Assert.Equal([2293762u], tripleTriad.GetProperty("unlocked").EnumerateArray().Select(e => e.GetUInt32()).ToArray());

        CharacterSyncSnapshot deltaSnapshot = SnapshotBuilder.BuildDeltaSnapshot(capture, previousDigests: null, out var digests);
        Assert.False(deltaSnapshot.Categories.ContainsKey(ProgressionCategories.Achievements));
        Assert.False(digests.ContainsKey(ProgressionCategories.Achievements));
        Assert.Equal(3, deltaSnapshot.Categories.Count);
    }

    [Fact]
    public void AchievementsAppearInDeltaOnceLoaded()
    {
        CategoryReadResult sightseeing = CategoryReadResult.Loaded(ProgressionCategories.Sightseeing, [2162688u]);
        RawCharacterCapture beforeWindowOpened = new()
        {
            CapturedAt = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero),
            GameVersion = "2026.11.25.0000.0000",
            CharacterHash = SampleHash,
            CharacterName = "Warrior OfLight",
            HomeWorld = "Behemoth",
            Categories =
            [
                CategoryReadResult.NotLoaded(ProgressionCategories.Achievements),
                sightseeing,
            ],
        };

        CharacterSyncSnapshot firstDelta = SnapshotBuilder.BuildDeltaSnapshot(beforeWindowOpened, previousDigests: null, out var firstDigests);
        Assert.False(firstDelta.Categories.ContainsKey(ProgressionCategories.Achievements));
        Assert.True(firstDelta.Categories.ContainsKey(ProgressionCategories.Sightseeing));

        RawCharacterCapture afterWindowOpened = beforeWindowOpened with
        {
            Categories =
            [
                CategoryReadResult.Loaded(ProgressionCategories.Achievements, [1u, 2u, 3u]),
                sightseeing,
            ],
        };

        CharacterSyncSnapshot secondDelta = SnapshotBuilder.BuildDeltaSnapshot(afterWindowOpened, firstDigests, out var secondDigests);
        Assert.True(secondDelta.Categories.ContainsKey(ProgressionCategories.Achievements));
        Assert.False(secondDelta.Categories.ContainsKey(ProgressionCategories.Sightseeing));
        uint[]? unlocked = secondDelta.Categories[ProgressionCategories.Achievements].Unlocked;
        Assert.NotNull(unlocked);
        Assert.Equal([1u, 2u, 3u], unlocked);
        Assert.True(secondDigests.ContainsKey(ProgressionCategories.Achievements));
    }
}
