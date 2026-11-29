using System;
using System.Security.Cryptography;
using System.Text;

namespace Constantine.Core;

/// <summary>
/// Encrypts the sync token at rest with Windows DPAPI for the current user, so
/// a copied or shared pluginConfigs folder does not leak it.
/// Code running as the same Windows user (including other plugins) can still
/// decrypt it; DPAPI protects files, not the running game.
/// </summary>
public static class SyncTokenProtection
{
    private static readonly byte[] Entropy = "Constantine.SyncToken.v1"u8.ToArray();

    /// <summary>Returns the base64 DPAPI blob for <paramref name="token"/>, or empty for an empty token.</summary>
    public static string Protect(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (token.Length == 0)
        {
            return string.Empty;
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Sync token protection needs Windows DPAPI.");
        }

        byte[] encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(encrypted);
    }

    /// <summary>
    /// Decrypts a value from <see cref="Protect"/>. False when it cannot be read:
    /// another Windows user or PC, a damaged value, or no DPAPI.
    /// </summary>
    public static bool TryUnprotect(string? protectedToken, out string token)
    {
        token = string.Empty;
        if (string.IsNullOrEmpty(protectedToken))
        {
            return true;
        }

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            byte[] decrypted = ProtectedData.Unprotect(Convert.FromBase64String(protectedToken), Entropy, DataProtectionScope.CurrentUser);
            token = Encoding.UTF8.GetString(decrypted);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
