namespace LootBase.Application.Players;

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int TotalCount);
