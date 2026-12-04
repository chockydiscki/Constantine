using System;
using System.Collections.Generic;
using Constantine.Core;
using Xunit;

namespace Constantine.Tests;

public sealed class SnapshotBuilderTests
{
    private static readonly string SampleHash = CharacterIdentity.ComputeContentIdHash(123456789UL);

    [Fact]
    public void BuildDutyCategoryEmitsContentFinderConditionRowIdsNotInstanceContentRowIds()
    {
        DutyReadEntry[] entries =
        [
            new DutyReadEntry(ContentFinderConditionRowId: 4, InstanceContentRowId: 1001, IsUnlocked: true, IsCompleted: true),
            new DutyReadEntry(ContentFinderConditionRowId: 944, InstanceContentRowId: 20099, IsUnlocked: true, IsCompleted: false),
            new DutyReadEntry(ContentFinderConditionRowId: 2, InstanceContentRowId: 1002, IsUnlocked: true, IsCompleted: true),
        ];

        CategoryReadResult result = SnapshotBuilder.BuildDutyCategory(entries);

        Assert.True(result.IsLoaded);
        Assert.Equal(ProgressionCategories.Duties, result.CategoryKey);
        Assert.NotNull(result.UnlockedIds);
        Assert.Equal([2u, 4u, 944u], result.UnlockedIds);
        Assert.NotNull(result.CompletedIds);
        Assert.Equal([2u, 4u], result.CompletedIds);
        Assert.DoesNotContain(1001u, result.UnlockedIds);
        Assert.DoesNotContain(20099u, result.UnlockedIds);
    }

    [Fact]
    public void BuildDutyCategoryIgnoresZeroIdsAndDeduplicates()
    {
        DutyReadEntry[] entries =
        [
            new DutyReadEntry(0, 1001, true, true),
            new DutyReadEntry(4, 0, true, true),
            new DutyReadEntry(4, 1001, true, false),
            new DutyReadEntry(4, 1001, true, true),
        ];

        CategoryReadResult result = SnapshotBuilder.BuildDutyCategory(entries);

        Assert.NotNull(result.UnlockedIds);
        Assert.Equal([4u], result.UnlockedIds);
        Assert.NotNull(result.CompletedIds);
        Assert.Equal([4u], result.CompletedIds);
    }

    [Fact]
    public void NormalizeIdsFiltersZeroDeduplicatesAndSorts()
    {
        uint[] normalized = SnapshotBuilder.NormalizeIds([0u, 42u, 7u, 42u, 1u, 0u]);

        Assert.Equal([1u, 7u, 42u], normalized);
    }

    [Fact]
    public void ComputeCategoryDigestIsDeterministicAndRejectsUnloadedCategory()
    {
        CategoryReadResult first = CategoryReadResult.Loaded(ProgressionCategories.Duties, [4u, 944u], [4u]);
        CategoryReadResult second = CategoryReadResult.Loaded(ProgressionCategories.Duties, [4u, 944u], [4u]);
        CategoryReadResult modified = CategoryReadResult.Loaded(ProgressionCategories.Duties, [4u, 944u], [4u, 944u]);
        CategoryReadResult unloaded = CategoryReadResult.NotLoaded("achievements");

        Assert.Equal(
            SnapshotBuilder.ComputeCategoryDigest(SampleHash, first),
            SnapshotBuilder.ComputeCategoryDigest(SampleHash, second));

        Assert.NotEqual(
            SnapshotBuilder.ComputeCategoryDigest(SampleHash, first),
            SnapshotBuilder.ComputeCategoryDigest(SampleHash, modified));

        Assert.Throws<InvalidOperationException>(() => SnapshotBuilder.ComputeCategoryDigest(SampleHash, unloaded));
    }

    [Fact]
    public void BuildDeltaSnapshotIncludesOnlyChangedLoadedCategoriesAndOmitsUnloaded()
    {
        CategoryReadResult duties = CategoryReadResult.Loaded(ProgressionCategories.Duties, [2u, 4u], [2u]);
        CategoryReadResult mounts = CategoryReadResult.Loaded("mounts", [1u, 5u]);
        CategoryReadResult achievementsNotLoaded = CategoryReadResult.NotLoaded("achievements");

        string unchangedDutiesDigest = SnapshotBuilder.ComputeCategoryDigest(SampleHash, duties);
        Dictionary<string, string> previousDigests = new(StringComparer.Ordinal)
        {
            [ProgressionCategories.Duties] = unchangedDutiesDigest,
            ["achievements"] = "previously-synced-achievements-digest",
        };

        RawCharacterCapture capture = new()
        {
            CapturedAt = new DateTimeOffset(2026, 11, 27, 2, 0, 0, TimeSpan.Zero),
            GameVersion = "2026.11.10",
            CharacterHash = SampleHash,
            CharacterName = "Warrior OfLight",
            HomeWorld = "Gilgamesh",
            Categories = [duties, mounts, achievementsNotLoaded],
        };

        CharacterSyncSnapshot delta = SnapshotBuilder.BuildDeltaSnapshot(capture, previousDigests, out Dictionary<string, string> changedDigests);

        Assert.Single(delta.Categories);
        Assert.True(delta.Categories.ContainsKey("mounts"));
        Assert.False(delta.Categories.ContainsKey(ProgressionCategories.Duties));
        Assert.False(delta.Categories.ContainsKey("achievements"));
        Assert.Single(changedDigests);
        Assert.True(changedDigests.ContainsKey("mounts"));
    }

    [Fact]
    public void BuildFullSnapshotOmitsNotLoadedCategoriesAndCapsGameVersion()
    {
        RawCharacterCapture capture = new()
        {
            CapturedAt = DateTimeOffset.UtcNow,
            GameVersion = new string('a', 100),
            CharacterHash = SampleHash,
            CharacterName = "Name",
            HomeWorld = "World",
            Categories =
            [
                CategoryReadResult.Loaded(ProgressionCategories.Duties, [4u], [4u]),
                CategoryReadResult.NotLoaded("achievements"),
            ],
        };

        CharacterSyncSnapshot snapshot = SnapshotBuilder.BuildFullSnapshot(capture);

        Assert.Equal(64, snapshot.GameVersion.Length);
        Assert.Single(snapshot.Categories);
        Assert.True(snapshot.Categories.ContainsKey(ProgressionCategories.Duties));
        Assert.False(snapshot.Categories.ContainsKey("achievements"));
    }
}
