using LootBase.Infrastructure.Persistence;
using LootBase.PricePrediction;
using Microsoft.EntityFrameworkCore;

namespace LootBase.Api;

// Always registered; the model stays null until the DB has an artifact row -
// keeps the endpoint from dealing with "service not registered" at all.
//
// /api/predictions/retrain only reaches one instance, so every instance
// checks the artifact's TrainedAt now and then and reloads when it changed
public sealed class PriceTrendModelHolder(
    IServiceScopeFactory scopeFactory,
    ILogger<PriceTrendModelHolder> logger)
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim reloadGate = new(1, 1);
    private volatile LoadedModel? loaded;
    private long nextCheckAtTicks;

    public async Task<PriceTrendModel?> GetModelAsync()
    {
        var current = loaded;

        // Requests never queue up behind a reload: if one is running, they use the current model
        if (DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref nextCheckAtTicks) || !await reloadGate.WaitAsync(0))
        {
            return current?.Model;
        }

        try
        {
            Interlocked.Exchange(ref nextCheckAtTicks, (DateTimeOffset.UtcNow + CheckInterval).UtcTicks);

            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<LootBaseDbContext>();
            if (!db.Database.IsRelational())
            {
                return null;
            }

            // Trained and uploaded offline via the LootBase.PricePrediction CLI or
            // the retrain endpoint - no row yet just means items get no prediction
            var trainedAt = await db.PriceTrendModelArtifacts
                .Where(artifact => artifact.Id == 1)
                .Select(artifact => (DateTime?)artifact.TrainedAt)
                .FirstOrDefaultAsync();
            if (trainedAt is null || trainedAt == current?.TrainedAt)
            {
                return current?.Model;
            }

            var bytes = await db.PriceTrendModelArtifacts
                .Where(artifact => artifact.Id == 1)
                .Select(artifact => artifact.Bytes)
                .FirstAsync();

            var reloaded = new LoadedModel(PriceTrendModel.LoadFromBytes(bytes), trainedAt.Value);
            loaded = reloaded;
            logger.LogInformation("Loaded price-trend model trained at {TrainedAt}.", trainedAt);
            return reloaded.Model;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Checking for a newer price-trend model failed; keeping the current one.");
            return current?.Model;
        }
        finally
        {
            reloadGate.Release();
        }
    }

    // Makes the next GetModelAsync check the DB right away instead of waiting out the interval
    public void Invalidate() => Interlocked.Exchange(ref nextCheckAtTicks, 0);

    private sealed record LoadedModel(PriceTrendModel Model, DateTime TrainedAt);
}
