using System;
using System.IO;
using System.Net.Http;
using Constantine.Core;
using Constantine.Game;
using Constantine.Game.Collectors;
using Constantine.Windows;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Networking.Http;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using AchievementSheet = Lumina.Excel.Sheets.Achievement;
using AdventureSheet = Lumina.Excel.Sheets.Adventure;
using AozActionSheet = Lumina.Excel.Sheets.AozAction;
using BuddyEquipSheet = Lumina.Excel.Sheets.BuddyEquip;
using CharaMakeCustomizeSheet = Lumina.Excel.Sheets.CharaMakeCustomize;
using CompanionSheet = Lumina.Excel.Sheets.Companion;
using EmoteSheet = Lumina.Excel.Sheets.Emote;
using GlassesSheet = Lumina.Excel.Sheets.Glasses;
using MountSheet = Lumina.Excel.Sheets.Mount;
using OrchestrionSheet = Lumina.Excel.Sheets.Orchestrion;
using OrnamentSheet = Lumina.Excel.Sheets.Ornament;
using TripleTriadCardSheet = Lumina.Excel.Sheets.TripleTriadCard;
using TripleTriadResidentSheet = Lumina.Excel.Sheets.TripleTriadResident;

namespace Constantine;

public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/dutyexport";

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ICommandManager _commandManager;
    private readonly IClientState _clientState;
    private readonly IUnlockState _unlockState;
    private readonly IDutyState _dutyState;
    private readonly IPluginLog _pluginLog;
    private readonly SyncCoordinator _coordinator;
    private readonly WindowSystem _windowSystem = new("Constantine");
    private readonly MainWindow _mainWindow;
    private readonly IUnlockState.UnlockDelegate _unlockHandler;
    private readonly IDutyState.DutyCompletedDelegate _dutyCompletedHandler;
    private bool _disposed;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IClientState clientState,
        IPlayerState playerState,
        IObjectTable objectTable,
        IUnlockState unlockState,
        IDataManager dataManager,
        IDutyState dutyState,
        IFramework framework,
        IPluginLog pluginLog)
    {
        _pluginInterface = pluginInterface;
        _commandManager = commandManager;
        _clientState = clientState;
        _unlockState = unlockState;
        _dutyState = dutyState;
        _pluginLog = pluginLog;

        Configuration configuration = _pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        ConfigurationSettingsStore settingsStore = new(_pluginInterface, configuration, message => _pluginLog.Warning("{Message}", message));
        IGameCategoryCollector[] collectors =
        [
            new DutyCollector(unlockState, dataManager, pluginLog),
            new QuestCollector(unlockState, dataManager, pluginLog),
            new OwnedRowCollector<MountSheet>(ProgressionCategories.Mounts, dataManager, pluginLog, static row => !row.Singular.IsEmpty, unlockState.IsMountUnlocked),
            new OwnedRowCollector<CompanionSheet>(ProgressionCategories.Minions, dataManager, pluginLog, static row => !row.Singular.IsEmpty, unlockState.IsCompanionUnlocked),
            new OwnedRowCollector<OrchestrionSheet>(ProgressionCategories.OrchestrionRolls, dataManager, pluginLog, static row => !row.Name.IsEmpty, unlockState.IsOrchestrionUnlocked),
            new OwnedRowCollector<TripleTriadCardSheet>(ProgressionCategories.TripleTriadCards, dataManager, pluginLog, static row => !row.Name.IsEmpty, unlockState.IsTripleTriadCardUnlocked),
            new OwnedRowCollector<EmoteSheet>(ProgressionCategories.Emotes, dataManager, pluginLog, static row => !row.Name.IsEmpty && row.UnlockLink != 0, unlockState.IsEmoteUnlocked),
            // A hairstyle has ~18 CharaMakeCustomize rows (one per race and gender)
            // sharing one UnlockLink, which is the id hairstyle items point at
            // (ItemAction.Data[0]) and that the website stores as game_id.
            new OwnedRowCollector<CharaMakeCustomizeSheet>(
                ProgressionCategories.Hairstyles,
                dataManager,
                pluginLog,
                static row => row.IsPurchasable && row.UnlockLink != 0,
                unlockState.IsCharaMakeCustomizeUnlocked,
                idOf: static row => row.UnlockLink,
                groupOf: static row => row.UnlockLink),
            new OwnedRowCollector<BuddyEquipSheet>(ProgressionCategories.Bardings, dataManager, pluginLog, static row => !row.Name.IsEmpty, unlockState.IsBuddyEquipUnlocked),
            new OwnedRowCollector<OrnamentSheet>(ProgressionCategories.FashionAccessories, dataManager, pluginLog, static row => !row.Singular.IsEmpty, unlockState.IsOrnamentUnlocked),
            // Facewear unlocks by GlassesStyle; the first Glasses row of each style
            // is the style row listed on the website.
            new OwnedRowCollector<GlassesSheet>(
                ProgressionCategories.Facewear,
                dataManager,
                pluginLog,
                static row => !row.Name.IsEmpty,
                unlockState.IsGlassesUnlocked,
                groupOf: static row => row.Style.RowId),

            // The website's Logs page (its src/md/features/logs.md).
            new OwnedRowCollector<AchievementSheet>(
                ProgressionCategories.Achievements,
                dataManager,
                pluginLog,
                static row => !row.Name.IsEmpty,
                unlockState.IsAchievementComplete,
                isReady: () => unlockState.IsAchievementListLoaded),
            new OwnedRowCollector<AdventureSheet>(ProgressionCategories.Sightseeing, dataManager, pluginLog, static row => !row.Name.IsEmpty, unlockState.IsAdventureComplete),
            new OwnedRowCollector<AozActionSheet>(ProgressionCategories.BlueMageSpells, dataManager, pluginLog, static row => row.Action.RowId != 0, unlockState.IsAozActionUnlocked),
            new OwnedRowCollector<TripleTriadResidentSheet>(ProgressionCategories.TripleTriadNpcs, dataManager, pluginLog, static _ => true, TripleTriadNpcs.IsBeaten),
        ];
        DalamudSnapshotSource snapshotSource = new(clientState, playerState, objectTable, dataManager, framework, pluginLog, collectors);

        _coordinator = new SyncCoordinator(
            snapshotSource,
            settingsStore,
            CreateSyncClientLease,
            allowLocalDebugHttp: AllowLocalDebugHttp(),
            logError: (message, exception) => _pluginLog.Error(exception, "{Message}", message),
            logInformation: message => _pluginLog.Information("{Message}", message));

        _mainWindow = new MainWindow(
            AllowLocalDebugHttp(),
            settingsStore.ServerUrl,
            settingsStore.SyncToken,
            _coordinator.GetSnapshotView,
            _coordinator.GetSyncView,
            _coordinator.IsAutoSyncEnabledForCharacter,
            _coordinator.SetAutoSyncEnabledForCharacter,
            _coordinator.TrySaveConnectionSettings,
            () => _ = _coordinator.RefreshSnapshotAsync(allowAutoSync: false),
            () => _ = _coordinator.VerifyConnectionAsync(),
            () => _ = _coordinator.SyncNowAsync(),
            () => _ = _coordinator.SaveJsonFileAsync(Path.Combine(_pluginInterface.GetPluginConfigDirectory(), "exports")),
            CopyLatestSnapshotToClipboard);

        _windowSystem.AddWindow(_mainWindow);
        _commandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Toggle the Constantine window (FFXIV Dungeon Tracker export and sync).",
        });

        _pluginInterface.UiBuilder.Draw += OnDrawUi;
        _pluginInterface.UiBuilder.OpenMainUi += OnOpenMainUi;
        _pluginInterface.UiBuilder.OpenConfigUi += OnOpenMainUi;

        _unlockHandler = _ => SafeInvoke("schedule unlock capture", () => _coordinator.ScheduleDebouncedCapture(allowAutoSync: true));
        _dutyCompletedHandler = _ => SafeInvoke("schedule duty completion capture", () => _coordinator.ScheduleDebouncedCapture(allowAutoSync: true));

        _clientState.Login += OnLogin;
        _clientState.Logout += OnLogout;
        _unlockState.Unlock += _unlockHandler;
        _dutyState.DutyCompleted += _dutyCompletedHandler;

        if (_clientState.IsLoggedIn)
        {
            _coordinator.ScheduleDebouncedCapture(allowAutoSync: false);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        RunCleanupStep("unsubscribe DutyCompleted", () => _dutyState.DutyCompleted -= _dutyCompletedHandler);
        RunCleanupStep("unsubscribe Unlock", () => _unlockState.Unlock -= _unlockHandler);
        RunCleanupStep("unsubscribe Logout", () => _clientState.Logout -= OnLogout);
        RunCleanupStep("unsubscribe Login", () => _clientState.Login -= OnLogin);

        RunCleanupStep("unsubscribe OpenConfigUi", () => _pluginInterface.UiBuilder.OpenConfigUi -= OnOpenMainUi);
        RunCleanupStep("unsubscribe OpenMainUi", () => _pluginInterface.UiBuilder.OpenMainUi -= OnOpenMainUi);
        RunCleanupStep("unsubscribe Draw", () => _pluginInterface.UiBuilder.Draw -= OnDrawUi);

        RunCleanupStep("remove command handler", () => _commandManager.RemoveHandler(CommandName));
        RunCleanupStep("remove windows", _windowSystem.RemoveAllWindows);
        RunCleanupStep("dispose sync coordinator", _coordinator.Dispose);
    }

    private void OnCommand(string command, string arguments) => SafeInvoke($"handle {CommandName}", () =>
    {
        _mainWindow.Toggle();
        if (_mainWindow.IsOpen && _clientState.IsLoggedIn)
        {
            _ = _coordinator.RefreshSnapshotAsync(allowAutoSync: false);
        }
    });

    private void OnDrawUi() => SafeInvoke("draw plugin UI", _windowSystem.Draw);

    private void OnOpenMainUi() => SafeInvoke("open main UI", () =>
    {
        _mainWindow.IsOpen = true;
        if (_clientState.IsLoggedIn)
        {
            _ = _coordinator.RefreshSnapshotAsync(allowAutoSync: false);
        }
    });

    private void OnLogin() => SafeInvoke("handle login", _coordinator.OnLogin);

    private void OnLogout(int type, int code) => SafeInvoke("handle logout", _coordinator.OnLogout);

    private void CopyLatestSnapshotToClipboard() => SafeInvoke("copy JSON snapshot to clipboard", () =>
    {
        CharacterSyncSnapshot? snapshot = _coordinator.GetLatestSnapshot();
        if (snapshot is null)
        {
            _coordinator.ReportStatusMessage("No progression snapshot is ready yet.");
            return;
        }

        string compactJson = CharacterSyncJsonSerializer.SerializeCompact(snapshot);
        ImGui.SetClipboardText(compactJson);
        _coordinator.ReportStatusMessage($"Copied compact JSON ({snapshot.Categories.Count} category(s)) to clipboard.");
    });

    private static SyncClientLease CreateSyncClientLease(Uri baseUri)
    {
        HappyEyeballsCallback happyEyeballs = new();
        try
        {
            SocketsHttpHandler handler = TrackerSyncClient.CreateDefaultHandler();
            handler.ConnectCallback = happyEyeballs.ConnectCallback;
            TrackerSyncClient client = new(baseUri, handler);
            return new SyncClientLease(client, happyEyeballs);
        }
        catch
        {
            happyEyeballs.Dispose();
            throw;
        }
    }

    private void SafeInvoke(string actionName, Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            _pluginLog.Error(exception, "Failed to {ActionName}.", actionName);
        }
    }

    private void RunCleanupStep(string stepName, Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            _pluginLog.Error(exception, "Failed during plugin teardown step: {CleanupStep}.", stepName);
        }
    }

    private static bool AllowLocalDebugHttp()
    {
#if DEBUG
        return true;
#else
        string? configuration = System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyConfigurationAttribute>(typeof(Plugin).Assembly)?
            .Configuration;
        return string.Equals(configuration, "Debug", StringComparison.OrdinalIgnoreCase);
#endif
    }
}
