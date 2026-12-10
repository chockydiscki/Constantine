using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Constantine.Core;

public static class ProgressionCategories
{
    public const string Duties = "duties";
    public const string Quests = "quests";
    public const string Mounts = "mounts";
    public const string Minions = "minions";
    public const string OrchestrionRolls = "orchestrion_rolls";
    public const string TripleTriadCards = "triple_triad_cards";
    public const string Emotes = "emotes";
    public const string Hairstyles = "hairstyles";
    public const string Bardings = "bardings";
    public const string FashionAccessories = "fashion_accessories";
    public const string Facewear = "facewear";
    public const string Achievements = "achievements";
    public const string Sightseeing = "sightseeing";
    public const string BlueMageSpells = "blue_mage_spells";
    public const string TripleTriadNpcs = "triple_triad_npcs";

    /// <summary>The collectible categories and their names in the window, in the site's order.</summary>
    public static readonly (string Key, string Label)[] Collectibles =
    [
        (Mounts, "Mounts"),
        (Minions, "Minions"),
        (OrchestrionRolls, "Orchestrion rolls"),
        (TripleTriadCards, "Triple Triad cards"),
        (Emotes, "Emotes"),
        (Hairstyles, "Hairstyles"),
        (Bardings, "Bardings"),
        (FashionAccessories, "Fashion accessories"),
        (Facewear, "Facewear"),
    ];

    /// <summary>The website's Logs page categories and their names in the window, in the site's order.</summary>
    public static readonly (string Key, string Label)[] Logs =
    [
        (Achievements, "Achievements"),
        (Sightseeing, "Sightseeing log"),
        (BlueMageSpells, "Blue Mage spells"),
        (TripleTriadNpcs, "Triple Triad opponents"),
    ];
}

public sealed record CategoryReadResult(
    string CategoryKey,
    bool IsLoaded,
    uint[]? UnlockedIds,
    uint[]? CompletedIds = null)
{
    public static CategoryReadResult NotLoaded(string categoryKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(categoryKey);
        return new CategoryReadResult(categoryKey, IsLoaded: false, UnlockedIds: null, CompletedIds: null);
    }

    public static CategoryReadResult Loaded(
        string categoryKey,
        uint[] unlockedIds,
        uint[]? completedIds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(categoryKey);
        ArgumentNullException.ThrowIfNull(unlockedIds);
        return new CategoryReadResult(categoryKey, IsLoaded: true, UnlockedIds: unlockedIds, CompletedIds: completedIds);
    }

    public static CategoryReadResult LoadedCompleted(
        string categoryKey,
        uint[] completedIds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(categoryKey);
        ArgumentNullException.ThrowIfNull(completedIds);
        return new CategoryReadResult(categoryKey, IsLoaded: true, UnlockedIds: null, CompletedIds: completedIds);
    }
}

public sealed record RawCharacterCapture
{
    public DateTimeOffset CapturedAt { get; init; }
    public string GameVersion { get; init; } = string.Empty;
    public string CharacterHash { get; init; } = string.Empty;
    public string CharacterName { get; init; } = string.Empty;
    public string HomeWorld { get; init; } = string.Empty;
    public IReadOnlyList<CategoryReadResult> Categories { get; init; } = [];
}

public sealed record CategoryProgressPayload
{
    [JsonPropertyName("unlocked")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint[]? Unlocked { get; init; }

    [JsonPropertyName("completed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint[]? Completed { get; init; }
}

public sealed record CharacterSyncSnapshot
{
    public const int CurrentSchemaVersion = 2;

    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    [JsonPropertyName("exported_at")]
    public DateTimeOffset ExportedAt { get; init; }

    [JsonPropertyName("game_version")]
    public string GameVersion { get; init; } = string.Empty;

    [JsonPropertyName("character_hash")]
    public string CharacterHash { get; init; } = string.Empty;

    [JsonPropertyName("character_name")]
    public string CharacterName { get; init; } = string.Empty;

    [JsonPropertyName("home_world")]
    public string HomeWorld { get; init; } = string.Empty;

    [JsonPropertyName("categories")]
    public Dictionary<string, CategoryProgressPayload> Categories { get; init; } = new(StringComparer.Ordinal);
}

public sealed record MeResponse
{
    [JsonPropertyName("lodestone_id")]
    public long LodestoneId { get; init; }

    [JsonPropertyName("character_name")]
    public string CharacterName { get; init; } = string.Empty;

    [JsonPropertyName("home_world")]
    public string HomeWorld { get; init; } = string.Empty;

    [JsonPropertyName("bound")]
    public bool Bound { get; init; }
}

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(CharacterSyncSnapshot))]
[JsonSerializable(typeof(MeResponse))]
public sealed partial class CharacterSyncJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(CharacterSyncSnapshot))]
public sealed partial class CharacterSyncIndentedJsonContext : JsonSerializerContext;

public static class CharacterSyncJsonSerializer
{
    public static string SerializeCompact(CharacterSyncSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return JsonSerializer.Serialize(snapshot, CharacterSyncJsonContext.Default.CharacterSyncSnapshot);
    }

    public static byte[] SerializeCompactUtf8Bytes(CharacterSyncSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return JsonSerializer.SerializeToUtf8Bytes(snapshot, CharacterSyncJsonContext.Default.CharacterSyncSnapshot);
    }

    public static string SerializeIndented(CharacterSyncSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return JsonSerializer.Serialize(snapshot, CharacterSyncIndentedJsonContext.Default.CharacterSyncSnapshot);
    }

    public static CharacterSyncSnapshot? DeserializeSnapshot(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return JsonSerializer.Deserialize(json, CharacterSyncJsonContext.Default.CharacterSyncSnapshot);
    }

    public static MeResponse? DeserializeMeResponse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return JsonSerializer.Deserialize(json, CharacterSyncJsonContext.Default.MeResponse);
    }
}
