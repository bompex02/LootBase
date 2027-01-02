using LootBase.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LootBase.PricePrediction;

/// <summary>Loads daily Skinport snapshots and turns them into labeled, time-ordered training samples.</summary>
[Flags]
public enum NoiseFilter
{
    None = 0,
    SmallMove = 1,
    CheapOrIlliquid = 2,
    All = SmallMove | CheapOrIlliquid
}

public sealed class PriceTrendDataset
{
    // Training-only noise filter (the test window stays unfiltered, so numbers
    // remain comparable with earlier runs). ponytail: thresholds are a first
    // guess - tune them against the weekly label/price/quantity distribution
    public const float MinAbsMove = 0.02f;
    public const decimal MinPrice = 0.10m;
    // 76% of all Skinport snapshots have Quantity < 3, so anything above 1
    // would throw away most of the data
    public const int MinQuantity = 1;

    // Noise = samples whose label is mostly cent-level jitter: an (almost)
    // unchanged price counts as "down" otherwise, and cheap/illiquid items
    // move by a single price tick
    private readonly IReadOnlyList<(DateOnly Date, TrainingSample Sample, NoiseFilter Noise)> dated;

    private readonly int horizonDays;

    private PriceTrendDataset(IReadOnlyList<(DateOnly Date, TrainingSample Sample, NoiseFilter Noise)> dated, int horizonDays)
    {
        this.dated = dated;
        this.horizonDays = horizonDays;
    }

    // Most recent labels that were fully known at `cutoff` (label = price
    // horizonDays later), unfiltered: what the market looked like just before
    // the model would have gone live. Used for the prior-shift correction
    private IReadOnlyList<TrainingSample> RecentWindow(DateOnly cutoff, int windowDays)
    {
        var end = cutoff.AddDays(-horizonDays);
        return dated.Where(d => d.Date > end.AddDays(-windowDays) && d.Date <= end).Select(d => d.Sample).ToList();
    }

    public IReadOnlyList<TrainingSample> All => dated.Select(d => d.Sample).ToList();

    private static NoiseFilter NoiseOf(decimal price, int quantity, float futureReturn) =>
        (price < MinPrice || quantity < MinQuantity ? NoiseFilter.CheapOrIlliquid : NoiseFilter.None) |
        (Math.Abs(futureReturn) < MinAbsMove ? NoiseFilter.SmallMove : NoiseFilter.None);

    private static float Return(decimal today, decimal lag) => lag == 0 ? 0f : (float)((today - lag) / lag);

    // Coefficient of variation (stddev / mean) over the given prices - scale-free,
    // same reasoning as Return: a 2€ and a 2000€ item shouldn't be compared on raw stddev
    private static float Volatility(IReadOnlyList<decimal> prices)
    {
        var mean = prices.Average();
        if (mean == 0)
        {
            return 0f;
        }

        var variance = prices.Sum(p => (p - mean) * (p - mean)) / prices.Count;
        return (float)((decimal)Math.Sqrt((double)variance) / mean);
    }

    private readonly record struct Row(string Item, DateOnly Date, decimal Price, int Quantity);

    // Market-wide state on one date. Returns are winsorized to +-50% so a few
    // cheap items with price jumps can't dominate the average
    private readonly record struct Market(float Return1, float Return3, float Return7, float Breadth7);

    private static readonly int[] MarketLags = [1, 3, 7];

    // Snapshots can exist in several currencies (unique per name + currency + date);
    // training and serving only ever look at this one
    private const string Currency = "EUR";

    // Last write wins instead of throwing: one odd duplicate row must not take
    // down a whole training run or prediction batch
    private static Dictionary<DateOnly, decimal> ByDate(IEnumerable<Row> rows)
    {
        var result = new Dictionary<DateOnly, decimal>();
        foreach (var row in rows)
        {
            result[row.Date] = row.Price;
        }

        return result;
    }

    // Market state per date, shared by all live predictions: it is the same for
    // every item, so compute it once per date and reuse it for an hour
    // ponytail: in-process cache - per instance when scaled out, which is fine
    private static readonly SemaphoreSlim MarketLock = new(1, 1);
    private static readonly Dictionary<DateOnly, (Market Market, DateTime ExpiresAt)> MarketCache = [];
    private static readonly TimeSpan MarketCacheTtl = TimeSpan.FromHours(1);

    private static async Task<Dictionary<DateOnly, Market>> GetMarketAsync(LootBaseDbContext db, IReadOnlySet<DateOnly> dates, CancellationToken cancellationToken)
    {
        await MarketLock.WaitAsync(cancellationToken);
        try
        {
            var now = DateTime.UtcNow;
            var missing = dates.Where(d => !MarketCache.TryGetValue(d, out var cached) || cached.ExpiresAt < now).ToHashSet();
            if (missing.Count > 0)
            {
                var needed = missing.SelectMany(d => MarketLags.Prepend(0).Select(days => d.AddDays(-days))).Distinct().ToList();
                var rows = (await db.ItemPriceSnapshots
                    .AsNoTracking()
                    .Where(s => s.Source == "skinport" && s.Currency == Currency && s.Price != null && needed.Contains(s.CapturedDate))
                    .Select(s => new { s.MarketHashName, s.CapturedDate, Price = s.Price!.Value, s.Quantity })
                    .ToListAsync(cancellationToken))
                    .Select(s => new Row(s.MarketHashName, s.CapturedDate, s.Price, s.Quantity))
                    .ToList();

                foreach (var (date, market) in BuildMarket(rows, missing))
                {
                    MarketCache[date] = (market, now + MarketCacheTtl);
                }
            }

            return dates.ToDictionary(d => d, d => MarketCache.TryGetValue(d, out var cached) ? cached.Market : default);
        }
        finally
        {
            MarketLock.Release();
        }
    }

    /// <summary>
    /// Average trailing return over 1/3/7 calendar days and the share of items above
    /// their price 7 days ago, per date. Exact-date lookups only. One definition for
    /// training and serving - that is the whole point of this method.
    /// </summary>
    private static Dictionary<DateOnly, Market> BuildMarket(IReadOnlyList<Row> rows, IReadOnlySet<DateOnly>? onlyDates = null)
    {
        var priceAt = new Dictionary<(string, DateOnly), decimal>(rows.Count);
        foreach (var row in rows)
        {
            priceAt[(row.Item, row.Date)] = row.Price;
        }

        var sums = new Dictionary<DateOnly, (double[] Sum, int[] Count, int Up)>();
        foreach (var row in rows)
        {
            if (onlyDates is not null && !onlyDates.Contains(row.Date))
            {
                continue;
            }

            if (!sums.TryGetValue(row.Date, out var acc))
            {
                sums[row.Date] = acc = (new double[MarketLags.Length], new int[MarketLags.Length], 0);
            }

            for (var l = 0; l < MarketLags.Length; l++)
            {
                if (priceAt.TryGetValue((row.Item, row.Date.AddDays(-MarketLags[l])), out var old) && old > 0)
                {
                    acc.Sum[l] += Math.Clamp(Return(row.Price, old), -0.5f, 0.5f);
                    acc.Count[l]++;
                    if (MarketLags[l] == 7 && row.Price > old)
                    {
                        acc.Up++;
                    }
                }
            }

            sums[row.Date] = acc;
        }

        return sums.ToDictionary(
            x => x.Key,
            x => new Market(
                x.Value.Count[0] == 0 ? 0f : (float)(x.Value.Sum[0] / x.Value.Count[0]),
                x.Value.Count[1] == 0 ? 0f : (float)(x.Value.Sum[1] / x.Value.Count[1]),
                x.Value.Count[2] == 0 ? 0f : (float)(x.Value.Sum[2] / x.Value.Count[2]),
                x.Value.Count[2] == 0 ? 0f : x.Value.Up / (float)x.Value.Count[2]));
    }

    // Shared by training, serving and SelfCheck. lag1..lag3 are the item's previous
    // snapshots (by row, as before); the longer lags and the market use calendar dates
    private static TrainingSample Features(
        Row today, Row lag1, Row lag2, Row lag3,
        IReadOnlyDictionary<DateOnly, decimal> itemPriceByDate, Market market, bool goesUp)
    {
        float Lag(int days) =>
            itemPriceByDate.TryGetValue(today.Date.AddDays(-days), out var old) ? Return(today.Price, old) : 0f;

        var return7 = Lag(7);
        return new TrainingSample
        {
            Price = (float)today.Price,
            Return1 = Return(today.Price, lag1.Price),
            Return3 = Return(today.Price, lag3.Price),
            Quantity = today.Quantity,
            Volatility = Volatility([lag3.Price, lag2.Price, lag1.Price, today.Price]),
            QuantityTrend = Return(today.Quantity, lag3.Quantity),
            Return7 = return7,
            Return14 = Lag(14),
            Return30 = Lag(30),
            Market1 = market.Return1,
            Market3 = market.Return3,
            Market7 = market.Return7,
            Breadth7 = market.Breadth7,
            RelReturn7 = return7 - market.Return7,
            Weekday = (float)today.Date.DayOfWeek,
            GoesUp = goesUp
        };
    }

    /// <summary>Builds today's feature row for a single item, for a live prediction. Null if there isn't enough history yet.</summary>
    public static async Task<TrainingSample?> GetLatestFeaturesAsync(LootBaseDbContext db, string marketHashName, CancellationToken cancellationToken = default)
    {
        var features = await GetLatestFeaturesAsync(db, [marketHashName], cancellationToken);
        return features.GetValueOrDefault(marketHashName);
    }

    /// <summary>Same as the single-item overload, in one query. Items without enough history are left out.</summary>
    public static async Task<Dictionary<string, TrainingSample>> GetLatestFeaturesAsync(LootBaseDbContext db, IReadOnlyCollection<string> marketHashNames, CancellationToken cancellationToken = default)
    {
        var latest = await db.ItemPriceSnapshots
            .AsNoTracking()
            .Where(s => marketHashNames.Contains(s.MarketHashName) && s.Source == "skinport" && s.Currency == Currency && s.Price != null)
            .GroupBy(s => s.MarketHashName)
            .Select(group => new
            {
                MarketHashName = group.Key,
                LastFour = group
                    .OrderByDescending(s => s.CapturedDate)
                    .Take(4)
                    .Select(s => new { s.CapturedDate, Price = s.Price!.Value, s.Quantity })
                    .ToList()
            })
            .ToListAsync(cancellationToken);

        // Same "need 3 days of lag history" requirement as training
        var ready = latest.Where(item => item.LastFour.Count == 4).ToList();
        if (ready.Count == 0)
        {
            return [];
        }

        // Long lags only for the requested items; the market state (all items) comes
        // from the shared per-date cache
        var todays = ready.Select(item => item.LastFour[0].CapturedDate).ToHashSet();
        var lagDates = todays
            .SelectMany(d => new[] { 0, 7, 14, 30 }.Select(days => d.AddDays(-days)))
            .Distinct()
            .ToList();

        var history = (await db.ItemPriceSnapshots
            .AsNoTracking()
            .Where(s => marketHashNames.Contains(s.MarketHashName) && s.Source == "skinport" && s.Currency == Currency &&
                s.Price != null && lagDates.Contains(s.CapturedDate))
            .Select(s => new { s.MarketHashName, s.CapturedDate, Price = s.Price!.Value, s.Quantity })
            .ToListAsync(cancellationToken))
            .Select(s => new Row(s.MarketHashName, s.CapturedDate, s.Price, s.Quantity))
            .ToList();

        var market = await GetMarketAsync(db, todays, cancellationToken);
        var priceByItem = history
            .GroupBy(row => row.Item)
            .ToDictionary(g => g.Key, g => ByDate(g));

        return ready.ToDictionary(item => item.MarketHashName, item =>
        {
            var rows = item.LastFour.Select(x => new Row(item.MarketHashName, x.CapturedDate, x.Price, x.Quantity)).ToList();
            return Features(
                rows[0], rows[1], rows[2], rows[3],
                priceByItem.GetValueOrDefault(item.MarketHashName) ?? [],
                market.GetValueOrDefault(rows[0].Date),
                goesUp: false);
        });
    }

    // Labeled samples for every item/day that has 3 snapshots of history and a
    // price horizonDays later. Shared by LoadAsync and SelfCheck
    private static List<(DateOnly Date, TrainingSample Sample, NoiseFilter Noise)> BuildSamples(IReadOnlyList<Row> rows, int horizonDays)
    {
        var market = BuildMarket(rows);
        var dated = new List<(DateOnly Date, TrainingSample Sample, NoiseFilter Noise)>();

        foreach (var itemRows in rows.GroupBy(row => row.Item))
        {
            var series = itemRows.OrderBy(row => row.Date).ToList();
            var priceByDate = ByDate(series);

            // Start at 3 so the lag features always exist
            for (var i = 3; i < series.Count; i++)
            {
                var today = series[i];

                // Only usable as training data if we can see horizonDays into the future
                if (!priceByDate.TryGetValue(today.Date.AddDays(horizonDays), out var futurePrice))
                {
                    continue;
                }

                dated.Add((
                    today.Date,
                    Features(today, series[i - 1], series[i - 2], series[i - 3], priceByDate, market.GetValueOrDefault(today.Date), futurePrice > today.Price),
                    NoiseOf(today.Price, today.Quantity, Return(futurePrice, today.Price))));
            }
        }

        return dated;
    }

    public static async Task<PriceTrendDataset> LoadAsync(LootBaseDbContext db, int horizonDays, CancellationToken cancellationToken = default)
    {
        // Project in the query instead of materializing full entities
        var rows = (await db.ItemPriceSnapshots
            .AsNoTracking()
            .Where(snapshot => snapshot.Source == "skinport" && snapshot.Currency == Currency && snapshot.Price != null)
            .Select(snapshot => new
            {
                snapshot.MarketHashName,
                snapshot.CapturedDate,
                Price = snapshot.Price!.Value,
                snapshot.Quantity
            })
            .ToListAsync(cancellationToken))
            .Select(r => new Row(r.MarketHashName, r.CapturedDate, r.Price, r.Quantity))
            .ToList();

        Console.WriteLine($"Loaded {rows.Count:N0} daily snapshots.");

        var dated = BuildSamples(rows, horizonDays);

        Console.WriteLine($"Built {dated.Count:N0} training samples.");
        return new PriceTrendDataset(dated, horizonDays);
    }

    /// <summary>
    /// Splits by date, not randomly: a random split would leak future prices of the
    /// same item into training and make the model look far better than it is.
    /// </summary>
    public (IReadOnlyList<TrainingSample> Train, IReadOnlyList<TrainingSample> Test, IReadOnlyList<TrainingSample> Recent) SplitByDate(int testWindowDays, NoiseFilter dropFromTraining = NoiseFilter.None)
    {
        var cutoff = dated.Max(d => d.Date).AddDays(-testWindowDays);
        var train = dated.Where(d => d.Date <= cutoff && (d.Noise & dropFromTraining) == 0).Select(d => d.Sample).ToList();
        var test = dated.Where(d => d.Date > cutoff).Select(d => d.Sample).ToList();

        Console.WriteLine($"Train: {train.Count:N0} (until {cutoff}), Test: {test.Count:N0}");
        return (train, test, RecentWindow(cutoff, testWindowDays));
    }

    /// <summary>
    /// Rolling-origin time-series cross-validation: fold k tests on the k-th most
    /// recent testWindowDays-day window, trained only on everything before it.
    /// Never shuffles - a random/k-fold split would leak future prices into
    /// training and make every fold's score look better than it really is.
    /// </summary>
    public IEnumerable<(IReadOnlyList<TrainingSample> Train, IReadOnlyList<TrainingSample> Test, IReadOnlyList<TrainingSample> Recent)> RollingSplits(int testWindowDays, int folds, NoiseFilter dropFromTraining = NoiseFilter.None)
    {
        var lastDate = dated.Max(d => d.Date);

        for (var fold = 0; fold < folds; fold++)
        {
            var testEnd = lastDate.AddDays(-testWindowDays * fold);
            var testStart = testEnd.AddDays(-testWindowDays);

            var train = dated.Where(d => d.Date <= testStart && (d.Noise & dropFromTraining) == 0).Select(d => d.Sample).ToList();
            var test = dated.Where(d => d.Date > testStart && d.Date <= testEnd).Select(d => d.Sample).ToList();

            if (train.Count == 0 || test.Count == 0)
            {
                yield break;
            }

            yield return (train, test, RecentWindow(testStart, testWindowDays));
        }
    }

    // ponytail: no DB, no test project in this solution yet - plain asserts on
    // synthetic data are the cheapest thing that catches a broken lag/label/market
    // calculation. Promote to a real test project once one exists.
    public static void SelfCheck()
    {
        Row R(string item, int day, decimal price) => new(item, new DateOnly(2026, 1, day), price, 5);
        var rows = new[]
        {
            R("A", 1, 10m), R("A", 2, 11m), R("A", 3, 12m), R("A", 4, 13m), R("A", 11, 20m), // +7 days from day 4 -> went up
            R("B", 1, 100m), R("B", 2, 100m), R("B", 3, 100m), R("B", 4, 100m), R("B", 11, 100m) // flat
        };

        var dated = BuildSamples(rows, 7);
        if (dated.Count != 2)
        {
            throw new InvalidOperationException($"SelfCheck failed: expected 2 samples, got {dated.Count}.");
        }

        // day 4: price 13, lag1 12 -> +8.33%, lag3 10 -> +30%
        // volatility over [10,11,12,13]: mean 11.5, stddev ~1.118 -> ~0.0972
        // quantity stays 5 the whole series -> QuantityTrend 0
        // market = average of A and B: B is flat, so half of A's return
        var sample = dated.Single(d => d.Sample.Price == 13f).Sample;
        if (Math.Abs(sample.Return1 - 1f / 12f) > 0.001f ||
            Math.Abs(sample.Return3 - 0.3f) > 0.001f ||
            Math.Abs(sample.Volatility - 0.0972f) > 0.001f ||
            sample.QuantityTrend != 0f ||
            Math.Abs(sample.Market1 - 1f / 24f) > 0.001f ||
            Math.Abs(sample.Market3 - 0.15f) > 0.001f ||
            sample.Return7 != 0f || sample.Market7 != 0f || sample.Breadth7 != 0f || // no snapshot 7 days before day 4
            sample.Weekday != (float)DayOfWeek.Sunday ||
            !sample.GoesUp)
        {
            throw new InvalidOperationException("SelfCheck failed: feature/label values don't match the synthetic series.");
        }

        // day 11 vs day 4: A +53.8% (winsorized to +50%), B flat -> mean +25%, 1 of 2 items up
        var day11 = BuildMarket(rows)[new DateOnly(2026, 1, 11)];
        if (Math.Abs(day11.Return7 - 0.25f) > 0.001f || Math.Abs(day11.Breadth7 - 0.5f) > 0.001f)
        {
            throw new InvalidOperationException("SelfCheck failed: market state.");
        }

        // dead zone + price/quantity floor
        if (NoiseOf(13m, 5, 0.54f) != NoiseFilter.None ||
            NoiseOf(13m, 5, 0f) != NoiseFilter.SmallMove ||
            NoiseOf(0.05m, 5, 0.5f) != NoiseFilter.CheapOrIlliquid ||
            NoiseOf(13m, 0, 0.5f) != NoiseFilter.CheapOrIlliquid ||
            NoiseOf(0.05m, 5, 0f) != NoiseFilter.All)
        {
            throw new InvalidOperationException("SelfCheck failed: noise filter thresholds.");
        }
    }
}
