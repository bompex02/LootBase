using System.Text.Json;
using LootBase.Application.Abstractions.Pricing;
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

    // Null when no model is deployed yet or the item lacks enough history -
    // the UI then just hides the badge
    public static async Task<PricePredictionDto?> GetPredictionAsync(
        string marketHashName,
        PriceTrendModelHolder modelHolder,
        LootBaseDbContext db,
        IDistributedCache cache,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var predictions = await GetPredictionsAsync([marketHashName], modelHolder, db, cache, logger, cancellationToken);
        return predictions.GetValueOrDefault(marketHashName);
    }

    // Items without a model or enough history are simply missing from the result.
    // Predictions only enrich a response: if Redis or the model fail, the caller
    // gets fewer predictions instead of a failed request.
    public static async Task<Dictionary<string, PricePredictionDto>> GetPredictionsAsync(
        IReadOnlyCollection<string> marketHashNames,
        PriceTrendModelHolder modelHolder,
        LootBaseDbContext db,
        IDistributedCache cache,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var predictions = new Dictionary<string, PricePredictionDto>();
        if (await modelHolder.GetModelAsync() is not { } model)
        {
            return predictions;
        }

        try
        {
            var names = marketHashNames.Distinct().ToList();

            // The cache is thread-safe, so lookups run concurrently (the DbContext below can't)
            var cached = await Task.WhenAll(names.Select(name => cache.GetStringAsync(CacheKey(name), cancellationToken)));
            var uncached = new List<string>();
            for (var i = 0; i < names.Count; i++)
            {
                if (cached[i] is null)
                {
                    uncached.Add(names[i]);
                }
                else if (cached[i] != NoHistory)
                {
                    predictions[names[i]] = JsonSerializer.Deserialize<PricePredictionDto>(cached[i]!, JsonOptions)!;
                }
            }

            if (uncached.Count == 0)
            {
                return predictions;
            }

            var features = (await PriceTrendDataset.GetLatestFeaturesAsync(db, uncached, cancellationToken)).ToList();
            var results = model.Predict(features.Select(feature => feature.Value).ToList());

            // TTL-only cache, no date in the key: the entry simply falls out
            // ~24h after it was written, so the next request (same day or
            // next) recomputes - no cleanup job needed
            var writes = new List<Task>();
            for (var i = 0; i < features.Count; i++)
            {
                var dto = new PricePredictionDto(results[i].GoesUp, results[i].Probability);
                predictions[features[i].Key] = dto;
                writes.Add(cache.SetStringAsync(CacheKey(features[i].Key), JsonSerializer.Serialize(dto, JsonOptions), CacheOptions, cancellationToken));
            }

            // Remember "not enough history" too, so those items skip the feature query until the entry expires
            writes.AddRange(uncached
                .Where(name => !predictions.ContainsKey(name))
                .Select(name => cache.SetStringAsync(CacheKey(name), NoHistory, CacheOptions, cancellationToken)));
            await Task.WhenAll(writes);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Price-trend predictions unavailable, returning results without them.");
        }

        return predictions;
    }

    private const string NoHistory = "none";

    private static string CacheKey(string marketHashName) => $"prediction:{marketHashName}";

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
