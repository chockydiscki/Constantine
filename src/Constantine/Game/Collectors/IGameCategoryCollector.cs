using Constantine.Core;

namespace Constantine.Game.Collectors;

internal interface IGameCategoryCollector
{
    string CategoryKey { get; }

    CategoryReadResult Collect();
}
