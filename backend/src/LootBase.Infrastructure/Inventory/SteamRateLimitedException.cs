namespace LootBase.Infrastructure.Inventory;

// Still an InvalidOperationException with the stable RateLimitMessage, so
// existing message-based handling keeps working - RetryAfter is the extra bit
public sealed class SteamRateLimitedException(TimeSpan retryAfter)
    : InvalidOperationException(Cs2SteamInventoryProvider.RateLimitMessage)
{
    public TimeSpan RetryAfter { get; } = retryAfter;
}
