using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using LootBase.Application.Abstractions.Pricing;
using LootBase.Infrastructure.Coordination;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;

namespace LootBase.Infrastructure.Pricing;

// Price and history both come from one bulk Skinport call (/v1/sales/history); current price = last_24_hours
public sealed class PricingProvider(
    HttpClient httpClient,
    IDistributedCache distributedCache,
    IDistributedLock distributedLock,
    ItemPriceSnapshotStore snapshotStore,
    ILogger<PricingProvider> logger) : IPricingCatalog, IPricingHistoryProvider
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(6);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<string, CatalogSnapshot> MemoryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.OrdinalIgnoreCase);
    // Covers the multi-MB download; released right after it anyway
    private static readonly TimeSpan CatalogFetchLease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaxWaitForOtherInstance = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LockPollInterval = TimeSpan.FromMilliseconds(500);


    public async Task<PriceQuote?> GetPriceAsync(
        string marketHashName,
        string currency,
        CancellationToken cancellationToken)
    {
        var item = await GetItemAsync(marketHashName, currency, cancellationToken);
        if (item is null)
        {
            return null;
        }

        var amount = item.Price;

        return amount is null
            ? null
            : new PriceQuote(
                item.MarketHashName,
                amount.Value,
                item.Currency,
                item.Source,
                item.RetrievedAt
            );
    }

    public async Task<IReadOnlyList<PricingCatalogItemDto>> GetItemsAsync(
        IReadOnlyCollection<string> marketHashNames,
        string currency,
        CancellationToken cancellationToken)
    {
        if (marketHashNames.Count == 0)
        {
            return [];
        }

        var catalog = await GetCatalogAsync(currency, cancellationToken);
        if (catalog is null)
        {
            return [];
        }

        return marketHashNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => catalog.Items.TryGetValue(name, out var entry) ? entry : null)
            .Where(entry => entry is not null)
            .Select(entry => ToCatalogItemDto(entry!, currency, catalog.FetchedAt))
            .ToList();
    }

    public async Task<PricingCatalogItemDto?> GetItemAsync(
        string marketHashName,
        string currency,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(marketHashName))
        {
            return null;
        }

        var catalog = await GetCatalogAsync(currency, cancellationToken);
        if (catalog is null || !catalog.Items.TryGetValue(marketHashName, out var entry))
        {
            return null;
        }

        var item = ToCatalogItemDto(entry, currency, catalog.FetchedAt);

        await snapshotStore.RecordDailySnapshotAsync(
            item.MarketHashName, item.Currency,
            entry.Last24Hours?.Price, entry.Last24Hours?.Volume ?? 0,
            cancellationToken);

        return item;
    }

    public async Task<PricingHistoryDto?> GetHistoryAsync(
        string marketHashName,
        string currency,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(marketHashName))
        {
            return null;
        }

        var catalog = await GetCatalogAsync(currency, cancellationToken);
        var entry = catalog is not null && catalog.Items.TryGetValue(marketHashName, out var found) ? found : null;
        var periods = entry is null ? null : BuildHistoryPeriods(entry);

        var today = periods?.FirstOrDefault(period => period.Period == "24h");
        if (today is not null)
        {
            await snapshotStore.RecordDailySnapshotAsync(
                marketHashName, currency,
                today.Price, today.Volume,
                cancellationToken);
        }

        if (periods is not null)
        {
            await snapshotStore.SeedFromSkinportPeriodsAsync(marketHashName, currency, periods, cancellationToken);
        }

        var dailyPoints = await snapshotStore.GetDailySnapshotsAsync(marketHashName, currency, cancellationToken);

        if (periods is null && dailyPoints.Count == 0)
        {
            return null;
        }

        return new PricingHistoryDto(marketHashName, currency, periods ?? [], dailyPoints);
    }

    public async Task<int> SnapshotAllAsync(string currency, CancellationToken cancellationToken)
    {
        var catalog = await GetCatalogAsync(currency, cancellationToken);
        if (catalog is null)
        {
            logger.LogWarning("Snapshot-all aborted: Skinport catalog unavailable.");
            return 0;
        }

        var items = catalog.Items.Values
            .Select(entry => new DailySnapshotItemDto(
                entry.MarketHashName,
                entry.Last24Hours?.Price,
                entry.Last24Hours?.Volume ?? 0))
            .ToList();

        var written = await snapshotStore.RecordDailySnapshotsBatchAsync(currency, items, cancellationToken);
        logger.LogInformation(
            "Snapshot-all wrote {Written}/{Total} rows for {Currency} (rest already captured today).",
            written, items.Count, currency);
        return written;
    }

    public async Task<PricingPipelineStatusDto> GetPipelineStatusAsync(string currency, CancellationToken cancellationToken)
    {
        var catalog = await GetCatalogAsync(currency, cancellationToken);
        var lastSnapshotDate = await snapshotStore.GetLastDailySnapshotDateAsync(currency, cancellationToken);

        return new PricingPipelineStatusDto(
            TotalItems: catalog?.Items.Count ?? 0,
            LastDailySnapshotDate: lastSnapshotDate);
    }

    private static PricingCatalogItemDto ToCatalogItemDto(
        SkinportHistoryItemDto entry,
        string currency,
        DateTimeOffset retrievedAt)
    {
        // The 24h window has no price when nothing sold today (common for cheap or
        // low-volume items) - fall back to the most recent window that has one
        var window = new[] { entry.Last24Hours, entry.Last7Days, entry.Last30Days, entry.Last90Days }
            .FirstOrDefault(stats => stats?.Price is not null);

        return new PricingCatalogItemDto(
            entry.MarketHashName,
            string.IsNullOrWhiteSpace(entry.Currency) ? currency : entry.Currency,
            window?.Price,
            entry.ItemPage,
            entry.MarketPage,
            "skinport",
            retrievedAt);
    }

    private static IReadOnlyList<PricingHistoryPeriodDto> BuildHistoryPeriods(SkinportHistoryItemDto item)
    {
        var periods = new List<PricingHistoryPeriodDto>();

        AddHistoryPeriod(periods, "24h", item.Last24Hours);
        AddHistoryPeriod(periods, "7d", item.Last7Days);
        AddHistoryPeriod(periods, "30d", item.Last30Days);
        AddHistoryPeriod(periods, "90d", item.Last90Days);

        return periods;
    }

    private static void AddHistoryPeriod(List<PricingHistoryPeriodDto> periods, string period, SkinportPeriodStatsDto? stats)
    {
        if (stats is null)
        {
            return;
        }

        periods.Add(new PricingHistoryPeriodDto(period, stats.Price, stats.Volume));
    }

    private async Task<CatalogSnapshot?> GetCatalogAsync(string currency, CancellationToken cancellationToken)
    {
        var cacheKey = GetCacheKey(currency);

        if (MemoryCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return cached;
        }

        var gate = Locks.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (MemoryCache.TryGetValue(cacheKey, out cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            {
                return cached;
            }

            var distributedSnapshot = await ReadDistributedCacheAsync(cacheKey, cancellationToken);
            if (distributedSnapshot is not null && distributedSnapshot.ExpiresAt > DateTimeOffset.UtcNow)
            {
                MemoryCache[cacheKey] = distributedSnapshot;
                return distributedSnapshot;
            }

            var fetched = await FetchCatalogOnceAcrossInstancesAsync(currency, cacheKey, cancellationToken);
            return fetched ?? cached ?? distributedSnapshot;
        }
        finally
        {
            gate.Release();
        }
    }

    // Skinport allows only a handful of calls per 5 minutes on this endpoint.
    // When the cache expires, one instance downloads and the others wait for
    // it and then read its result from the distributed cache
    private async Task<CatalogSnapshot?> FetchCatalogOnceAcrossInstancesAsync(
        string currency,
        string cacheKey,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + MaxWaitForOtherInstance;
        while (true)
        {
            await using (var lease = await distributedLock.TryAcquireAsync($"skinport-catalog:{currency}", CatalogFetchLease))
            {
                if (lease is not null)
                {
                    var justFetched = await ReadDistributedCacheAsync(cacheKey, cancellationToken);
                    if (justFetched is not null && justFetched.ExpiresAt > DateTimeOffset.UtcNow)
                    {
                        MemoryCache[cacheKey] = justFetched;
                        return justFetched;
                    }

                    return await FetchCatalogAsync(currency, cacheKey, cancellationToken);
                }
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                // Caller falls back to the stale snapshot, if there is one
                logger.LogWarning("Gave up waiting for another instance to fetch the Skinport catalog.");
                return null;
            }

            await Task.Delay(LockPollInterval, cancellationToken);
        }
    }

    private async Task<CatalogSnapshot?> FetchCatalogAsync(
        string currency,
        string cacheKey,
        CancellationToken cancellationToken)
    {
        var requestUri = $"https://api.skinport.com/v1/sales/history?app_id=730&currency={Uri.EscapeDataString(currency)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Skinport sales history request failed with status code {StatusCode}.",
                (int)response.StatusCode);
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var items = await JsonSerializer.DeserializeAsync<List<SkinportHistoryItemDto>>(stream, JsonOptions, cancellationToken);
        if (items is null)
        {
            return null;
        }

        var fetchedAt = DateTimeOffset.UtcNow;
        var snapshot = new CatalogSnapshot(
            items
                .Where(item => !string.IsNullOrWhiteSpace(item.MarketHashName))
                .GroupBy(item => item.MarketHashName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(item => item.Last90Days?.Volume ?? 0).First(),
                    StringComparer.OrdinalIgnoreCase),
            fetchedAt,
            fetchedAt.Add(CacheDuration));

        MemoryCache[cacheKey] = snapshot;

        try
        {
            await distributedCache.SetAsync(
                cacheKey,
                Compress(snapshot),
                new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = CacheDuration },
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Writing Skinport pricing/history cache failed.");
        }

        return snapshot;
    }

    private async Task<CatalogSnapshot?> ReadDistributedCacheAsync(string cacheKey, CancellationToken cancellationToken)
    {
        try
        {
            var compressed = await distributedCache.GetAsync(cacheKey, cancellationToken);
            return compressed is null ? null : Decompress(compressed);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Reading Skinport pricing/history cache failed.");
            return null;
        }
    }

    // v2: gzip-compressed. Uncompressed, the ~37k-item catalog is ~17 MB -
    // over Upstash's 10 MB request limit, and every cold start (Render free
    // sleeps after 15 min) pulled it once, eating the 10 GB/month bandwidth.
    // Compressed it's ~1.5 MB
    private static string GetCacheKey(string currency)
    {
        return $"pricing:skinport:history:730:{currency}:v2";
    }

    private static byte[] Compress(CatalogSnapshot snapshot)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal))
        {
            JsonSerializer.Serialize(gzip, snapshot, JsonOptions);
        }
        return buffer.ToArray();
    }

    private static CatalogSnapshot? Decompress(byte[] compressed)
    {
        using var gzip = new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress);
        return JsonSerializer.Deserialize<CatalogSnapshot>(gzip, JsonOptions);
    }


    private sealed record CatalogSnapshot(
        IReadOnlyDictionary<string, SkinportHistoryItemDto> Items,
        DateTimeOffset FetchedAt,
        DateTimeOffset ExpiresAt);

    private sealed record SkinportPeriodStatsDto
    {
        [JsonPropertyName("avg")]
        public decimal? Price { get; init; }

        [JsonPropertyName("volume")]
        public int Volume { get; init; }
    }

    private sealed record SkinportHistoryItemDto
    {
        [JsonPropertyName("market_hash_name")]
        public string MarketHashName { get; init; } = string.Empty;

        [JsonPropertyName("currency")]
        public string Currency { get; init; } = string.Empty;

        [JsonPropertyName("item_page")]
        public string? ItemPage { get; init; }

        [JsonPropertyName("market_page")]
        public string? MarketPage { get; init; }

        [JsonPropertyName("last_24_hours")]
        public SkinportPeriodStatsDto? Last24Hours { get; init; }

        [JsonPropertyName("last_7_days")]
        public SkinportPeriodStatsDto? Last7Days { get; init; }

        [JsonPropertyName("last_30_days")]
        public SkinportPeriodStatsDto? Last30Days { get; init; }

        [JsonPropertyName("last_90_days")]
        public SkinportPeriodStatsDto? Last90Days { get; init; }
    }
}
