using System.Collections.Concurrent;
using LootBase.Application.Abstractions.Pricing;
using LootBase.Domain.Pricing;
using LootBase.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace LootBase.Infrastructure.Pricing;

public sealed class ItemPriceSnapshotStore(
    LootBaseDbContext dbContext,
    ILogger<ItemPriceSnapshotStore> logger)
{
    private const int HistoryDays = 90;

    // Saves a DB round trip per page view; per process, so with several
    // instances each one checks once a day - the unique index stays the
    // real guard against duplicates
    private static readonly ConcurrentDictionary<string, DateOnly> LastSnapshotDateByItem = new(StringComparer.OrdinalIgnoreCase);

    public async Task RecordDailySnapshotAsync(
        string marketHashName,
        string currency,
        decimal? price,
        int quantity,
        CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var key = $"{currency}:{marketHashName}";

        if (LastSnapshotDateByItem.TryGetValue(key, out var lastDate) && lastDate == today)
        {
            return;
        }

        try
        {
            var existing = await dbContext.ItemPriceSnapshots.FirstOrDefaultAsync(
                snapshot => snapshot.MarketHashName == marketHashName &&
                    snapshot.Currency == currency &&
                    snapshot.CapturedDate == today,
                cancellationToken);

            if (existing is null)
            {
                dbContext.ItemPriceSnapshots.Add(new ItemPriceSnapshot
                {
                    MarketHashName = marketHashName,
                    Currency = currency,
                    CapturedDate = today,
                    Price = price,
                    Quantity = quantity
                });
            }
            else
            {
                existing.Price = price;
                existing.Quantity = quantity;
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            LastSnapshotDateByItem[key] = today;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiscardPendingSnapshots();
            logger.LogWarning(ex, "Recording daily price snapshot for {MarketHashName} failed.", marketHashName);
        }
    }

    // Same job as RecordDailySnapshotAsync, but for the whole catalog at once:
    // one query to see what's already captured today, one bulk insert for
    // the rest - instead of one SELECT + SaveChanges per item.
    public async Task<int> RecordDailySnapshotsBatchAsync(
        string currency,
        IReadOnlyList<DailySnapshotItemDto> items,
        CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var alreadyCaptured = await dbContext.ItemPriceSnapshots
            .Where(snapshot => snapshot.Currency == currency && snapshot.CapturedDate == today)
            .Select(snapshot => snapshot.MarketHashName)
            .ToHashSetAsync(StringComparer.OrdinalIgnoreCase, cancellationToken);

        var newSnapshots = items
            .Where(item => !alreadyCaptured.Contains(item.MarketHashName))
            .Select(item => new ItemPriceSnapshot
            {
                MarketHashName = item.MarketHashName,
                Currency = currency,
                CapturedDate = today,
                Price = item.Price,
                Quantity = item.Quantity
            })
            .ToList();

        if (newSnapshots.Count == 0)
        {
            return 0;
        }

        dbContext.ItemPriceSnapshots.AddRange(newSnapshots);
        await dbContext.SaveChangesAsync(cancellationToken);
        return newSnapshots.Count;
    }

    public Task<DateOnly?> GetLastDailySnapshotDateAsync(string currency, CancellationToken cancellationToken) =>
        dbContext.ItemPriceSnapshots
            .Where(snapshot => snapshot.Currency == currency && snapshot.Source == "skinport")
            .MaxAsync(snapshot => (DateOnly?)snapshot.CapturedDate, cancellationToken);

    public async Task<IReadOnlyList<PricingHistoryDailyPointDto>> GetDailySnapshotsAsync(
        string marketHashName,
        string currency,
        CancellationToken cancellationToken)
    {
        var cutoff = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-HistoryDays);

        var snapshots = await dbContext.ItemPriceSnapshots
            .Where(snapshot =>
                snapshot.MarketHashName == marketHashName &&
                snapshot.Currency == currency &&
                snapshot.CapturedDate >= cutoff)
            .OrderBy(snapshot => snapshot.CapturedDate)
            .ToListAsync(cancellationToken);

        return snapshots
            .Select(snapshot => new PricingHistoryDailyPointDto(
                snapshot.CapturedDate,
                snapshot.Price,
                snapshot.Quantity))
            .ToList();
    }

    // Seeds historical price snapshots from Skinport period aggregates (7d, 30d, and 90d) if they do not already exist    
    public async Task SeedFromSkinportPeriodsAsync(
        string marketHashName,
        string currency,
        IReadOnlyList<PricingHistoryPeriodDto> periods,
        CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var anchors = new (string Period, int DaysAgo)[] { ("7d", 7), ("30d", 30), ("90d", 90) };

        foreach (var (periodKey, daysAgo) in anchors)
        {
            var period = periods.FirstOrDefault(candidate => candidate.Period == periodKey);
            if (period is null)
            {
                continue;
            }

            var date = today.AddDays(-daysAgo);
            var exists = await dbContext.ItemPriceSnapshots.AnyAsync(
                snapshot => snapshot.MarketHashName == marketHashName &&
                    snapshot.Currency == currency &&
                    snapshot.CapturedDate == date,
                cancellationToken);

            if (exists)
            {
                continue;
            }

            dbContext.ItemPriceSnapshots.Add(new ItemPriceSnapshot
            {
                MarketHashName = marketHashName,
                Currency = currency,
                CapturedDate = date,
                Price = period.Price,
                Quantity = period.Volume,
                Source = "skinport_period"
            });
        }

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            // A concurrent request seeded the same anchors first - nothing lost
            DiscardPendingSnapshots();
            logger.LogDebug(ex, "Seeding period anchors for {MarketHashName} raced another request.", marketHashName);
        }
    }

    // Two requests (same or another instance) can both see "no row yet" and
    // insert the same (name, currency, date) - the loser hits the unique
    // index. Its entity would stay tracked as Added on the request's shared
    // DbContext and fail every later SaveChanges in that request, so drop it
    private void DiscardPendingSnapshots()
    {
        foreach (var entry in dbContext.ChangeTracker.Entries<ItemPriceSnapshot>()
                     .Where(entry => entry.State == EntityState.Added)
                     .ToList())
        {
            entry.State = EntityState.Detached;
        }
    }
}
