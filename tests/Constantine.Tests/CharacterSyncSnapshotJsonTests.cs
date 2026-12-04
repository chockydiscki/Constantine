using System;
using System.Collections.Generic;
using System.Text.Json;
using Constantine.Core;
using Xunit;

namespace Constantine.Tests;

public sealed class CharacterSyncSnapshotJsonTests
{
    [Fact]
    public void SerializeCompactUsesSchemaVersionTwoCategoriesMapAndOmitsNullCompleted()
    {
        CharacterSyncSnapshot snapshot = new()
        {
            SchemaVersion = CharacterSyncSnapshot.CurrentSchemaVersion,
            ExportedAt = new DateTimeOffset(2026, 11, 26, 23, 0, 0, TimeSpan.Zero),
            GameVersion = "2026.11.10.0000.0000",
            CharacterHash = CharacterIdentity.ComputeContentIdHash(99UL),
            CharacterName = "Warrior OfLight",
            HomeWorld = "Gilgamesh",
            Categories = new Dictionary<string, CategoryProgressPayload>(StringComparer.Ordinal)
            {
                [ProgressionCategories.Duties] = new CategoryProgressPayload
                {
                    Unlocked = [2u, 3u, 4u, 944u],
                    Completed = [2u, 4u],
                },
                ["mounts"] = new CategoryProgressPayload
                {
                    Unlocked = [1u, 10u],
                    Completed = null,
                },
            },
        };

        string json = CharacterSyncJsonSerializer.SerializeCompact(snapshot);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        Assert.Equal(2, root.GetProperty("schema_version").GetInt32());
        Assert.Equal("2026.11.10.0000.0000", root.GetProperty("game_version").GetString());
        Assert.Equal(snapshot.CharacterHash, root.GetProperty("character_hash").GetString());
        Assert.Equal("Warrior OfLight", root.GetProperty("character_name").GetString());
        Assert.Equal("Gilgamesh", root.GetProperty("home_world").GetString());

        JsonElement categories = root.GetProperty("categories");
        JsonElement duties = categories.GetProperty("duties");
        Assert.Equal(4, duties.GetProperty("unlocked").GetArrayLength());
        Assert.Equal(2, duties.GetProperty("completed").GetArrayLength());

        JsonElement mounts = categories.GetProperty("mounts");
        Assert.Equal(2, mounts.GetProperty("unlocked").GetArrayLength());
        Assert.False(mounts.TryGetProperty("completed", out _));

        CharacterSyncSnapshot? roundTripped = CharacterSyncJsonSerializer.DeserializeSnapshot(json);
        Assert.NotNull(roundTripped);
        Assert.Equal(snapshot.CharacterHash, roundTripped.CharacterHash);
        CategoryProgressPayload roundTrippedDuties = roundTripped.Categories[ProgressionCategories.Duties];
        Assert.NotNull(roundTrippedDuties.Unlocked);
        Assert.Equal([2u, 3u, 4u, 944u], roundTrippedDuties.Unlocked);
        Assert.NotNull(roundTrippedDuties.Completed);
        Assert.Equal([2u, 4u], roundTrippedDuties.Completed);
        Assert.Null(roundTripped.Categories["mounts"].Completed);
    }

    [Fact]
    public void DeserializeMeResponseParsesExpectedFields()
    {
        const string json = """{"lodestone_id":12345678,"character_name":"Warrior OfLight","home_world":"Gilgamesh","bound":true}""";

        MeResponse? response = CharacterSyncJsonSerializer.DeserializeMeResponse(json);

        Assert.NotNull(response);
        Assert.Equal(12345678L, response.LodestoneId);
        Assert.Equal("Warrior OfLight", response.CharacterName);
        Assert.Equal("Gilgamesh", response.HomeWorld);
        Assert.True(response.Bound);
    }
}
