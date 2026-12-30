using LootBase.Application.Abstractions.Persistence;
using LootBase.Application.Abstractions.Pricing;
using LootBase.Infrastructure.Persistence;
using Microsoft.Extensions.Caching.Distributed;

namespace LootBase.Api.Endpoints;

public static class ItemsEndpoints
{
    public static IEndpointRouteBuilder MapItemsEndpoints(this IEndpointRouteBuilder app)
    {
        // Everything the item page needs above the fold in one round trip
        app.MapGet("/api/items/details/{*marketHashName}", async (
            string marketHashName,
            string? currency,
            IItemCatalogRepository itemCatalog,
            IPricingCatalog pricingCatalog,
            LootBaseDbContext db,
            IDistributedCache cache,
            PriceTrendModelHolder modelHolder,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            // Sequential on purpose: the repositories share one scoped DbContext
            var pricing = await pricingCatalog.GetItemAsync(marketHashName, currency ?? "EUR", cancellationToken);
            if (pricing is null)
            {
                return Results.NotFound();
            }

            var metadata = await itemCatalog.GetMetadataAsync(marketHashName, cancellationToken);
            var prediction = await PredictionEndpoints.GetPredictionAsync(
                marketHashName, modelHolder, db, cache, loggerFactory.CreateLogger("Predictions"), cancellationToken);

            return Results.Ok(new { metadata, pricing, prediction });
        })
        .WithTags("Items");

        return app;
    }
}
