using System.Security.Cryptography;
using System.Text.Json;
using LootBase.Infrastructure.Coordination;
using LootBase.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LootBase.Infrastructure.Auth.Steam;

// Mints steamLoginSecure cookies from a long-lived Steam refresh token, and
// asks Steam to rotate that refresh token on every call, persisting whatever
// comes back to the DB (encrypted at rest via Data Protection). So nobody has
// to hand-copy a Steam cookie again - unless the session gets revoked
// entirely (password change, etc)
//
// DB access runs in its own scope/DbContext: callers (e.g. the inventory
// refresh) share the request's scoped LootBaseDbContext, and a failed token
// save must not leave tracked entities behind for their SaveChangesAsync
//
// With several API instances, every refresh rotates the refresh token - two
// instances refreshing at once would invalidate each other's token. So the
// minted session is shared through the distributed cache, and only the
// holder of a distributed lock may refresh
public sealed class SteamAccessTokenProvider(
    HttpClient httpClient,
    IServiceScopeFactory scopeFactory,
    IOptions<SteamOptions> options,
    IDataProtectionProvider dataProtectionProvider,
    IDistributedCache distributedCache,
    IDistributedLock distributedLock,
    ILogger<SteamAccessTokenProvider> logger)
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);
    private const string SharedSessionKey = "steam:market-session";
    private const string RefreshLockName = "steam-token-refresh";
    // Covers a slow Steam call; released right after the refresh anyway
    private static readonly TimeSpan RefreshLease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaxWaitForOtherInstance = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LockPollInterval = TimeSpan.FromMilliseconds(500);
    // Keeps concurrent requests of this instance from all polling Redis
    private static readonly SemaphoreSlim RefreshLock = new(1, 1);
    // One immutable snapshot, swapped in a single write, so readers never see
    // a cookie and token (or expiry) from different refreshes
    private static volatile CachedSession? cachedSession;

    private readonly SteamOptions options = options.Value;
    private readonly IDataProtector refreshTokenProtector = dataProtectionProvider.CreateProtector("SteamMarketRefreshToken");
    private readonly IDataProtector sharedSessionProtector = dataProtectionProvider.CreateProtector("SteamMarketSession");

    public async Task<string?> GetMarketCookieAsync(CancellationToken cancellationToken)
    {
        return (await GetSessionAsync(cancellationToken))?.Cookie;
    }

    // The same token also authenticates Steam Web API calls (access_token=...)
    public async Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        return (await GetSessionAsync(cancellationToken))?.AccessToken;
    }

    private async Task<CachedSession?> GetSessionAsync(CancellationToken cancellationToken)
    {
        if (cachedSession is { } session && DateTimeOffset.UtcNow < session.ExpiresAt)
        {
            return session;
        }

        await RefreshLock.WaitAsync(cancellationToken);
        try
        {
            if (cachedSession is { } fresh && DateTimeOffset.UtcNow < fresh.ExpiresAt)
            {
                return fresh;
            }

            var deadline = DateTimeOffset.UtcNow + MaxWaitForOtherInstance;
            while (true)
            {
                if (await ReadSharedSessionAsync(cancellationToken) is { } shared)
                {
                    cachedSession = shared;
                    return shared;
                }

                await using (var lease = await distributedLock.TryAcquireAsync(RefreshLockName, RefreshLease))
                {
                    if (lease is not null)
                    {
                        // Another instance may have finished between the read above and taking the lock
                        if (await ReadSharedSessionAsync(cancellationToken) is { } justRefreshed)
                        {
                            cachedSession = justRefreshed;
                            return justRefreshed;
                        }

                        var refreshToken = await GetCurrentRefreshTokenAsync(cancellationToken);
                        if (string.IsNullOrWhiteSpace(refreshToken))
                        {
                            return null;
                        }

                        return await RefreshAsync(refreshToken, cancellationToken);
                    }
                }

                if (DateTimeOffset.UtcNow >= deadline)
                {
                    logger.LogWarning("Gave up waiting for another instance to refresh the Steam market access token.");
                    return null;
                }

                await Task.Delay(LockPollInterval, cancellationToken);
            }
        }
        finally
        {
            RefreshLock.Release();
        }
    }

    private async Task<CachedSession?> ReadSharedSessionAsync(CancellationToken cancellationToken)
    {
        try
        {
            var protectedJson = await distributedCache.GetStringAsync(SharedSessionKey, cancellationToken);
            if (string.IsNullOrWhiteSpace(protectedJson))
            {
                return null;
            }

            var session = JsonSerializer.Deserialize<CachedSession>(sharedSessionProtector.Unprotect(protectedJson));
            return session is not null && DateTimeOffset.UtcNow < session.ExpiresAt ? session : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            logger.LogWarning(ex, "Shared Steam market session is unreadable; refreshing instead.");
            return null;
        }
    }

    private async Task WriteSharedSessionAsync(CachedSession session, CancellationToken cancellationToken)
    {
        if (session.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            return;
        }

        // The access token is a full Steam login session - encrypted like the refresh token
        var protectedJson = sharedSessionProtector.Protect(JsonSerializer.Serialize(session));
        await distributedCache.SetStringAsync(
            SharedSessionKey,
            protectedJson,
            new DistributedCacheEntryOptions { AbsoluteExpiration = session.ExpiresAt },
            cancellationToken);
    }

    private async Task<string?> GetCurrentRefreshTokenAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<LootBaseDbContext>();

        var stored = await dbContext.SteamMarketCredentials
            .Where(credential => credential.Id == SteamMarketCredential.SingletonId)
            .Select(credential => credential.RefreshToken)
            .FirstOrDefaultAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(stored))
        {
            return options.MarketRefreshToken;
        }

        try
        {
            return refreshTokenProtector.Unprotect(stored);
        }
        catch (CryptographicException ex)
        {
            logger.LogWarning(ex, "Stored Steam refresh token could not be decrypted; a fresh login via the steam-refresh-token script is needed.");
            return null;
        }
    }

    private async Task<CachedSession?> RefreshAsync(string refreshToken, CancellationToken cancellationToken)
    {
        var steamId = GetJwtClaim(refreshToken, "sub");
        if (steamId is null)
        {
            logger.LogWarning("Steam market refresh token is not a valid JWT (missing 'sub' claim).");
            return null;
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "https://api.steampowered.com/IAuthenticationService/GenerateAccessTokenForApp/v1/")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["refresh_token"] = refreshToken,
                ["steamid"] = steamId,
                ["renewal_type"] = "1" // k_ETokenRenewalType_Allow - ask Steam to also rotate the refresh token
            }),
            Headers = { Referrer = new Uri("https://steamcommunity.com") }
        };

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Refreshing the Steam market access token failed with status code {StatusCode}. The refresh token may have expired or been revoked.",
                (int)response.StatusCode);
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var responseElement = document.RootElement.GetProperty("response");

        var accessToken = responseElement.TryGetProperty("access_token", out var accessTokenElement)
            ? accessTokenElement.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            logger.LogWarning("Steam access token refresh returned no access_token.");
            return null;
        }

        var rotatedRefreshToken = responseElement.TryGetProperty("refresh_token", out var refreshTokenElement)
            ? refreshTokenElement.GetString()
            : null;
        if (!string.IsNullOrWhiteSpace(rotatedRefreshToken))
        {
            await StoreRefreshTokenAsync(rotatedRefreshToken, cancellationToken);
        }

        var expiresAtUnix = GetJwtClaim(accessToken, "exp");
        var expiresAt = expiresAtUnix is not null && long.TryParse(expiresAtUnix, out var exp)
            ? DateTimeOffset.FromUnixTimeSeconds(exp) - RefreshMargin
            : DateTimeOffset.UtcNow + RefreshMargin;
        var session = new CachedSession($"steamLoginSecure={steamId}%7C%7C{accessToken}", accessToken, expiresAt);
        cachedSession = session;
        await WriteSharedSessionAsync(session, cancellationToken);

        logger.LogInformation("Refreshed the Steam market access token; valid until {ExpiresAt}.", expiresAt);
        return session;
    }

    private sealed record CachedSession(string Cookie, string AccessToken, DateTimeOffset ExpiresAt);

    private async Task StoreRefreshTokenAsync(string refreshToken, CancellationToken cancellationToken)
    {
        var encryptedRefreshToken = refreshTokenProtector.Protect(refreshToken);

        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<LootBaseDbContext>();

        var existing = await dbContext.SteamMarketCredentials
            .FirstOrDefaultAsync(credential => credential.Id == SteamMarketCredential.SingletonId, cancellationToken);

        if (existing is null)
        {
            dbContext.SteamMarketCredentials.Add(new SteamMarketCredential
            {
                RefreshToken = encryptedRefreshToken,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        }
        else
        {
            existing.RefreshToken = encryptedRefreshToken;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static string? GetJwtClaim(string jwt, string claim)
    {
        var parts = jwt.Split('.');
        if (parts.Length < 2)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(DecodeBase64Url(parts[1]));
            return document.RootElement.TryGetProperty(claim, out var value)
                ? value.ToString()
                : null;
        }
        catch (FormatException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static byte[] DecodeBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch
        {
            2 => "==",
            3 => "=",
            _ => string.Empty
        };
        return Convert.FromBase64String(padded);
    }
}
