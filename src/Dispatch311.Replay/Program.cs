// dotnet run --project src/Dispatch311.Replay -- TRAIN.csv TEST.csv OUTDIR
// Tunes per-type duplicate rules on TRAIN (its first 7 days only warm up the open-request state), evaluates them on
// TEST with TRAIN as history, compares against a same-type/same-address baseline, and writes policy.json and
// replay_results.json.
using System.Diagnostics;
using System.Text.Json;
using Dispatch311.Core;

if (args.Length != 3)
{
    Console.Error.WriteLine("usage: Dispatch311.Replay TRAIN.csv TEST.csv OUTDIR");
    return 2;
}
var sw = Stopwatch.StartNew();
List<LabeledRequest> Load(string path)
{
    using var f = File.OpenText(path);
    return Csv.LoadChicago311(f).ToList();
}
var train = Load(args[0]);
var test = Load(args[1]);
Directory.CreateDirectory(args[2]);
DateTime trainStart = train.Min(r => r.Request.Created).Date, testStart = test.Min(r => r.Request.Created).Date;
DateTime trainEvalFrom = trainStart.AddDays(7), testEnd = test.Max(r => r.Request.Created).Date.AddDays(1);

var grid = (from radius in new[] { 0.0, 15, 30, 60, 100, 150, 250 }
            from hours in new[] { 6.0, 24, 72, 168, 336, 720 }
            select new DuplicateRule(radius, TimeSpan.FromHours(hours))).ToList();
const double autoPrecision = 0.90, suggestPrecision = 0.50;
const int minLinkable = 30;
var policy = Replay.Tune(train, grid, trainEvalFrom, testStart, autoPrecision, suggestPrecision, minLinkable);
File.WriteAllText(Path.Combine(args[2], "policy.json"), policy.ToJson());

var all = train.Concat(test).ToList();
var autoTypes = policy.Types.Where(kv => kv.Value.Mode == DuplicateMode.Auto).Select(kv => kv.Key).ToHashSet();
var suggestTypes = policy.Types.Where(kv => kv.Value.Mode == DuplicateMode.Suggest).Select(kv => kv.Key).ToHashSet();
// auto and suggest types are disjoint, so one replay with both rule sets scores each tier separately by type
var tuned = Replay.Run(all, t => policy.RuleFor(t) ?? policy.SuggestRuleFor(t), testStart, testEnd);
// baseline: a simple intake rule for every type: same type, same street address, still open
var sameAddress = new DuplicateRule(0, TimeSpan.FromDays(3650));
var baseline = Replay.Run(all, _ => sameAddress, testStart, testEnd);

object Summary(ReplayResult r) => new
{
    evaluated = r.Total.Evaluated,
    linkable_duplicates = r.Total.Linkable,
    merged_or_suggested = r.Total.Predicted,
    correct = r.Total.Correct,
    wrong = r.Total.Predicted - r.Total.Correct,
    precision = Math.Round(r.Total.Precision, 4),
    recall = Math.Round(r.Total.Recall, 4),
    wrong_pairs_closed_within_10_min = new { together = r.WrongClosedTogether, both_closed = r.WrongBothClosed },
};
var report = new
{
    data = new
    {
        source = "City of Chicago Data Portal, 311 Service Requests (v6vf-nfxy)",
        train = new { file = Path.GetFileName(args[0]), rows = train.Count, scored_from = trainEvalFrom.ToString("yyyy-MM-dd"),
                      city_flagged_duplicates = train.Count(r => r.CityDuplicate) },
        test = new { file = Path.GetFileName(args[1]), rows = test.Count, city_flagged_duplicates = test.Count(r => r.CityDuplicate) },
    },
    tuning = new
    {
        auto_min_precision = autoPrecision, suggest_min_precision = suggestPrecision, min_linkable_duplicates = minLinkable,
        rules_tried_per_type = grid.Count, auto_types = autoTypes.Count, suggest_types = suggestTypes.Count,
    },
    test = new
    {
        auto_merge = Summary(Filter(tuned, autoTypes)),
        suggest = Summary(Filter(tuned, suggestTypes)),
        all_types_combined = Summary(tuned),
        same_address_baseline_all_types = Summary(baseline),
        same_address_baseline_on_auto_types = Summary(Filter(Replay.Run(all, t => autoTypes.Contains(t) ? sameAddress : null,
                                                                        testStart, testEnd), autoTypes)),
    },
    by_type = tuned.ByType.Where(kv => policy.Types.ContainsKey(kv.Key)).OrderByDescending(kv => kv.Value.Linkable)
        .ToDictionary(kv => kv.Key, kv =>
        {
            var e = policy.Types[kv.Key];
            return new
            {
                mode = e.Mode.ToString().ToLowerInvariant(), radius_m = e.RadiusMeters, window_h = e.WindowHours,
                train_precision = e.TrainPrecision, train_recall = e.TrainRecall,
                test_linkable = kv.Value.Linkable, test_flagged = kv.Value.Predicted, test_correct = kv.Value.Correct,
                test_precision = Math.Round(kv.Value.Precision, 4), test_recall = Math.Round(kv.Value.Recall, 4),
            };
        }),
    seconds = Math.Round(sw.Elapsed.TotalSeconds, 1),
};
var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
File.WriteAllText(Path.Combine(args[2], "replay_results.json"), json);
Console.WriteLine(json);
return 0;

static ReplayResult Filter(ReplayResult r, HashSet<string> types)
{
    var f = new ReplayResult();
    foreach (var (t, c) in r.ByType)
        if (types.Contains(t)) f.Total.Add(c);
    return f;
}
