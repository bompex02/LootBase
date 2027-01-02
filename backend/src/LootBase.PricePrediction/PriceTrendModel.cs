using Microsoft.ML;
using Microsoft.ML.Data;

namespace LootBase.PricePrediction;

/// <summary>Trains, evaluates, (de)serializes, and runs single predictions for the "does the price go up within the horizon" binary classifier.</summary>
/// <summary>Basic = the original 6 item features (baseline for cv-only), Regime = plus long lags, market state and weekday.</summary>
public enum FeatureSet
{
    Basic,
    Regime
}

public sealed class PriceTrendModel
{
    private static readonly string[] BasicFeatures =
    [
        nameof(TrainingSample.Price), nameof(TrainingSample.Return1), nameof(TrainingSample.Return3),
        nameof(TrainingSample.Quantity), nameof(TrainingSample.Volatility), nameof(TrainingSample.QuantityTrend)
    ];

    private static readonly string[] RegimeFeatures =
    [
        ..BasicFeatures,
        nameof(TrainingSample.Return7), nameof(TrainingSample.Return14), nameof(TrainingSample.Return30),
        nameof(TrainingSample.Market1), nameof(TrainingSample.Market3), nameof(TrainingSample.Market7),
        nameof(TrainingSample.Breadth7), nameof(TrainingSample.RelReturn7), nameof(TrainingSample.Weekday)
    ];

    public const string DefaultModelPath = "price-trend-model.zip";

    // seed: 1 is a good balance between reproducibility and randomness, 
    // and is the default for ML.NET  
    private readonly MLContext ml = new(seed: 1);
    // Persisted in front of the ML.NET zip so the Api serves with the same
    // correction the model was evaluated with (no DB migration needed).
    // Legacy blobs are a bare zip ("PK..") and load with no shift
    private static readonly byte[] Magic = "LBM1"u8.ToArray();
    private float logitShift;
    private ITransformer? trained;
    private DataViewSchema? trainingSchema;

    public void Train(IReadOnlyList<TrainingSample> trainSamples, FeatureSet featureSet = FeatureSet.Regime)
    {
        // ML.NET pipeline: concatenate features into one vector, then train a FastTree binary classifier
        var pipeline = ml.Transforms
            .Concatenate("Features", featureSet == FeatureSet.Basic ? BasicFeatures : RegimeFeatures)
            .Append(ml.BinaryClassification.Trainers.FastTree(labelColumnName: nameof(TrainingSample.GoesUp)));

        // load training data from in-memory collection
        var trainingData = ml.Data.LoadFromEnumerable(trainSamples);
        
        // train the model
        trained = pipeline.Fit(trainingData);
        trainingSchema = trainingData.Schema;
    }

    public void Save(string path = DefaultModelPath)
    {
        File.WriteAllBytes(path, SaveToBytes());
        Console.WriteLine($"Saved model to {path}");
    }

    public static PriceTrendModel Load(string path = DefaultModelPath) => LoadFromBytes(File.ReadAllBytes(path));

    /// <summary>
    /// Prior-shift correction: the model learned the share of rising items in its
    /// training data, but the market regime drifts (40-50% rising in autumn, ~70% in
    /// December). Shift the logit by log-odds(recent share) - log-odds(training share)
    /// so the probabilities, and with them the fixed 0.5 cut-off, follow the current
    /// regime. AUC is unaffected (monotone); accuracy and the shown confidence are.
    /// </summary>
    public void SetPriorShift(IReadOnlyList<TrainingSample> trainedOn, IReadOnlyList<TrainingSample> recent)
    {
        logitShift = recent.Count == 0 || trainedOn.Count == 0 ? 0f : Logit(UpShare(recent)) - Logit(UpShare(trainedOn));
    }

    private static float UpShare(IReadOnlyList<TrainingSample> samples) =>
        Math.Clamp(samples.Count(s => s.GoesUp) / (float)samples.Count, 0.02f, 0.98f);

    private static float Logit(float p) => MathF.Log(p / (1 - p));

    private float Adjust(float probability, float shift) =>
        1f / (1f + MathF.Exp(-(Logit(Math.Clamp(probability, 1e-6f, 1 - 1e-6f)) + shift)));

    public byte[] SaveToBytes()
    {
        if (trained is null || trainingSchema is null)
        {
            throw new InvalidOperationException("Call Train before SaveToBytes.");
        }

        // Zip first, header after: the zip stores absolute offsets, so it must
        // start at position 0 of its own stream
        using var zip = new MemoryStream();
        ml.Model.Save(trained, trainingSchema, zip);
        return [.. Magic, .. BitConverter.GetBytes(logitShift), .. zip.ToArray()];
    }

    public static PriceTrendModel LoadFromBytes(byte[] bytes)
    {
        var model = new PriceTrendModel();
        var hasHeader = bytes.AsSpan().StartsWith(Magic);
        if (hasHeader)
        {
            model.logitShift = BitConverter.ToSingle(bytes, Magic.Length);
        }

        using var stream = new MemoryStream(bytes, hasHeader ? Magic.Length + sizeof(float) : 0, bytes.Length - (hasHeader ? Magic.Length + sizeof(float) : 0));
        model.trained = model.ml.Model.Load(stream, out _);
        return model;
    }

    /// <summary>Predicts whether the price will rise, using today's (or the latest known) features.</summary>
    public TrendPrediction Predict(TrainingSample todayFeatures) => Predict([todayFeatures])[0];

    /// <summary>Same as <see cref="Predict(TrainingSample)"/>, sharing one prediction engine for the whole batch.</summary>
    public IReadOnlyList<TrendPrediction> Predict(IReadOnlyList<TrainingSample> samples)
    {
        if (trained is null)
        {
            throw new InvalidOperationException("Call Train or Load before Predict.");
        }

        // Engines aren't thread-safe, so one per call rather than one per model
        using var engine = ml.Model.CreatePredictionEngine<TrainingSample, TrendPrediction>(trained);
        return samples.Select(sample =>
        {
            var probability = Adjust(engine.Predict(sample).Probability, logitShift);
            return new TrendPrediction { GoesUp = probability >= 0.5f, Probability = probability };
        }).ToList();
    }

    public TrendMetrics Evaluate(IReadOnlyList<TrainingSample> testSamples)
    {
        if (trained is null)
        {
            throw new InvalidOperationException("Call Train before Evaluate.");
        }

        var scored = trained.Transform(ml.Data.LoadFromEnumerable(testSamples));
        var auc = ml.BinaryClassification.Evaluate(scored, labelColumnName: nameof(TrainingSample.GoesUp)).AreaUnderRocCurve;
        var raw = ml.Data.CreateEnumerable<TrendPrediction>(scored, reuseRowObject: false).Select(p => p.Probability).ToList();

        double AccuracyWith(float shift) =>
            raw.Zip(testSamples).Count(x => (Adjust(x.First, shift) >= 0.5f) == x.Second.GoesUp) / (double)testSamples.Count;

        var upShare = testSamples.Count(s => s.GoesUp) / (double)testSamples.Count;
        return new TrendMetrics(AccuracyWith(logitShift), auc, AccuracyWith(0f), Math.Max(upShare, 1 - upShare));
    }

    // ponytail: no test project yet - one synthetic round trip guards the blob
    // format (new header + legacy bare zip) and the shift maths
    public static void SelfCheck()
    {
        var random = new Random(1);
        var samples = Enumerable.Range(0, 400).Select(i =>
        {
            var r1 = (float)(random.NextDouble() - 0.5);
            return new TrainingSample { Price = 10, Return1 = r1, Return3 = r1, Quantity = 5, GoesUp = r1 + 0.1f * (float)random.NextDouble() > 0 };
        }).ToList();

        var model = new PriceTrendModel();
        model.Train(samples);
        // recent window 100% up (clamped to 98%) vs ~50% in training -> positive shift
        model.SetPriorShift(samples, samples.Where(s => s.GoesUp).ToList());

        var bytes = model.SaveToBytes();
        var reloaded = LoadFromBytes(bytes);
        var legacy = LoadFromBytes(bytes[(Magic.Length + sizeof(float))..]);
        var probe = samples[0];

        if (model.logitShift <= 0 ||
            Math.Abs(reloaded.logitShift - model.logitShift) > 1e-6 ||
            Math.Abs(reloaded.Predict(probe).Probability - model.Predict(probe).Probability) > 1e-5 ||
            legacy.logitShift != 0 ||
            legacy.Predict(probe).Probability >= model.Predict(probe).Probability)
        {
            throw new InvalidOperationException("SelfCheck failed: model blob round trip or prior shift.");
        }
    }

    public void PrintEvaluation(IReadOnlyList<TrainingSample> testSamples)
    {
        var metrics = Evaluate(testSamples);

        Console.WriteLine($"Accuracy: {metrics.Accuracy:P2} (without prior-shift correction: {metrics.UnadjustedAccuracy:P2}, logit shift {logitShift:F2})");
        Console.WriteLine($"AUC:      {metrics.AreaUnderRocCurve:F3}");

        // Baseline to beat: always predicting the majority class
        Console.WriteLine($"Always-guess-majority baseline: {metrics.MajorityBaseline:P2}");
    }
}
