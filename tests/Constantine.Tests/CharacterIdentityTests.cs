using System;
using System.Security.Cryptography;
using Constantine.Core;
using Xunit;

namespace Constantine.Tests;

public sealed class CharacterIdentityTests
{
    [Fact]
    public void ComputeContentIdHashReturnsKnownVectorForOne()
    {
        byte[] expectedBytes = [0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        string expected = Convert.ToHexStringLower(SHA256.HashData(expectedBytes));

        string actual = CharacterIdentity.ComputeContentIdHash(1UL);

        Assert.Equal(64, actual.Length);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ComputeContentIdHashUsesLittleEndianByteOrder()
    {
        ulong contentId = 0x0102030405060708UL;
        byte[] littleEndianBytes = [0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01];
        string expected = Convert.ToHexStringLower(SHA256.HashData(littleEndianBytes));

        string actual = CharacterIdentity.ComputeContentIdHash(contentId);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ComputeContentIdHashThrowsWhenZero()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CharacterIdentity.ComputeContentIdHash(0UL));
    }

    [Fact]
    public void GetShortPrefixReturnsEightCharacters()
    {
        string hash = CharacterIdentity.ComputeContentIdHash(42UL);
        string prefix = CharacterIdentity.GetShortPrefix(hash);

        Assert.Equal(8, prefix.Length);
        Assert.StartsWith(prefix, hash, StringComparison.Ordinal);
    }
}
