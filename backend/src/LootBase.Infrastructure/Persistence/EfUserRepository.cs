using LootBase.Application.Abstractions.Persistence;
using LootBase.Application.Players;
using LootBase.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace LootBase.Infrastructure.Persistence;

public sealed class EfUserRepository(LootBaseDbContext dbContext) : IUserRepository
{
    public Task<User?> GetBySteamIdAsync(string steamId64, CancellationToken cancellationToken)
    {
        return dbContext.Users
            .Include(user => user.InventoryItems)
            .Include(user => user.InventorySnapshots)
            .FirstOrDefaultAsync(user => user.SteamId64 == steamId64, cancellationToken);
    }

    public async Task<User> UpsertSteamUserAsync(
        string steamId64,
        string personaName,
        string? avatarUrl,
        CancellationToken cancellationToken)
    {
        var user = await dbContext.Users
            .Include(x => x.InventoryItems)
            .FirstOrDefaultAsync(x => x.SteamId64 == steamId64, cancellationToken);

        if (user is null)
        {
            user = new User
            {
                SteamId64 = steamId64,
                PersonaName = personaName,
                AvatarUrl = avatarUrl
            };

            dbContext.Users.Add(user);
        }
        else
        {
            user.PersonaName = personaName;
            user.AvatarUrl = avatarUrl;
            user.LastSeenAt = DateTimeOffset.UtcNow;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return user;
    }

    public async Task<IReadOnlyCollection<User>> GetUsersWithInventoriesAsync(
        int appId,
        CancellationToken cancellationToken)
    {
        return await dbContext.Users
            .Include(user => user.InventoryItems.Where(item => item.AppId == appId))
            .AsNoTracking()
            .ToListAsync(cancellationToken);
    }

    public async Task<PagedResult<InventoryItemDto>> GetInventoryItemsAsync(
        string steamId64,
        int appId,
        InventoryItemsQuery query,
        CancellationToken cancellationToken)
    {
        var items = dbContext.InventoryItems
            .AsNoTracking()
            .Where(item => item.User!.SteamId64 == steamId64 && item.AppId == appId);

        if (!string.IsNullOrWhiteSpace(query.Q))
        {
            // ToLower+Contains instead of EF.Functions.ILike: works on Postgres and the InMemory dev DB
            var q = query.Q.Trim().ToLower();
            items = items.Where(item => item.DisplayName.ToLower().Contains(q) || item.MarketHashName.ToLower().Contains(q));
        }

        if (!string.IsNullOrWhiteSpace(query.Type))
        {
            items = items.Where(item => item.Type == query.Type);
        }

        if (!string.IsNullOrWhiteSpace(query.Exterior))
        {
            items = items.Where(item => item.Exterior == query.Exterior);
        }

        if (!string.IsNullOrWhiteSpace(query.Rarity))
        {
            items = items.Where(item => item.Rarity == query.Rarity);
        }

        // Display fields are identical per MarketHashName, so Max() just picks that value in SQL
        var grouped = items
            .GroupBy(item => new { item.MarketHashName, item.Currency })
            .Select(group => new
            {
                group.Key.MarketHashName,
                group.Key.Currency,
                AssetId = group.Min(item => item.AssetId)!,
                DisplayName = group.Max(item => item.DisplayName)!,
                IconUrl = group.Max(item => item.IconUrl),
                Type = group.Max(item => item.Type),
                Exterior = group.Max(item => item.Exterior),
                Rarity = group.Max(item => item.Rarity),
                Quantity = group.Sum(item => item.Quantity),
                TotalPrice = group.Sum(item => item.UnitPrice * item.Quantity) // TotalPrice is not a DB column
            });

        var totalCount = await grouped.CountAsync(cancellationToken);

        var sorted = query.Sort switch
        {
            "value-asc" => grouped.OrderBy(item => item.TotalPrice),
            "unitprice-desc" => grouped.OrderByDescending(item => item.Quantity == 0 ? 0 : item.TotalPrice / item.Quantity),
            "quantity-desc" => grouped.OrderByDescending(item => item.Quantity),
            "name-asc" => grouped.OrderBy(item => item.DisplayName),
            "name-desc" => grouped.OrderByDescending(item => item.DisplayName),
            _ => grouped.OrderByDescending(item => item.TotalPrice)
        };

        var page = await sorted
            .ThenBy(item => item.MarketHashName) // tie-breaker so paging is stable
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<InventoryItemDto>(
            page.Select(item => new InventoryItemDto(
                    item.AssetId,
                    item.MarketHashName,
                    item.DisplayName,
                    item.IconUrl,
                    item.Type,
                    item.Exterior,
                    item.Rarity,
                    item.Quantity,
                    item.Quantity == 0 ? 0 : item.TotalPrice / item.Quantity,
                    item.TotalPrice,
                    item.Currency))
                .ToList(),
            totalCount);
    }

    public async Task<InventoryFilterOptions> GetInventoryFilterOptionsAsync(
        string steamId64,
        int appId,
        CancellationToken cancellationToken)
    {
        var items = dbContext.InventoryItems
            .AsNoTracking()
            .Where(item => item.User!.SteamId64 == steamId64 && item.AppId == appId);

        // Only values the player actually owns, so every option yields results
        Task<List<string>> DistinctAsync(IQueryable<string?> values) => values
            .Where(value => value != null && value != "")
            .Select(value => value!)
            .Distinct()
            .OrderBy(value => value)
            .ToListAsync(cancellationToken);

        // Sequential: one DbContext can't run queries in parallel
        var types = await DistinctAsync(items.Select(item => item.Type));
        var exteriors = await DistinctAsync(items.Select(item => item.Exterior));
        var rarities = await DistinctAsync(items.Select(item => item.Rarity));

        return new InventoryFilterOptions(types, exteriors, rarities);
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        return dbContext.SaveChangesAsync(cancellationToken);
    }
}
