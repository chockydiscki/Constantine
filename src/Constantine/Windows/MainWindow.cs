using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Constantine.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace Constantine.Windows;

internal sealed class MainWindow : Window
{
    private const int MaxUrlBytes = 256;
    private const int MaxTokenBytes = 256;
    private static readonly Vector4 ReadyColor = new(0.35f, 0.85f, 0.45f, 1.0f);
    private static readonly Vector4 WaitingColor = new(0.95f, 0.78f, 0.30f, 1.0f);
    private static readonly Vector4 ErrorColor = new(0.95f, 0.35f, 0.35f, 1.0f);
    private static readonly Vector4 MutedColor = new(0.70f, 0.70f, 0.70f, 1.0f);

    private readonly Func<CoordinatorSnapshotView> _getSnapshotView;
    private readonly Func<CoordinatorSyncView> _getSyncView;
    private readonly Func<string, bool> _isAutoSyncEnabledForCharacter;
    private readonly Action<string, bool> _setAutoSyncEnabledForCharacter;
    private readonly Func<string, string, bool> _trySaveConnectionSettings;
    private readonly Action _requestRefresh;
    private readonly Action _requestVerifyConnection;
    private readonly Action _requestManualSync;
    private readonly Action _requestSaveJsonFile;
    private readonly Action _requestCopyJsonToClipboard;

    private readonly bool _allowCustomServerUrl;
    private string _serverUrlInput;
    private string _syncTokenInput;
    private bool _settingsDirty;

    public MainWindow(
        bool allowCustomServerUrl,
        string initialServerUrl,
        string initialSyncToken,
        Func<CoordinatorSnapshotView> getSnapshotView,
        Func<CoordinatorSyncView> getSyncView,
        Func<string, bool> isAutoSyncEnabledForCharacter,
        Action<string, bool> setAutoSyncEnabledForCharacter,
        Func<string, string, bool> trySaveConnectionSettings,
        Action requestRefresh,
        Action requestVerifyConnection,
        Action requestManualSync,
        Action requestSaveJsonFile,
        Action requestCopyJsonToClipboard)
        : base("Constantine###ConstantineMainWindow")
    {
        _allowCustomServerUrl = allowCustomServerUrl;
        _serverUrlInput = initialServerUrl ?? string.Empty;
        _syncTokenInput = initialSyncToken ?? string.Empty;
        _getSnapshotView = getSnapshotView;
        _getSyncView = getSyncView;
        _isAutoSyncEnabledForCharacter = isAutoSyncEnabledForCharacter;
        _setAutoSyncEnabledForCharacter = setAutoSyncEnabledForCharacter;
        _trySaveConnectionSettings = trySaveConnectionSettings;
        _requestRefresh = requestRefresh;
        _requestVerifyConnection = requestVerifyConnection;
        _requestManualSync = requestManualSync;
        _requestSaveJsonFile = requestSaveJsonFile;
        _requestCopyJsonToClipboard = requestCopyJsonToClipboard;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(460, 480),
            MaximumSize = new Vector2(900, 900),
        };
    }

    public override void Draw()
    {
        CoordinatorSnapshotView snapshotView = _getSnapshotView();
        CoordinatorSyncView syncView = _getSyncView();

        DrawCharacterSummarySection(snapshotView);
        ImGui.Separator();
        DrawWebsiteSyncSection(snapshotView, syncView);
        ImGui.Separator();
        DrawLocalExportSection(snapshotView, syncView);
    }

    private void DrawCharacterSummarySection(CoordinatorSnapshotView snapshotView)
    {
        ImGui.TextUnformatted("Character & Progression");

        if (snapshotView.IsReady)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, ReadyColor))
            {
                ImGui.TextUnformatted($"Ready — {snapshotView.CharacterName} ({snapshotView.HomeWorld}) [{snapshotView.CharacterHashPrefix}]");
            }

            ImGui.TextUnformatted($"Unlocked duties: {snapshotView.DutiesUnlockedCount}    Cleared duties: {snapshotView.DutiesCompletedCount}");
            ImGui.TextUnformatted($"Completed quests: {snapshotView.QuestsCompletedCount}");
            if (ImGui.TreeNodeEx($"Collectibles ({ProgressionCategories.Collectibles.Length} kinds)###CollectiblesSummary"))
            {
                foreach ((string key, string label) in ProgressionCategories.Collectibles)
                {
                    ImGui.TextUnformatted($"{label}: {snapshotView.OwnedCounts.GetValueOrDefault(key)}");
                }

                ImGui.TreePop();
            }

            if (ImGui.TreeNodeEx($"Logs ({ProgressionCategories.Logs.Length} kinds)###LogsSummary"))
            {
                foreach ((string key, string label) in ProgressionCategories.Logs)
                {
                    ImGui.TextUnformatted($"{label}: {snapshotView.OwnedCounts.GetValueOrDefault(key)}");
                }

                using (ImRaii.PushColor(ImGuiCol.Text, MutedColor))
                {
                    ImGui.TextWrapped("Achievements sync after the game has loaded them: open the Achievements window once after logging in.");
                }

                ImGui.TreePop();
            }

            if (snapshotView.LastRefreshedAt is { } refreshedAt)
            {
                using (ImRaii.PushColor(ImGuiCol.Text, MutedColor))
                {
                    ImGui.TextUnformatted($"Last read: {refreshedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)}");
                }
            }
        }
        else
        {
            using (ImRaii.PushColor(ImGuiCol.Text, WaitingColor))
            {
                ImGui.TextUnformatted("Waiting for character login");
            }

            ImGui.TextUnformatted("Unlocked duties: 0    Cleared duties: 0");
            ImGui.TextUnformatted("Completed quests: 0");
        }

        if (ImGui.Button("Refresh"))
        {
            _requestRefresh();
        }
    }

    private void DrawWebsiteSyncSection(CoordinatorSnapshotView snapshotView, CoordinatorSyncView syncView)
    {
        ImGui.TextUnformatted("Automatic Website Sync");

        if (_allowCustomServerUrl)
        {
            if (ImGui.InputText("Server URL (Debug build)", ref _serverUrlInput, MaxUrlBytes))
            {
                _settingsDirty = true;
            }
        }
        else
        {
            ImGui.TextUnformatted($"Server: {TrackerEndpoints.OfficialServerUrl}");
        }

        if (ImGui.InputText("Sync Token", ref _syncTokenInput, MaxTokenBytes, ImGuiInputTextFlags.Password))
        {
            _settingsDirty = true;
        }

        if (ImGui.Button("Paste"))
        {
            string? clipboardText = ImGui.GetClipboardText();
            if (!string.IsNullOrWhiteSpace(clipboardText))
            {
                _syncTokenInput = clipboardText.Trim();
                _settingsDirty = true;
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("Clear"))
        {
            _syncTokenInput = string.Empty;
            _settingsDirty = true;
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(!_settingsDirty))
        {
            if (ImGui.Button("Save Settings"))
            {
                if (_trySaveConnectionSettings(_serverUrlInput, _syncTokenInput))
                {
                    _settingsDirty = false;
                }
            }
        }

        if (_settingsDirty)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, WaitingColor))
            {
                ImGui.TextUnformatted("Unsaved changes — click Save Settings before syncing.");
            }
        }

        using (ImRaii.Disabled(syncView.IsBusy))
        {
            if (ImGui.Button("Verify Connection"))
            {
                if (_settingsDirty)
                {
                    if (!_trySaveConnectionSettings(_serverUrlInput, _syncTokenInput))
                    {
                        return;
                    }

                    _settingsDirty = false;
                }

                _requestVerifyConnection();
            }
        }

        if (!string.IsNullOrEmpty(syncView.VerifiedProfileText))
        {
            using (ImRaii.PushColor(ImGuiCol.Text, ReadyColor))
            {
                ImGui.TextWrapped(syncView.VerifiedProfileText);
            }
        }

        if (snapshotView.IsReady && !string.IsNullOrEmpty(snapshotView.CharacterHash))
        {
            bool autoSyncEnabled = _isAutoSyncEnabledForCharacter(snapshotView.CharacterHash);
            if (ImGui.Checkbox("Enable automatic sync for this character", ref autoSyncEnabled))
            {
                _setAutoSyncEnabledForCharacter(snapshotView.CharacterHash, autoSyncEnabled);
            }
        }
        else
        {
            using (ImRaii.Disabled(true))
            {
                bool disabledCheckbox = false;
                ImGui.Checkbox("Enable automatic sync for this character", ref disabledCheckbox);
            }
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool inCooldown = syncView.CooldownEndsAt is { } cooldownEndsAt && cooldownEndsAt > now;
        bool disableSyncNow = !snapshotView.IsReady || syncView.IsBusy || inCooldown;

        using (ImRaii.Disabled(disableSyncNow))
        {
            string buttonLabel = inCooldown && syncView.CooldownEndsAt is { } endsAt
                ? string.Create(CultureInfo.InvariantCulture, $"Sync Now ({Math.Ceiling((endsAt - now).TotalSeconds):0}s)")
                : "Sync Now";

            if (ImGui.Button(buttonLabel))
            {
                if (_settingsDirty)
                {
                    if (!_trySaveConnectionSettings(_serverUrlInput, _syncTokenInput))
                    {
                        return;
                    }

                    _settingsDirty = false;
                }

                _requestManualSync();
            }
        }

        if (syncView.LastSyncedAt is { } lastSyncedAt)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, MutedColor))
            {
                ImGui.TextUnformatted($"Last synced: {lastSyncedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");
            }
        }

        if (!string.IsNullOrEmpty(syncView.StatusMessage))
        {
            Vector4 statusColor = syncView.IsAutoSyncPaused ? ErrorColor : MutedColor;
            using (ImRaii.PushColor(ImGuiCol.Text, statusColor))
            {
                ImGui.TextWrapped(syncView.StatusMessage);
            }
        }
    }

    private void DrawLocalExportSection(CoordinatorSnapshotView snapshotView, CoordinatorSyncView syncView)
    {
        if (!ImGui.CollapsingHeader("Local JSON Export"))
        {
            return;
        }

        using (ImRaii.Disabled(!snapshotView.IsReady || syncView.IsBusy))
        {
            if (ImGui.Button("Save JSON File"))
            {
                _requestSaveJsonFile();
            }

            ImGui.SameLine();
            if (ImGui.Button("Copy JSON to Clipboard"))
            {
                _requestCopyJsonToClipboard();
            }
        }
    }
}
