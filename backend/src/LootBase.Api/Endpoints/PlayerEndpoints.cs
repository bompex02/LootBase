using System.Globalization;
using System.Security.Claims;
using LootBase.Application.Abstractions.Inventory;
using LootBase.Application.Abstractions.Persistence;
using LootBase.Application.Players;
using LootBase.Domain.Games;
using LootBase.Infrastructure.Inventory;
using LootBase.Infrastructure.Persistence;
using Microsoft.Extensions.Caching.Distributed;

namespace LootBase.Api.Endpoints;

public static class PlayerEndpoints
{
    public static IEndpointRouteBuilder MapPlayerEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/players/{steamId64}", async (
            string steamId64,
            IPlayerProfileService playerProfiles,
            int? appId,
            CancellationToken cancellationToken) =>
        {
            var profile = await playerProfiles.GetAsync(
                steamId64,
                appId ?? SteamGames.CounterStrike2,
                cancellationToken);

            return profile is null ? Results.NotFound() : Results.Ok(profile);
        })
        .WithTags("Players");

        app.MapGet("/api/players/{steamId64}/items", async (
            string steamId64,
            IUserRepository users,
            int? appId,
            int? page,
            int? pageSize,
            string? sort,
            string? q,
            string? type,
            string? exterior,
            string? rarity,
            LootBaseDbContext db,
            IDistributedCache cache,
            PriceTrendModelHolder modelHolder,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            // Clamp at the trust boundary: no page 0, no pageSize=1000000, and no
            // page so big that the (page - 1) * pageSize offset overflows
            var size = Math.Clamp(pageSize ?? 24, 1, 100);
            var query = new InventoryItemsQuery(
                Math.Clamp(page ?? 1, 1, int.MaxValue / size),
                size,
                sort,
                q,
                type,
                exterior,
                rarity);

            // shortcut: predictions aren't stored in the DB, so this sort loads every matching
            // item and pages in memory - fine for a few thousand items, persist predictions if inventories get bigger
            var sortByPrediction = sort is "prediction-up" or "prediction-down";

            var result = await users.GetInventoryItemsAsync(
                steamId64,
                appId ?? SteamGames.CounterStrike2,
                sortByPrediction ? query with { Page = 1, PageSize = int.MaxValue } : query,
                cancellationToken);

            var predictions = await PredictionEndpoints.GetPredictionsAsync(
                result.Items.Select(item => item.MarketHashName).ToList(),
                modelHolder,
                db,
                cache,
                loggerFactory.CreateLogger("Predictions"),
                cancellationToken);

            var items = result.Items.Select(item => item with { Prediction = predictions.GetValueOrDefault(item.MarketHashName) });

            if (sortByPrediction)
            {
                // Items without a prediction always go last, whichever direction
                items = items
                    .OrderBy(item => item.Prediction is null)
                    .ThenBy(item => sort == "prediction-up" ? -item.Prediction?.Probability : item.Prediction?.Probability)
                    .ThenBy(item => item.MarketHashName)
                    .Skip((query.Page - 1) * query.PageSize)
                    .Take(query.PageSize);
            }

            return Results.Ok(result with { Items = items.ToList() });
        })
        .WithTags("Players");

        app.MapGet("/api/players/{steamId64}/items/filters", async (
            string steamId64,
            IUserRepository users,
            int? appId,
            CancellationToken cancellationToken) =>
            Results.Ok(await users.GetInventoryFilterOptionsAsync(
                steamId64,
                appId ?? SteamGames.CounterStrike2,
                cancellationToken)))
        .WithTags("Players");

        app.MapPost("/api/players/{steamId64}/inventory/refresh", async (
            string steamId64,
            ClaimsPrincipal principal,
            HttpContext httpContext,
            IInventoryRefreshService refreshService,
            CancellationToken cancellationToken) =>
        {
            var callerSteamId64 = principal.FindFirstValue(ClaimTypes.NameIdentifier);
            if (callerSteamId64 != steamId64)
            {
                return Results.Forbid();
            }

            try
            {
                var profile = await refreshService.RefreshAsync(
                    steamId64,
                    SteamGames.CounterStrike2,
                    cancellationToken);

                return Results.Ok(profile);
            }
            catch (SteamRateLimitedException ex)
            {
                var retryAfterSeconds = (int)Math.Ceiling(ex.RetryAfter.TotalSeconds);
                httpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);

                return Results.Json(
                    new { code = "steam_rate_limited", error = ex.Message, retryAfterSeconds },
                    statusCode: StatusCodes.Status429TooManyRequests);
            }
            catch (InvalidOperationException ex) when (ex.Message == Cs2SteamInventoryProvider.InventoryPrivateMessage)
            {
                return Results.Json(
                    new { code = "steam_inventory_private", error = ex.Message },
                    statusCode: StatusCodes.Status400BadRequest);
            }
            catch (InvalidOperationException ex) when (
                ex.Message.StartsWith(Cs2SteamInventoryProvider.InventoryRequestFailedMessage, StringComparison.Ordinal))
            {
                return Results.Json(
                    new { code = "steam_inventory_error", error = ex.Message },
                    statusCode: StatusCodes.Status502BadGateway);
            }
        })
        .RequireAuthorization()
        .WithTags("Players");

        return app;
    }
}
