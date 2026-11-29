using System;
using System.Collections.Generic;
using System.Threading;
using Constantine.Core;
using Dalamud.Configuration;
using Dalamud.Plugin;

namespace Constantine;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 3;

    /// <summary>Only used by Debug builds; Release builds always use the official server.</summary>
    public string ServerUrl { get; set; } = string.Empty;

    /// <summary>
    /// Version 2 kept the token here in plain text. It is moved into
    /// <see cref="ProtectedSyncToken"/> on load and stays empty.
    /// </summary>
    public string SyncToken { get; set; } = string.Empty;

    /// <summary>The sync token encrypted with DPAPI for the current Windows user (base64).</summary>
    public string ProtectedSyncToken { get; set; } = string.Empty;

    public HashSet<string> AutoSyncCharacterHashes { get; set; } = new(StringComparer.Ordinal);

    public Dictionary<string, Dictionary<string, string>> LastSyncedDigestsByCharacter { get; set; } = new(StringComparer.Ordinal);

    public void Normalize()
    {
        Version = 3;
        ServerUrl ??= string.Empty;
        SyncToken ??= string.Empty;
        ProtectedSyncToken ??= string.Empty;
        AutoSyncCharacterHashes = AutoSyncCharacterHashes is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(AutoSyncCharacterHashes, StringComparer.Ordinal);

        Dictionary<string, Dictionary<string, string>> normalizedDigests = new(StringComparer.Ordinal);
        if (LastSyncedDigestsByCharacter is not null)
        {
            foreach (KeyValuePair<string, Dictionary<string, string>> characterEntry in LastSyncedDigestsByCharacter)
            {
                if (string.IsNullOrWhiteSpace(characterEntry.Key) || characterEntry.Value is null)
                {
                    continue;
                }

                normalizedDigests[characterEntry.Key] = new Dictionary<string, string>(characterEntry.Value, StringComparer.Ordinal);
            }
        }

        LastSyncedDigestsByCharacter = normalizedDigests;
    }
}

internal sealed class ConfigurationSettingsStore : ISyncSettingsStore
{
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly Configuration _configuration;
    private readonly Lock _settingsLock = new();
    private string _syncToken;

    public ConfigurationSettingsStore(IDalamudPluginInterface pluginInterface, Configuration configuration, Action<string> logWarning)
    {
        _pluginInterface = pluginInterface;
        _configuration = configuration;
        _configuration.Normalize();

        if (_configuration.SyncToken.Length > 0)
        {
            // Move a version 2 plain-text token into the encrypted field.
            _syncToken = _configuration.SyncToken;
            _configuration.ProtectedSyncToken = SyncTokenProtection.Protect(_syncToken);
            _configuration.SyncToken = string.Empty;
            _pluginInterface.SavePluginConfig(_configuration);
        }
        else if (!SyncTokenProtection.TryUnprotect(_configuration.ProtectedSyncToken, out _syncToken))
        {
            logWarning("The saved sync token cannot be read on this Windows account; paste it again.");
            _syncToken = string.Empty;
        }
    }

    public string ServerUrl
    {
        get
        {
            lock (_settingsLock)
            {
                return _configuration.ServerUrl;
            }
        }
    }

    public string SyncToken
    {
        get
        {
            lock (_settingsLock)
            {
                return _syncToken;
            }
        }
    }

    public bool IsAutoSyncEnabledForCharacter(string characterHash)
    {
        lock (_settingsLock)
        {
            return _configuration.AutoSyncCharacterHashes.Contains(characterHash);
        }
    }

    public bool SetAutoSyncEnabledForCharacter(string characterHash, bool enabled)
    {
        lock (_settingsLock)
        {
            bool changed = enabled
                ? _configuration.AutoSyncCharacterHashes.Add(characterHash)
                : _configuration.AutoSyncCharacterHashes.Remove(characterHash);

            if (changed)
            {
                _pluginInterface.SavePluginConfig(_configuration);
            }

            return changed;
        }
    }

    public bool SaveConnectionSettings(string serverUrl, string syncToken)
    {
        lock (_settingsLock)
        {
            bool changed = !string.Equals(_configuration.ServerUrl, serverUrl, StringComparison.Ordinal)
                || !string.Equals(_syncToken, syncToken, StringComparison.Ordinal);

            if (!changed)
            {
                return false;
            }

            _configuration.ServerUrl = serverUrl;
            _configuration.ProtectedSyncToken = SyncTokenProtection.Protect(syncToken);
            _configuration.SyncToken = string.Empty;
            _syncToken = syncToken;
            _pluginInterface.SavePluginConfig(_configuration);
            return true;
        }
    }

    public IReadOnlyDictionary<string, string>? GetLastSyncedDigests(string characterHash)
    {
        lock (_settingsLock)
        {
            if (!_configuration.LastSyncedDigestsByCharacter.TryGetValue(characterHash, out Dictionary<string, string>? stored))
            {
                return null;
            }

            return new Dictionary<string, string>(stored, StringComparer.Ordinal);
        }
    }

    public void MergeSyncedDigests(string characterHash, IReadOnlyDictionary<string, string> updatedDigests)
    {
        if (updatedDigests.Count == 0)
        {
            return;
        }

        lock (_settingsLock)
        {
            if (!_configuration.LastSyncedDigestsByCharacter.TryGetValue(characterHash, out Dictionary<string, string>? stored))
            {
                stored = new Dictionary<string, string>(StringComparer.Ordinal);
                _configuration.LastSyncedDigestsByCharacter[characterHash] = stored;
            }

            bool changed = false;
            foreach (KeyValuePair<string, string> entry in updatedDigests)
            {
                if (!stored.TryGetValue(entry.Key, out string? existing)
                    || !string.Equals(existing, entry.Value, StringComparison.Ordinal))
                {
                    stored[entry.Key] = entry.Value;
                    changed = true;
                }
            }

            if (changed)
            {
                _pluginInterface.SavePluginConfig(_configuration);
            }
        }
    }
}
