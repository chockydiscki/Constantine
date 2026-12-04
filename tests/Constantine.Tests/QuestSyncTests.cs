using System;
using System.Linq;
using System.Text.Json;
using Constantine.Core;
using Xunit;

namespace Constantine.Tests;

public sealed class QuestSyncTests
{
    private static readonly string SampleHash = CharacterIdentity.ComputeContentIdHash(123456789UL);

    [Fact]
    public void QuestsCategorySerializesCompletedOnlyAndOmitsUnlocked()
    {
        uint[] questIds = SnapshotBuilder.NormalizeIds([66130u, 65575u, 65643u, 65575u, 0u]);
        RawCharacterCapture capture = new()
        {
            CapturedAt = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero),
            GameVersion = "2026.12.02.0000.0000",
            CharacterHash = SampleHash,
            CharacterName = "Warrior OfLight",
            HomeWorld = "Behemoth",
            Categories =
            [
                CategoryReadResult.LoadedCompleted(ProgressionCategories.Quests, questIds),
            ],
        };

        CharacterSyncSnapshot snapshot = SnapshotBuilder.BuildFullSnapshot(capture);
        string json = CharacterSyncJsonSerializer.SerializeCompact(snapshot);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement questsElement = doc.RootElement.GetProperty("categories").GetProperty("quests");
        Assert.False(questsElement.TryGetProperty("unlocked", out _));
        Assert.True(questsElement.TryGetProperty("completed", out JsonElement completedElement));

        uint[] serializedIds = completedElement.EnumerateArray().Select(e => e.GetUInt32()).ToArray();
        Assert.Equal([65575u, 65643u, 66130u], serializedIds);
    }

    [Fact]
    public void QuestsCategoryHandlesEmptyCompletedList()
    {
        RawCharacterCapture capture = new()
        {
            CapturedAt = DateTimeOffset.UtcNow,
            GameVersion = "2026.12.02.0000.0000",
            CharacterHash = SampleHash,
            CharacterName = "New Character",
            HomeWorld = "Behemoth",
            Categories =
            [
                CategoryReadResult.LoadedCompleted(ProgressionCategories.Quests, []),
            ],
        };

        CharacterSyncSnapshot snapshot = SnapshotBuilder.BuildFullSnapshot(capture);
        string json = CharacterSyncJsonSerializer.SerializeCompact(snapshot);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement questsElement = doc.RootElement.GetProperty("categories").GetProperty("quests");
        Assert.False(questsElement.TryGetProperty("unlocked", out _));
        Assert.Equal(0, questsElement.GetProperty("completed").GetArrayLength());
    }

    [Fact]
    public void QuestsCategoryHandlesFiveThousandFullRowIdsAndDeltaDigestChanges()
    {
        uint[] fiveThousandQuests = Enumerable.Range(65537, 5000).Select(static id => (uint)id).ToArray();
        CategoryReadResult initial = CategoryReadResult.LoadedCompleted(ProgressionCategories.Quests, fiveThousandQuests);

        RawCharacterCapture capture = new()
        {
            CapturedAt = DateTimeOffset.UtcNow,
            GameVersion = "2026.12.02.0000.0000",
            CharacterHash = SampleHash,
            CharacterName = "Completionist",
            HomeWorld = "Behemoth",
            Categories = [initial],
        };

        CharacterSyncSnapshot firstDelta = SnapshotBuilder.BuildDeltaSnapshot(capture, previousDigests: null, out var firstDigests);
        Assert.True(firstDelta.Categories.ContainsKey(ProgressionCategories.Quests));
        Assert.Equal(5000, firstDelta.Categories[ProgressionCategories.Quests].Completed?.Length);

        CharacterSyncSnapshot unchangedDelta = SnapshotBuilder.BuildDeltaSnapshot(capture, firstDigests, out var unchangedDigests);
        Assert.Empty(unchangedDelta.Categories);
        Assert.Empty(unchangedDigests);

        uint[] oneMoreQuest = [.. fiveThousandQuests, 71014u];
        RawCharacterCapture nextCapture = capture with
        {
            Categories = [CategoryReadResult.LoadedCompleted(ProgressionCategories.Quests, oneMoreQuest)],
        };
        CharacterSyncSnapshot updatedDelta = SnapshotBuilder.BuildDeltaSnapshot(nextCapture, firstDigests, out var updatedDigests);
        Assert.True(updatedDelta.Categories.ContainsKey(ProgressionCategories.Quests));
        Assert.Equal(5001, updatedDelta.Categories[ProgressionCategories.Quests].Completed?.Length);
        Assert.NotEqual(firstDigests[ProgressionCategories.Quests], updatedDigests[ProgressionCategories.Quests]);
    }
}
