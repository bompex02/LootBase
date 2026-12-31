namespace LootBase.Application.Abstractions.Pricing;

public interface IPricingHistoryProvider
{
    Task<PricingHistoryDto?> GetHistoryAsync(
        string marketHashName,
        string currency,
        CancellationToken cancellationToken);

    // Writes today's snapshot for every item in the Skinport catalog in one
    // batch (a handful of DB round trips, not one per item) so history stays
    // gapless regardless of which items got page views today. Fast enough to
    // run synchronously within a single request; meant to be hit by an
    // external daily scheduler. Returns the number of rows written.
    Task<int> SnapshotAllAsync(string currency, CancellationToken cancellationToken);

    // Read-only - cheap enough to poll from a monitoring page
    Task<PricingPipelineStatusDto> GetPipelineStatusAsync(string currency, CancellationToken cancellationToken);
}

public sealed record PricingPipelineStatusDto(
    int TotalItems,
    DateOnly? LastDailySnapshotDate);
