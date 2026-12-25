using System.Text.Json;
using LootBase.Infrastructure.Auth.Steam;
using LootBase.Infrastructure.Persistence;
using LootBase.PricePrediction;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Options;

namespace LootBase.Api.Endpoints;

public static class PredictionEndpoints
{
    private static readonly DistributedCacheEntryOptions CacheOptions = new()
    {
        AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(24)
    };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public sealed record PricePredictionDto(bool GoesUp, float Probability);

    // Used by /api/items/details. Null when no model is deployed yet or the
    // item lacks enough history - the item page then just hides the badge
    public static async Task<PricePredictionDto?> GetPredictionAsync(
        string marketHashName,
        PriceTrendModelHolder modelHolder,
        LootBaseDbContext db,
        IDistributedCache cache,
        CancellationToken cancellationToken)
    {
        if (modelHolder.Model is not { } model)
        {
            return null;
        }

        var cacheKey = $"prediction:{marketHashName}";
        var cached = await cache.GetStringAsync(cacheKey, cancellationToken);
        if (cached is not null)
        {
            return JsonSerializer.Deserialize<PricePredictionDto>(cached, JsonOptions);
        }

        var features = await PriceTrendDataset.GetLatestFeaturesAsync(db, marketHashName, cancellationToken);
        if (features is null)
        {
            return null;
        }

        var prediction = model.Predict(features);
        var dto = new PricePredictionDto(prediction.GoesUp, prediction.Probability);

        // TTL-only cache, no date in the key: the entry simply falls out
        // ~24h after it was written, so the next request (same day or
        // next) recomputes - no cleanup job needed
        await cache.SetStringAsync(cacheKey, JsonSerializer.Serialize(dto, JsonOptions), CacheOptions, cancellationToken);

        return dto;
    }

    public static IEndpointRouteBuilder MapPredictionEndpoints(this IEndpointRouteBuilder app)
    {
        // Meant for a weekly scheduler (GitHub Actions), same auth gate as
        // the pricing jobs - runs to completion within the request like
        // snapshot-all, and swaps the live in-memory model immediately so no
        // redeploy/restart is needed to pick up the retrained one
        app.MapPost("/api/predictions/retrain", async (
            HttpRequest request,
            LootBaseDbContext db,
            IOptions<SteamOptions> steamOptions,
            PriceTrendModelHolder modelHolder,
            CancellationToken cancellationToken) =>
        {
            if (!PricingEndpoints.IsAuthorizedForPricingOps(request, steamOptions.Value))
            {
                return Results.Unauthorized();
            }

            var result = await PriceTrendTraining.RunAsync(db, cancellationToken);
            modelHolder.Model = result.Model;

            return Results.Ok(new
            {
                trainedOn = result.Train.Count,
                testedOn = result.Test.Count,
                accuracy = result.Metrics.Accuracy,
                auc = result.Metrics.AreaUnderRocCurve
            });
        })
        .WithTags("Predictions");

        return app;
    }
}
