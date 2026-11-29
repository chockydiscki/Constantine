using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Constantine.Core;
using Constantine.Game.Collectors;
using Dalamud.Plugin.Services;

namespace Constantine.Game;

internal sealed class DalamudSnapshotSource : IGameSnapshotSource
{
    private readonly IClientState _clientState;
    private readonly IPlayerState _playerState;
    private readonly IObjectTable _objectTable;
    private readonly IDataManager _dataManager;
    private readonly IFramework _framework;
    private readonly IPluginLog _pluginLog;
    private readonly IReadOnlyList<IGameCategoryCollector> _collectors;

    public DalamudSnapshotSource(
        IClientState clientState,
        IPlayerState playerState,
        IObjectTable objectTable,
        IDataManager dataManager,
        IFramework framework,
        IPluginLog pluginLog,
        IReadOnlyList<IGameCategoryCollector> collectors)
    {
        _clientState = clientState;
        _playerState = playerState;
        _objectTable = objectTable;
        _dataManager = dataManager;
        _framework = framework;
        _pluginLog = pluginLog;
        _collectors = collectors;
    }

    public Task<RawCharacterCapture?> CaptureOnMainThreadAsync(CancellationToken cancellationToken)
    {
        return _framework.RunOnTick(TryCaptureOnMainThread, cancellationToken: cancellationToken);
    }

    private RawCharacterCapture? TryCaptureOnMainThread()
    {
        if (!_framework.IsInFrameworkUpdateThread)
        {
            throw new InvalidOperationException("DalamudSnapshotSource.TryCaptureOnMainThread must run on the main framework thread.");
        }

        if (!_clientState.IsLoggedIn
            || !_playerState.IsLoaded
            || _playerState.ContentId == 0
            || _objectTable.LocalPlayer is not { } localPlayer)
        {
            return null;
        }

        string characterHash = CharacterIdentity.ComputeContentIdHash(_playerState.ContentId);
        string characterName = localPlayer.Name.TextValue;
        string homeWorld = localPlayer.HomeWorld.ValueNullable?.Name.ExtractText() ?? string.Empty;
        string gameVersion = _dataManager.GameData.Repositories.TryGetValue("ffxiv", out Lumina.Data.Repository? repository)
            ? repository.Version
            : string.Empty;

        List<CategoryReadResult> categories = new(_collectors.Count);
        foreach (IGameCategoryCollector collector in _collectors)
        {
            try
            {
                categories.Add(collector.Collect());
            }
            catch (Exception exception)
            {
                _pluginLog.Error(exception, "Collector for category {CategoryKey} failed; treating as not loaded.", collector.CategoryKey);
                categories.Add(CategoryReadResult.NotLoaded(collector.CategoryKey));
            }
        }

        return new RawCharacterCapture
        {
            CapturedAt = DateTimeOffset.UtcNow,
            GameVersion = gameVersion,
            CharacterHash = characterHash,
            CharacterName = characterName,
            HomeWorld = homeWorld,
            Categories = categories,
        };
    }
}
