namespace LootBase.Application.Players;

public sealed record InventoryFilterOptions(
    IReadOnlyList<string> Types,
    IReadOnlyList<string> Exteriors,
    IReadOnlyList<string> Rarities);
