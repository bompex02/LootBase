namespace LootBase.Application.Abstractions.Pricing;

// Probability is always P(goesUp), regardless of the predicted direction
public sealed record PricePredictionDto(bool GoesUp, float Probability);
