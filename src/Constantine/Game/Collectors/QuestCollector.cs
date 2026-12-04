using System.Collections.Generic;
using Constantine.Core;
using Dalamud.Plugin.Services;
using Lumina.Excel;
using QuestSheet = Lumina.Excel.Sheets.Quest;

namespace Constantine.Game.Collectors;

/// <summary>
/// Reads which quests the local player has completed through <see cref="IUnlockState"/>
/// and emits their full <see cref="QuestSheet"/> row ids (65536+ range) as the
/// <c>"quests"</c> category's <c>"completed"</c> list.
/// </summary>
internal sealed class QuestCollector(
    IUnlockState unlockState,
    IDataManager dataManager,
    IPluginLog pluginLog) : IGameCategoryCollector
{
    private const uint MinQuestRowId = 65536;

    private readonly List<QuestSheet> _rows = [];
    private bool _rowsLoaded;

    public string CategoryKey => ProgressionCategories.Quests;

    public CategoryReadResult Collect()
    {
        EnsureRowsLoaded();
        if (!_rowsLoaded)
        {
            return CategoryReadResult.NotLoaded(CategoryKey);
        }

        List<uint> completed = [];
        foreach (QuestSheet row in _rows)
        {
            if (unlockState.IsQuestCompleted(row))
            {
                completed.Add(row.RowId);
            }
        }

        return CategoryReadResult.LoadedCompleted(CategoryKey, SnapshotBuilder.NormalizeIds(completed));
    }

    private void EnsureRowsLoaded()
    {
        if (_rowsLoaded)
        {
            return;
        }

        ExcelSheet<QuestSheet>? sheet = dataManager.GetExcelSheet<QuestSheet>();
        if (sheet is null)
        {
            pluginLog.Warning("Quest Excel sheet was unavailable.");
            return;
        }

        foreach (QuestSheet row in sheet)
        {
            if (row.RowId > MinQuestRowId && !row.Name.IsEmpty)
            {
                _rows.Add(row);
            }
        }

        _rowsLoaded = true;
        pluginLog.Information("Cached {Count} Quest rows.", _rows.Count);
    }
}
