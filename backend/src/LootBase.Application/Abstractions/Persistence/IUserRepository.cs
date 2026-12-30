using LootBase.Application.Players;
using LootBase.Domain.Users;

namespace LootBase.Application.Abstractions.Persistence;

public interface IUserRepository
{
    Task<User?> GetBySteamIdAsync(string steamId64, CancellationToken cancellationToken);

    Task<User> UpsertSteamUserAsync(string steamId64, string personaName, string? avatarUrl, CancellationToken cancellationToken);

    Task<IReadOnlyCollection<User>> GetUsersWithInventoriesAsync(int appId, CancellationToken cancellationToken);

    Task<PagedResult<InventoryItemDto>> GetInventoryItemsAsync(
        string steamId64,
        int appId,
        InventoryItemsQuery query,
        CancellationToken cancellationToken);

    Task<InventoryFilterOptions> GetInventoryFilterOptionsAsync(
        string steamId64,
        int appId,
        CancellationToken cancellationToken);

    Task SaveChangesAsync(CancellationToken cancellationToken);
}
