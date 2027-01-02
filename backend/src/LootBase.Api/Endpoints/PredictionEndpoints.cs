using LootBase.Application.Abstractions.Pricing;
using LootBase.Infrastructure.Auth.Steam;
using LootBase.Infrastructure.Persistence;
using LootBase.PricePrediction;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace LootBase.Api.Endpoints;

public static class PredictionEndpoints
{
    // In-process on purpose, not Redis: a prediction is cheap to recompute
    // from the DB, and a Redis lookup per item (24 per inventory page, one
    // per item when sorting by prediction) was most of the Upstash command
    // quota. Each instance keeps its own copy; a restart just recomputes
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(24);

    // Null when no model is deployed yet or the item lacks enough history -
    // the UI then just hides the badge
    public static async Task<PricePredictionDto?> GetPredictionAsync(
        string marketHashName,
        PriceTrendModelHolder modelHolder,
        LootBaseDbContext db,
        IMemoryCache cache,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var predictions = await GetPredictionsAsync([marketHashName], modelHolder, db, cache, logger, cancellationToken);
        return predictions.GetValueOrDefault(marketHashName);
    }

    // Items without a model or enough history are simply missing from the result.
    // Predictions only enrich a response: if the DB or the model fail, the caller
    // gets fewer predictions instead of a failed request.
    public static async Task<Dictionary<string, PricePredictionDto>> GetPredictionsAsync(
        IReadOnlyCollection<string> marketHashNames,
        PriceTrendModelHolder modelHolder,
        LootBaseDbContext db,
        IMemoryCache cache,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var predictions = new Dictionary<string, PricePredictionDto>();
        if (await modelHolder.GetModelAsync() is not { } loaded)
        {
            return predictions;
        }

        try
        {
            var uncached = new List<string>();
            foreach (var name in marketHashNames.Distinct())
            {
                if (!cache.TryGetValue(CacheKey(loaded, name), out CachedPrediction? cached))
                {
                    uncached.Add(name);
                }
                else if (cached!.Prediction is { } prediction)
                {
                    predictions[name] = prediction;
                }
            }

            if (uncached.Count == 0)
            {
                return predictions;
            }

            var features = (await PriceTrendDataset.GetLatestFeaturesAsync(db, uncached, cancellationToken)).ToList();
            var results = loaded.Model.Predict(features.Select(feature => feature.Value).ToList());

            // TTL-only cache, no date in the key: the entry simply falls out
            // ~24h after it was written, so the next request recomputes
            for (var i = 0; i < features.Count; i++)
            {
                var dto = new PricePredictionDto(results[i].GoesUp, results[i].Probability);
                predictions[features[i].Key] = dto;
                cache.Set(CacheKey(loaded, features[i].Key), new CachedPrediction(dto), CacheDuration);
            }

            // Remember "not enough history" too, so those items skip the feature query until the entry expires
            foreach (var name in uncached.Where(name => !predictions.ContainsKey(name)))
            {
                cache.Set(CacheKey(loaded, name), new CachedPrediction(null), CacheDuration);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Price-trend predictions unavailable, returning results without them.");
        }

        return predictions;
    }

    // TrainedAt is the model version: after a retrain, predictions of the old model are no longer found
    private static string CacheKey(PriceTrendModelHolder.LoadedModel loaded, string marketHashName) =>
        $"prediction:{loaded.TrainedAt.Ticks}:{marketHashName}";

    // Null Prediction = the item lacks enough history
    private sealed record CachedPrediction(PricePredictionDto? Prediction);

    public static IEndpointRouteBuilder MapPredictionEndpoints(this IEndpointRouteBuilder app)
    {
        // Meant for a weekly scheduler (GitHub Actions), same auth gate as
        // the pricing jobs - runs to completion within the request like
        // snapshot-all; no redeploy/restart is needed to pick up the retrained model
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

            // Saves the artifact to the DB; this instance swaps it in now,
            // the others within PriceTrendModelHolder's check interval
            var result = await PriceTrendTraining.RunAsync(db, cancellationToken);
            modelHolder.Invalidate();
            await modelHolder.GetModelAsync();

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
