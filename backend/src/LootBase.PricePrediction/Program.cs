using LootBase.Infrastructure.Persistence;
using LootBase.PricePrediction;
using Microsoft.EntityFrameworkCore;

const int CrossValidationFolds = 4;

PriceTrendDataset.SelfCheck();
PriceTrendModel.SelfCheck();

// Load the Postgres connection string from the environment variable (currently neon database), and connect to the database
var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__LootBase")
    ?? throw new InvalidOperationException("Set ConnectionStrings__LootBase to the Postgres connection string.");

var dbOptions = new DbContextOptionsBuilder<LootBaseDbContext>().UseNpgsql(connectionString).Options;
await using var db = new LootBaseDbContext(dbOptions);

if (args is ["predict", var marketHashName])
{
    var features = await PriceTrendDataset.GetLatestFeaturesAsync(db, marketHashName);
    if (features is null)
    {
        Console.WriteLine($"Not enough price history for '{marketHashName}' yet.");
        return;
    }

    var prediction = PriceTrendModel.Load().Predict(features);
    Console.WriteLine($"{marketHashName}: {(prediction.GoesUp ? "UP" : "DOWN")} (probability {prediction.Probability:P1})");
    return;
}

// Read-only CV to try ideas without touching the live model:
//   dotnet run -- cv-only   (compares the basic feature set with the market-regime features)
// Any other argument is rejected, so a typo can never fall through to the
// final training + DB upload below
if (args.Length > 0 && args is not ["cv-only"])
{
    throw new ArgumentException($"Unknown arguments: {string.Join(' ', args)}. Use 'predict <item>' or 'cv-only'.");
}

var dataset = await PriceTrendDataset.LoadAsync(db, PriceTrendTraining.HorizonDays);

var cvOnly = args is ["cv-only"];

// Cross-validate first: is the single-split number from before trustworthy,
// or was it a lucky/unlucky slice of the timeline?
foreach (var featureSet in cvOnly ? Enum.GetValues<FeatureSet>() : [FeatureSet.Regime])
{
    Console.WriteLine($"\n--- {CrossValidationFolds}-fold rolling time-series cross-validation (features: {featureSet}) ---");
    var accuracies = new List<double>();
    var aucs = new List<double>();
    var fold = 1;

    foreach (var (foldTrain, foldTest, foldRecent) in dataset.RollingSplits(PriceTrendTraining.TestWindowDays, CrossValidationFolds))
    {
        var foldModel = new PriceTrendModel();
        foldModel.Train(foldTrain, featureSet);
        foldModel.SetPriorShift(foldTrain, foldRecent);
        var metrics = foldModel.Evaluate(foldTest);

        accuracies.Add(metrics.Accuracy);
        aucs.Add(metrics.AreaUnderRocCurve);
        Console.WriteLine($"Fold {fold}: Accuracy {metrics.Accuracy:P2} (raw {metrics.UnadjustedAccuracy:P2}, majority {metrics.MajorityBaseline:P2}), AUC {metrics.AreaUnderRocCurve:F3} ({foldTrain.Count:N0} train / {foldTest.Count:N0} test)");
        fold++;
    }

    Console.WriteLine($"Mean accuracy: {accuracies.Average():P2} (stddev {StdDev(accuracies):P2})");
    Console.WriteLine($"Mean AUC:      {aucs.Average():F3} (stddev {StdDev(aucs):F3})");
}

if (cvOnly)
{
    return;
}

// Final model for serving: same training + DB upload the Api's retrain
// endpoint uses, so a local run and a server-triggered run stay identical
Console.WriteLine("\n--- Final model (trained on all data) ---");
var result = await PriceTrendTraining.RunAsync(db);
Console.WriteLine($"Train: {result.Train.Count:N0}, Test: {result.Test.Count:N0}");
result.Model.PrintEvaluation(result.Test);
result.Model.Save();
Console.WriteLine("Uploaded model to database.");

static double StdDev(IReadOnlyList<double> values)
{
    var mean = values.Average();
    var variance = values.Sum(v => (v - mean) * (v - mean)) / values.Count;
    return Math.Sqrt(variance);
}
