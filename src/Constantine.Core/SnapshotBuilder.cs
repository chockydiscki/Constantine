using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Constantine.Core;

public readonly record struct DutyReadEntry(
    uint ContentFinderConditionRowId,
    uint InstanceContentRowId,
    bool IsUnlocked,
    bool IsCompleted);

public static class SnapshotBuilder
{
    public const int MaxGameVersionLength = 64;

    public static CategoryReadResult BuildDutyCategory(IEnumerable<DutyReadEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        HashSet<uint> unlockedSet = [];
        HashSet<uint> completedSet = [];

        foreach (DutyReadEntry entry in entries)
        {
            if (entry.ContentFinderConditionRowId == 0 || entry.InstanceContentRowId == 0)
            {
                continue;
            }

            if (entry.IsUnlocked)
            {
                unlockedSet.Add(entry.ContentFinderConditionRowId);
            }

            if (entry.IsCompleted)
            {
                completedSet.Add(entry.ContentFinderConditionRowId);
            }
        }

        uint[] unlockedDuties = new uint[unlockedSet.Count];
        unlockedSet.CopyTo(unlockedDuties);
        Array.Sort(unlockedDuties);

        uint[] completedDuties = new uint[completedSet.Count];
        completedSet.CopyTo(completedDuties);
        Array.Sort(completedDuties);

        return CategoryReadResult.Loaded(ProgressionCategories.Duties, unlockedDuties, completedDuties);
    }

    public static uint[] NormalizeIds(IEnumerable<uint> rawIds)
    {
        ArgumentNullException.ThrowIfNull(rawIds);

        HashSet<uint> uniqueIds = [];
        foreach (uint identifier in rawIds)
        {
            if (identifier > 0)
            {
                uniqueIds.Add(identifier);
            }
        }

        uint[] normalized = new uint[uniqueIds.Count];
        uniqueIds.CopyTo(normalized);
        Array.Sort(normalized);
        return normalized;
    }

    public static string ComputeCategoryDigest(string characterHash, CategoryReadResult category)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(characterHash);
        ArgumentNullException.ThrowIfNull(category);

        if (!category.IsLoaded)
        {
            throw new InvalidOperationException($"Cannot compute a digest for unloaded category '{category.CategoryKey}'.");
        }

        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        hasher.AppendData(Encoding.UTF8.GetBytes(characterHash));

        Span<byte> separator = [0x00];
        hasher.AppendData(separator);

        hasher.AppendData(Encoding.UTF8.GetBytes(category.CategoryKey));
        hasher.AppendData(separator);

        Span<byte> uintBuffer = stackalloc byte[sizeof(uint)];
        Span<byte> unlockedPresence = [category.UnlockedIds is not null ? (byte)1 : (byte)0];
        hasher.AppendData(unlockedPresence);

        if (category.UnlockedIds is { } unlockedIds)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(uintBuffer, (uint)unlockedIds.Length);
            hasher.AppendData(uintBuffer);

            foreach (uint unlockedId in unlockedIds)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(uintBuffer, unlockedId);
                hasher.AppendData(uintBuffer);
            }
        }

        hasher.AppendData(separator);

        Span<byte> completedPresence = [category.CompletedIds is not null ? (byte)1 : (byte)0];
        hasher.AppendData(completedPresence);

        if (category.CompletedIds is { } completedIds)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(uintBuffer, (uint)completedIds.Length);
            hasher.AppendData(uintBuffer);

            foreach (uint completedId in completedIds)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(uintBuffer, completedId);
                hasher.AppendData(uintBuffer);
            }
        }

        Span<byte> digest = stackalloc byte[32];
        hasher.GetHashAndReset(digest);
        return Convert.ToHexStringLower(digest);
    }

    public static CharacterSyncSnapshot BuildFullSnapshot(RawCharacterCapture capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentException.ThrowIfNullOrWhiteSpace(capture.CharacterHash);

        Dictionary<string, CategoryProgressPayload> categories = new(StringComparer.Ordinal);
        foreach (CategoryReadResult category in capture.Categories)
        {
            if (!category.IsLoaded)
            {
                continue;
            }

            categories[category.CategoryKey] = new CategoryProgressPayload
            {
                Unlocked = category.UnlockedIds,
                Completed = category.CompletedIds,
            };
        }

        return CreateSnapshotEnvelope(capture, categories);
    }

    public static CharacterSyncSnapshot BuildDeltaSnapshot(
        RawCharacterCapture capture,
        IReadOnlyDictionary<string, string>? previousDigests,
        out Dictionary<string, string> changedDigests)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentException.ThrowIfNullOrWhiteSpace(capture.CharacterHash);

        changedDigests = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, CategoryProgressPayload> categories = new(StringComparer.Ordinal);

        foreach (CategoryReadResult category in capture.Categories)
        {
            if (!category.IsLoaded)
            {
                continue;
            }

            string currentDigest = ComputeCategoryDigest(capture.CharacterHash, category);
            if (previousDigests is not null
                && previousDigests.TryGetValue(category.CategoryKey, out string? previousDigest)
                && string.Equals(previousDigest, currentDigest, StringComparison.Ordinal))
            {
                continue;
            }

            changedDigests[category.CategoryKey] = currentDigest;
            categories[category.CategoryKey] = new CategoryProgressPayload
            {
                Unlocked = category.UnlockedIds,
                Completed = category.CompletedIds,
            };
        }

        return CreateSnapshotEnvelope(capture, categories);
    }

    private static CharacterSyncSnapshot CreateSnapshotEnvelope(
        RawCharacterCapture capture,
        Dictionary<string, CategoryProgressPayload> categories)
    {
        return new CharacterSyncSnapshot
        {
            SchemaVersion = CharacterSyncSnapshot.CurrentSchemaVersion,
            ExportedAt = capture.CapturedAt.ToUniversalTime(),
            GameVersion = SanitizeGameVersion(capture.GameVersion),
            CharacterHash = capture.CharacterHash,
            CharacterName = capture.CharacterName?.Trim() ?? string.Empty,
            HomeWorld = capture.HomeWorld?.Trim() ?? string.Empty,
            Categories = categories,
        };
    }

    private static string SanitizeGameVersion(string? rawGameVersion)
    {
        if (string.IsNullOrWhiteSpace(rawGameVersion))
        {
            return string.Empty;
        }

        string trimmed = rawGameVersion.Trim();
        Span<char> buffer = stackalloc char[MaxGameVersionLength];
        int length = 0;

        foreach (char character in trimmed)
        {
            if (character is >= ' ' and <= '~')
            {
                buffer[length++] = character;
                if (length == MaxGameVersionLength)
                {
                    break;
                }
            }
        }

        return new string(buffer[..length]);
    }
}
