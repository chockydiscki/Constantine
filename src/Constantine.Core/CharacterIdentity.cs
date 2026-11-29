using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Constantine.Core;

public static class CharacterIdentity
{
    public const int HashHexLength = 64;
    public const int ShortPrefixLength = 8;

    public static string ComputeContentIdHash(ulong contentId)
    {
        if (contentId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(contentId), "ContentId must be non-zero.");
        }

        Span<byte> identifierBytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(identifierBytes, contentId);

        Span<byte> hashBytes = stackalloc byte[32];
        SHA256.HashData(identifierBytes, hashBytes);

        return Convert.ToHexStringLower(hashBytes);
    }

    public static string GetShortPrefix(string? characterHash)
    {
        if (string.IsNullOrEmpty(characterHash))
        {
            return string.Empty;
        }

        return characterHash.Length <= ShortPrefixLength
            ? characterHash
            : characterHash[..ShortPrefixLength];
    }
}
