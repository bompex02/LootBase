using System.Security.Cryptography;
using System.Text;
using LootBase.Application.Abstractions.Pricing;
using LootBase.Infrastructure.Auth.Steam;
using Microsoft.Extensions.Options;

namespace LootBase.Api.Endpoints;

public static class PricingEndpoints
{
    public static IEndpointRouteBuilder MapPricingEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/pricing/items", async (
            string[]? marketHashNames,
            string? currency,
            IPricingCatalog pricingCatalog,
            CancellationToken cancellationToken) =>
        {
            var names = ParseMarketHashNames(marketHashNames);
            if (names.Count == 0)
            {
                return Results.BadRequest(new { error = "Provide at least one marketHashNames value." });
            }

            var items = await pricingCatalog.GetItemsAsync(
                names,
                currency ?? "EUR",
                cancellationToken);

            return Results.Ok(items);
        })
        .WithTags("Pricing");

        app.MapGet("/api/pricing/items/{*marketHashName}", async (
            string marketHashName,
            string? currency,
            IPricingCatalog pricingCatalog,
            CancellationToken cancellationToken) =>
        {
            var item = await pricingCatalog.GetItemAsync(
                marketHashName,
                currency ?? "EUR",
                cancellationToken);

            return item is null ? Results.NotFound() : Results.Ok(item);
        })
        .WithTags("Pricing");

        app.MapGet("/api/pricing/history/{*marketHashName}", async (
            string marketHashName,
            string? currency,
            IPricingHistoryProvider pricingHistory,
            CancellationToken cancellationToken) =>
        {
            var history = await pricingHistory.GetHistoryAsync(
                marketHashName,
                currency ?? "EUR",
                cancellationToken);

            return history is null ? Results.NotFound() : Results.Ok(history);
        })
        .WithTags("Pricing");

        // Public and unauthenticated on purpose: read-only counts, nothing
        // sensitive - safe for a monitoring page to poll
        app.MapGet("/api/pricing/status", async (
            string? currency,
            IPricingHistoryProvider pricingHistory,
            CancellationToken cancellationToken) =>
        {
            var status = await pricingHistory.GetPipelineStatusAsync(currency ?? "EUR", cancellationToken);
            return Results.Ok(status);
        })
        .WithTags("Pricing");

        // Meant for an external daily scheduler (e.g. a cron job hitting this
        // URL) - runs to completion within the request.
        app.MapPost("/api/pricing/snapshot-all", async (
            HttpRequest request,
            string? currency,
            IOptions<SteamOptions> steamOptions,
            IPricingHistoryProvider pricingHistory,
            CancellationToken cancellationToken) =>
        {
            if (!IsAuthorizedForPricingOps(request, steamOptions.Value))
            {
                return Results.Unauthorized();
            }

            var written = await pricingHistory.SnapshotAllAsync(currency ?? "EUR", cancellationToken);
            return Results.Ok(new { written });
        })
        .WithTags("Pricing");

        return app;
    }

    // Gates the internal jobs (snapshot-all, retrain) - checks the
    // X-Backfill-Key header against the configured secret; if the secret
    // is not set, no requests are authorized. Name kept from the old Steam
    // backfill so the deployed secret and schedulers keep working
    // Internal, not private: PredictionEndpoints reuses the same gate for /api/predictions/retrain
    internal static bool IsAuthorizedForPricingOps(HttpRequest request, SteamOptions steamOptions)
    {
        var expectedSecret = steamOptions.MarketBackfillSecret;
        var providedSecret = request.Headers["X-Backfill-Key"].ToString();
        return !string.IsNullOrWhiteSpace(expectedSecret) &&
            CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(providedSecret),
                Encoding.UTF8.GetBytes(expectedSecret));
    }

    private static IReadOnlyCollection<string> ParseMarketHashNames(IEnumerable<string>? marketHashNames)
    {
        if (marketHashNames is null)
        {
            return [];
        }

        return marketHashNames
            .SelectMany(value => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToArray();
    }
}
