using System.Collections.Generic;
using Constantine.Core;
using Dalamud.Plugin.Services;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using NativeUiState = FFXIVClientStructs.FFXIV.Client.Game.UI.UIState;

namespace Constantine.Game.Collectors;

internal sealed class DutyCollector : IGameCategoryCollector
{
    private readonly IUnlockState _unlockState;
    private readonly IDataManager _dataManager;
    private readonly IPluginLog _pluginLog;
    private readonly List<CachedDutyRow> _cachedDutyRows = [];
    private bool _dutyRowsLoaded;

    public DutyCollector(
        IUnlockState unlockState,
        IDataManager dataManager,
        IPluginLog pluginLog)
    {
        _unlockState = unlockState;
        _dataManager = dataManager;
        _pluginLog = pluginLog;
    }

    public string CategoryKey => ProgressionCategories.Duties;

    public CategoryReadResult Collect()
    {
        EnsureDutyRowsLoaded();
        if (!_dutyRowsLoaded)
        {
            return CategoryReadResult.NotLoaded(CategoryKey);
        }

        List<DutyReadEntry> entries = new(_cachedDutyRows.Count);
        foreach (CachedDutyRow cachedRow in _cachedDutyRows)
        {
            bool isUnlocked = _unlockState.IsInstanceContentUnlocked(cachedRow.InstanceContent);
            bool isCompleted = IsInstanceContentCompletedSafe(cachedRow.InstanceContent.RowId);
            if (isUnlocked || isCompleted)
            {
                entries.Add(new DutyReadEntry(
                    ContentFinderConditionRowId: cachedRow.ContentFinderConditionRowId,
                    InstanceContentRowId: cachedRow.InstanceContent.RowId,
                    IsUnlocked: isUnlocked,
                    IsCompleted: isCompleted));
            }
        }

        return SnapshotBuilder.BuildDutyCategory(entries);
    }

    private void EnsureDutyRowsLoaded()
    {
        if (_dutyRowsLoaded)
        {
            return;
        }

        ExcelSheet<ContentFinderCondition>? sheet = _dataManager.GetExcelSheet<ContentFinderCondition>();
        if (sheet is null)
        {
            _pluginLog.Warning("ContentFinderCondition Excel sheet was unavailable.");
            return;
        }

        foreach (ContentFinderCondition conditionRow in sheet)
        {
            if (conditionRow.RowId == 0 || conditionRow.Name.IsEmpty)
            {
                continue;
            }

            if (conditionRow.ContentLinkType != 1)
            {
                continue;
            }

            if (conditionRow.Content.GetValueOrDefault<InstanceContent>() is { RowId: > 0 } instanceContent)
            {
                _cachedDutyRows.Add(new CachedDutyRow(conditionRow.RowId, instanceContent));
            }
        }

        _dutyRowsLoaded = true;
        _pluginLog.Information("Cached {DutyRowCount} InstanceContent-backed ContentFinderCondition rows.", _cachedDutyRows.Count);
    }

    private static unsafe bool IsInstanceContentCompletedSafe(uint instanceContentRowId)
    {
        if (instanceContentRowId == 0 || NativeUiState.Instance() == null)
        {
            return false;
        }

        return NativeUiState.IsInstanceContentCompleted(instanceContentRowId);
    }

    private readonly record struct CachedDutyRow(uint ContentFinderConditionRowId, InstanceContent InstanceContent);
}
