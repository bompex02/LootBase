using LootBase.Application.Abstractions.Persistence;

namespace LootBase.Application.Players;

public sealed class PlayerProfileService(IUserRepository users) : IPlayerProfileService
{
    public async Task<PlayerProfileDto?> GetAsync(string steamId64, int appId, CancellationToken cancellationToken)
    {
        var user = await users.GetBySteamIdAsync(steamId64, cancellationToken);
        if (user is null)
        {
            return null;
        }

        var items = user.InventoryItems
            .Where(item => item.AppId == appId)
            .ToList();

        var currency = items.FirstOrDefault()?.Currency ?? "EUR";

        return new PlayerProfileDto(
            user.SteamId64,
            user.PersonaName,
            user.AvatarUrl,
            items.Sum(item => item.TotalPrice),
            currency,
            items.Sum(item => item.Quantity),
            user.LastInventoryRefreshAt);
    }
}
