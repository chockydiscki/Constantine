using System;
using System.Collections.Generic;
using Constantine.Core;
using Dalamud.Plugin.Services;
using Lumina.Excel;

namespace Constantine.Game.Collectors;

/// <summary>
/// Reads which rows of one game sheet the player owns (mounts, emotes, ...) and
/// sends their row ids as the category's "unlocked" list. Reads only the
/// local player's own unlock state through <see cref="IUnlockState"/>.
/// </summary>
internal sealed class OwnedRowCollector<TRow> : IGameCategoryCollector
    where TRow : struct, IExcelRow<TRow>
{
    private readonly IDataManager _dataManager;
    private readonly IPluginLog _pluginLog;
    private readonly Func<TRow, bool> _isListed;
    private readonly Func<TRow, bool> _isOwned;
    private readonly Func<TRow, uint> _idOf;
    private readonly Func<TRow, uint>? _groupOf;
    private readonly Func<bool>? _isReady;
    private readonly List<TRow> _rows = [];
    private bool _rowsLoaded;

    public OwnedRowCollector(
        string categoryKey,
        IDataManager dataManager,
        IPluginLog pluginLog,
        Func<TRow, bool> isListed,
        Func<TRow, bool> isOwned,
        Func<TRow, uint>? idOf = null,
        Func<TRow, uint>? groupOf = null,
        Func<bool>? isReady = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(categoryKey);
        CategoryKey = categoryKey;
        _dataManager = dataManager;
        _pluginLog = pluginLog;
        _isListed = isListed;
        _isOwned = isOwned;
        _idOf = idOf ?? (static row => row.RowId);
        _groupOf = groupOf;
        _isReady = isReady;
    }

    public string CategoryKey { get; }

    public CategoryReadResult Collect()
    {
        EnsureRowsLoaded();
        // isReady is false while the game has not filled the store yet (the
        // achievement list arrives only after the game asks the server); the
        // category is then left out of the sync rather than sent empty.
        if (!_rowsLoaded || (_isReady is not null && !_isReady()))
        {
            return CategoryReadResult.NotLoaded(CategoryKey);
        }

        List<uint> owned = [];
        foreach (TRow row in _rows)
        {
            if (_isOwned(row))
            {
                uint id = _idOf(row);
                if (id != 0)
                {
                    owned.Add(id);
                }
            }
        }

        return CategoryReadResult.Loaded(CategoryKey, SnapshotBuilder.NormalizeIds(owned));
    }

    private void EnsureRowsLoaded()
    {
        if (_rowsLoaded)
        {
            return;
        }

        ExcelSheet<TRow>? sheet = _dataManager.GetExcelSheet<TRow>();
        if (sheet is null)
        {
            _pluginLog.Warning("{Sheet} Excel sheet was unavailable.", typeof(TRow).Name);
            return;
        }

        HashSet<uint>? seenGroups = _groupOf is not null ? [] : null;
        foreach (TRow row in sheet)
        {
            if (row.RowId == 0 || !_isListed(row))
            {
                continue;
            }

            if (_groupOf is not null && !seenGroups!.Add(_groupOf(row)))
            {
                continue;
            }

            _rows.Add(row);
        }

        _rowsLoaded = true;
        _pluginLog.Information("Cached {Count} {Sheet} rows.", _rows.Count, typeof(TRow).Name);
    }
}
