using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using LootBase.Application.Abstractions.Inventory;
using LootBase.Domain.Games;
using LootBase.Infrastructure.Auth.Steam;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;

namespace LootBase.Infrastructure.Inventory;

public sealed class Cs2SteamInventoryProvider(
    HttpClient httpClient,
    SteamAccessTokenProvider accessTokenProvider,
    IDistributedCache distributedCache,
    ILogger<Cs2SteamInventoryProvider> logger) : IInventoryProvider
{
    // Stable text so callers (PlayerEndpoints) can match on it without a dedicated exception type
    public const string InventoryPrivateMessage =
        "Steam inventory is not public. Set your Steam inventory privacy to Public and try again.";
    public const string RateLimitMessage = "Steam rate limit reached. Wait a bit and try again.";
    public const string InventoryRequestFailedMessage = "Steam inventory request failed.";

    private const int ContextId = 2;
    // steamcommunity.com answers anything above 2000 with a 400
    private const int PageSize = 2000;
    private const string IconBaseUrl = "https://community.cloudflare.steamstatic.com/economy/image/";

    // steamcommunity.com/inventory only allows a handful of anonymous requests
    // per minute per IP - and on a cloud host that IP is shared with other
    // tenants. Calling again while blocked only extends the block, so we
    // remember it and fail fast until it should have expired. Kept in the
    // distributed cache: every API instance shares the same outbound IP
    private static readonly TimeSpan DefaultCommunityCooldown = TimeSpan.FromMinutes(2);
    // A bogus Retry-After (or a proxy's) must not lock everybody out for a day
    private static readonly TimeSpan MaxCommunityCooldown = TimeSpan.FromMinutes(15);
    // A real inventory is a handful of pages; this only stops runaway cursors
    private const int MaxPages = 50;
    private static readonly TimeSpan DelayBetweenCommunityPages = TimeSpan.FromSeconds(2);
    private const string CommunityCooldownKey = "steam:community-cooldown-until";

    public int AppId => SteamGames.CounterStrike2;

    public async Task<IReadOnlyCollection<InventoryAsset>> GetInventoryAsync(
        string steamId64,
        CancellationToken cancellationToken)
    {
        // The official Web API lives on api.steampowered.com with its own, far
        // more generous limit - steamcommunity.com is only the fallback
        var webApiInventory = await TryGetInventoryFromWebApiAsync(steamId64, cancellationToken);
        // An empty result might just be a private inventory - let
        // steamcommunity.com decide, unless it is blocked right now: asking
        // anyway would turn a clear answer into a rate-limit error
        if (webApiInventory is { Count: > 0 } ||
            (webApiInventory is not null && await GetCommunityCooldownAsync(cancellationToken) > TimeSpan.Zero))
        {
            return webApiInventory;
        }

        var pages = await FetchAllPagesAsync(
            (startAssetId, ct) => GetCommunityPageAsync(steamId64, startAssetId, ct),
            DelayBetweenCommunityPages,
            cancellationToken);

        return ToInventoryAssets(pages);
    }

    // Null means "couldn't tell" (no token configured, Steam error) - the
    // caller then asks steamcommunity.com instead, which also gives an
    // unambiguous private-inventory signal. A 429 is not swallowed: the
    // fallback would only add another request to a Steam that is already busy
    private async Task<IReadOnlyCollection<InventoryAsset>?> TryGetInventoryFromWebApiAsync(
        string steamId64,
        CancellationToken cancellationToken)
    {
        try
        {
            var accessToken = await accessTokenProvider.GetAccessTokenAsync(cancellationToken);
            if (accessToken is null)
            {
                return null;
            }

            var pages = await FetchAllPagesAsync(
                (startAssetId, ct) => GetWebApiPageAsync(steamId64, accessToken, startAssetId, ct),
                TimeSpan.Zero,
                cancellationToken);

            return ToInventoryAssets(pages);
        }
        catch (SteamRateLimitedException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            // No stack trace: a private inventory (403) lands here on every refresh
            logger.LogWarning("Steam Web API inventory request failed ({Reason}); falling back to steamcommunity.com.", ex.Message);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Steam Web API inventory request failed; falling back to steamcommunity.com.");
            return null;
        }
    }

    private async Task<SteamInventoryPage> GetWebApiPageAsync(
        string steamId64,
        string accessToken,
        string? startAssetId,
        CancellationToken cancellationToken)
    {
        // The token has to go in the query: this method only accepts GET (POST
        // gets a 405). It is a full steamLoginSecure session token, so the URL
        // must never be logged in full. .NET redacts query strings in
        // HttpClient logs and traces by default - don't set
        // System.Net.Http.DisableUriRedaction, and redact url.full when adding
        // OpenTelemetry/APM
        var query =
            $"access_token={Uri.EscapeDataString(accessToken)}&steamid={Uri.EscapeDataString(steamId64)}" +
            $"&appid={SteamGames.CounterStrike2}&contextid={ContextId}&get_descriptions=true&language=english&count={PageSize}";
        if (!string.IsNullOrWhiteSpace(startAssetId))
        {
            query += $"&start_assetid={Uri.EscapeDataString(startAssetId)}";
        }

        using var response = await httpClient.GetAsync(
            $"https://api.steampowered.com/IEconService/GetInventoryItemsWithDescriptions/v1/?{query}",
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new SteamRateLimitedException(ParseRetryAfter(response.Headers.RetryAfter));
        }

        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        if (!document.RootElement.TryGetProperty("response", out var body) ||
            body.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("Steam Web API inventory response is missing 'response'.");
        }

        return ReadPage(body);
    }

    private async Task<SteamInventoryPage> GetCommunityPageAsync(
        string steamId64,
        string? startAssetId,
        CancellationToken cancellationToken)
    {
        var remaining = await GetCommunityCooldownAsync(cancellationToken);
        if (remaining > TimeSpan.Zero)
        {
            throw new SteamRateLimitedException(remaining);
        }

        var query = $"l=english&count={PageSize}";
        if (!string.IsNullOrWhiteSpace(startAssetId))
        {
            query += $"&start_assetid={Uri.EscapeDataString(startAssetId)}";
        }

        using var response = await httpClient.GetAsync(
            $"https://steamcommunity.com/inventory/{Uri.EscapeDataString(steamId64)}/{SteamGames.CounterStrike2}/{ContextId}?{query}",
            cancellationToken);

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            throw new InvalidOperationException(InventoryPrivateMessage);
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var cooldown = await StartCommunityCooldownAsync(response.Headers.RetryAfter, cancellationToken);
            logger.LogWarning("steamcommunity.com inventory request was rate limited (429); pausing it for {Cooldown}.", cooldown);
            throw new SteamRateLimitedException(cooldown);
        }

        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;

        if (root.TryGetProperty("success", out var successElement) &&
            successElement.ValueKind == JsonValueKind.Number &&
            successElement.GetInt32() == 0)
        {
            var error = root.TryGetProperty("Error", out var errorElement)
                ? errorElement.GetString()
                : null;

            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(error) ? InventoryRequestFailedMessage : $"{InventoryRequestFailedMessage} {error}");
        }

        return ReadPage(root);
    }

    private static async Task<IReadOnlyList<SteamInventoryPage>> FetchAllPagesAsync(
        Func<string?, CancellationToken, Task<SteamInventoryPage>> getPage,
        TimeSpan delayBetweenPages,
        CancellationToken cancellationToken)
    {
        var pages = new List<SteamInventoryPage>();
        string? startAssetId = null;
        var seenCursors = new HashSet<string>();

        do
        {
            if (pages.Count > 0 && delayBetweenPages > TimeSpan.Zero)
            {
                await Task.Delay(delayBetweenPages, cancellationToken);
            }

            var page = await getPage(startAssetId, cancellationToken);
            pages.Add(page);

            var nextStartAssetId = page.MoreItems ? page.LastAssetId : null;
            // A cursor we already used (A->A or A->B->A) would otherwise loop, and hammer Steam, forever
            if (nextStartAssetId is not null && (!seenCursors.Add(nextStartAssetId) || pages.Count >= MaxPages))
            {
                throw new InvalidOperationException($"{InventoryRequestFailedMessage} Pagination did not advance.");
            }

            startAssetId = nextStartAssetId;
        }
        while (!string.IsNullOrWhiteSpace(startAssetId));

        return pages;
    }

    private static IReadOnlyCollection<InventoryAsset> ToInventoryAssets(IReadOnlyList<SteamInventoryPage> pages)
    {
        var descriptionsByKey = new Dictionary<string, SteamDescription>();
        foreach (var description in pages.SelectMany(page => page.Descriptions))
        {
            descriptionsByKey[CreateDescriptionKey(description.ClassId, description.InstanceId)] = description;
        }

        return pages
            .SelectMany(page => page.Assets)
            .Select(asset =>
            {
                descriptionsByKey.TryGetValue(
                    CreateDescriptionKey(asset.ClassId, asset.InstanceId),
                    out var description);

                var marketHashName = description?.MarketHashName ??
                    description?.Name ??
                    $"{asset.ClassId}_{asset.InstanceId}";
                var displayName = description?.Name ?? marketHashName;

                return new InventoryAsset(
                    asset.AssetId,
                    asset.ClassId,
                    asset.InstanceId,
                    marketHashName,
                    displayName,
                    BuildIconUrl(description?.IconUrl),
                    GetTag(description, "Type"),
                    GetTag(description, "Exterior"),
                    GetTag(description, "Rarity"),
                    int.TryParse(asset.Amount, out var amount) ? Math.Max(1, amount) : 1);
            })
            .ToList();
    }

    private async Task<TimeSpan> GetCommunityCooldownAsync(CancellationToken cancellationToken)
    {
        var stored = await distributedCache.GetStringAsync(CommunityCooldownKey, cancellationToken);
        if (!long.TryParse(stored, out var untilUnixMs))
        {
            return TimeSpan.Zero;
        }

        var remaining = DateTimeOffset.FromUnixTimeMilliseconds(untilUnixMs) - DateTimeOffset.UtcNow;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    // Retry-After is either a delta or an HTTP date
    private static TimeSpan ParseRetryAfter(RetryConditionHeaderValue? retryAfter)
    {
        var wait = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow);
        return wait is { } value && value > TimeSpan.Zero
            ? TimeSpan.FromTicks(Math.Min(value.Ticks, MaxCommunityCooldown.Ticks))
            : DefaultCommunityCooldown;
    }

    private async Task<TimeSpan> StartCommunityCooldownAsync(
        RetryConditionHeaderValue? retryAfter,
        CancellationToken cancellationToken)
    {
        var cooldown = ParseRetryAfter(retryAfter);
        var until = DateTimeOffset.UtcNow.Add(cooldown);

        await distributedCache.SetStringAsync(
            CommunityCooldownKey,
            until.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            new DistributedCacheEntryOptions { AbsoluteExpiration = until },
            cancellationToken);

        return cooldown;
    }

    // Shared by both endpoints - the Web API wraps the same shape in a "response" object
    private static SteamInventoryPage ReadPage(JsonElement root)
    {
        return new SteamInventoryPage(
            ReadAssets(root),
            ReadDescriptions(root),
            ReadMoreItems(root),
            ReadOptionalString(root, "last_assetid"));
    }

    // steamcommunity.com sends 1, the Web API sends true
    private static bool ReadMoreItems(JsonElement root)
    {
        if (!root.TryGetProperty("more_items", out var moreItems))
        {
            return false;
        }

        return moreItems.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => moreItems.GetInt32() != 0,
            _ => false
        };
    }

    private static IReadOnlyList<SteamAsset> ReadAssets(JsonElement root)
    {
        if (!root.TryGetProperty("assets", out var assetsElement) ||
            assetsElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return assetsElement
            .EnumerateArray()
            .Select(asset => new SteamAsset(
                ReadRequiredString(asset, "assetid"),
                ReadRequiredString(asset, "classid"),
                ReadOptionalString(asset, "instanceid") ?? "0",
                ReadOptionalString(asset, "amount") ?? "1"))
            .ToList();
    }

    private static IReadOnlyList<SteamDescription> ReadDescriptions(JsonElement root)
    {
        if (!root.TryGetProperty("descriptions", out var descriptionsElement) ||
            descriptionsElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return descriptionsElement
            .EnumerateArray()
            .Select(description => new SteamDescription(
                ReadRequiredString(description, "classid"),
                ReadOptionalString(description, "instanceid") ?? "0",
                ReadOptionalString(description, "market_hash_name"),
                ReadOptionalString(description, "name"),
                ReadOptionalString(description, "icon_url"),
                ReadTags(description)))
            .ToList();
    }

    private static IReadOnlyDictionary<string, string> ReadTags(JsonElement description)
    {
        if (!description.TryGetProperty("tags", out var tagsElement) ||
            tagsElement.ValueKind != JsonValueKind.Array)
        {
            return new Dictionary<string, string>();
        }

        return tagsElement
            .EnumerateArray()
            .Select(tag => new
            {
                Category = ReadOptionalString(tag, "category") ??
                    ReadOptionalString(tag, "localized_category_name"),
                Name = ReadOptionalString(tag, "localized_tag_name") ??
                    ReadOptionalString(tag, "name") ??
                    ReadOptionalString(tag, "internal_name")
            })
            .Where(tag => !string.IsNullOrWhiteSpace(tag.Category) && !string.IsNullOrWhiteSpace(tag.Name))
            .GroupBy(tag => tag.Category!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.First().Name!,
                StringComparer.OrdinalIgnoreCase);
    }

    private static string? GetTag(SteamDescription? description, string category)
    {
        return description?.Tags.TryGetValue(category, out var value) == true ? value : null;
    }

    private static string? BuildIconUrl(string? iconUrl)
    {
        return string.IsNullOrWhiteSpace(iconUrl) ? null : $"{IconBaseUrl}{iconUrl}";
    }

    private static string CreateDescriptionKey(string classId, string instanceId)
    {
        return $"{classId}:{instanceId}";
    }

    private static string ReadRequiredString(JsonElement element, string propertyName)
    {
        return ReadOptionalString(element, propertyName) ??
            throw new InvalidOperationException($"Steam inventory response is missing '{propertyName}'.");
    }

    private static string? ReadOptionalString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        return property.ValueKind switch
        {
            JsonValueKind.String => property.GetString(),
            JsonValueKind.Number => property.GetRawText(),
            _ => null
        };
    }

    private sealed record SteamInventoryPage(
        IReadOnlyList<SteamAsset> Assets,
        IReadOnlyList<SteamDescription> Descriptions,
        bool MoreItems,
        string? LastAssetId);

    private sealed record SteamAsset(
        string AssetId,
        string ClassId,
        string InstanceId,
        string Amount);

    private sealed record SteamDescription(
        string ClassId,
        string InstanceId,
        string? MarketHashName,
        string? Name,
        string? IconUrl,
        IReadOnlyDictionary<string, string> Tags);
}
