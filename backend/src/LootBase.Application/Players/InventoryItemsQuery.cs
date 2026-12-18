namespace LootBase.Application.Players;

public sealed record InventoryItemsQuery(
    int Page,
    int PageSize,
    string? Sort,
    string? Q,
    string? Type,
    string? Exterior,
    string? Rarity);
