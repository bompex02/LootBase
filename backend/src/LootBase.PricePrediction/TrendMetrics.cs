namespace LootBase.PricePrediction;

/// <summary>Evaluation result. Accuracy includes the prior-shift correction, UnadjustedAccuracy is the same model at a plain 0.5 cut-off.</summary>
public sealed record TrendMetrics(double Accuracy, double AreaUnderRocCurve, double UnadjustedAccuracy, double MajorityBaseline);
