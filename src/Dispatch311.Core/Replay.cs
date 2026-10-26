namespace Dispatch311.Core;

/// <summary>A historical request with the city's own outcome: when it closed and which duplicate group it belongs to.</summary>
public sealed record LabeledRequest(ServiceRequest Request, DateTime? Closed, bool CityDuplicate, string? CityParentId)
{
    /// <summary>The city's duplicate group: the parent's id for a duplicate, otherwise the request's own id.</summary>
    public string ClusterId => CityDuplicate && CityParentId is not null ? CityParentId : Request.Id;
}

public sealed class TypeCounts
{
    public int Evaluated { get; set; }
    public int Linkable { get; set; }   // an earlier request of the same city duplicate group exists in the data
    public int Predicted { get; set; }  // merged by the detector
    public int Correct { get; set; }    // merged into a request from the same city duplicate group
    // wrong merges (not in the same city group) whose two requests the city closed within 10 minutes of each other:
    // crews closing both at once suggests one physical problem the city did not flag as a duplicate
    public int WrongClosedTogether { get; set; }
    public int WrongBothClosed { get; set; }
    public double Precision => Predicted == 0 ? 0 : (double)Correct / Predicted;
    public double Recall => Linkable == 0 ? 0 : (double)Correct / Linkable;

    public void Add(TypeCounts o)
    {
        Evaluated += o.Evaluated; Linkable += o.Linkable; Predicted += o.Predicted; Correct += o.Correct;
        WrongClosedTogether += o.WrongClosedTogether; WrongBothClosed += o.WrongBothClosed;
    }
}

public sealed class ReplayResult
{
    public TypeCounts Total { get; } = new();
    public SortedDictionary<string, TypeCounts> ByType { get; } = new(StringComparer.Ordinal);
    public int WrongClosedTogether => Total.WrongClosedTogether;
    public int WrongBothClosed => Total.WrongBothClosed;

    internal TypeCounts For(string type)
    {
        if (!ByType.TryGetValue(type, out var c)) ByType[type] = c = new TypeCounts();
        return c;
    }
}

public static class Replay
{
    static readonly TimeSpan ClosedTogether = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Replays requests in creation order through the detector, closing requests at the time the city closed them,
    /// and scores requests created in [evalFrom, evalTo) against the city's duplicate groups. Earlier requests
    /// only warm up the open-request state.
    /// </summary>
    public static ReplayResult Run(IEnumerable<LabeledRequest> requests, Func<string, DuplicateRule?> ruleFor,
                                   DateTime evalFrom, DateTime evalTo)
    {
        var ordered = requests.OrderBy(r => r.Request.Created).ThenBy(r => r.Request.Id, StringComparer.Ordinal).ToList();
        var byId = ordered.ToDictionary(r => r.Request.Id);
        var index = new OpenRequestIndex();
        var closing = new PriorityQueue<string, DateTime>();
        var seenClusters = new HashSet<string>();
        var result = new ReplayResult();

        foreach (var lr in ordered)
        {
            var r = lr.Request;
            while (closing.TryPeek(out var id, out var at) && at <= r.Created)
            {
                closing.Dequeue();
                index.Remove(id);
            }
            bool linkable = seenClusters.Contains(lr.ClusterId);
            seenClusters.Add(lr.ClusterId);

            var rule = ruleFor(r.Type);
            DuplicateMatch? m = rule is null ? null : DuplicateMatcher.FindParent(r, index.Candidates(r, rule.RadiusMeters), rule);
            if (m is null && rule is not null)
            {
                index.Add(r);
                if (lr.Closed is { } c) closing.Enqueue(r.Id, c);
            }

            if (r.Created < evalFrom || r.Created >= evalTo) continue;
            var tc = result.For(r.Type);
            var one = new TypeCounts { Evaluated = 1, Linkable = linkable ? 1 : 0 };
            if (m is not null)
            {
                var parent = byId[m.ParentId];
                bool correct = parent.ClusterId == lr.ClusterId;
                one.Predicted = 1;
                one.Correct = correct ? 1 : 0;
                // (correct pairs are not counted: the city closes linked duplicates together with their parent)
                if (!correct && lr.Closed is { } c1 && parent.Closed is { } c2)
                {
                    one.WrongBothClosed = 1;
                    one.WrongClosedTogether = (c1 - c2).Duration() <= ClosedTogether ? 1 : 0;
                }
            }
            tc.Add(one);
            result.Total.Add(one);
        }
        return result;
    }

    /// <summary>
    /// Chooses a rule per request type from <paramref name="grid"/>, scored on the training window:
    /// <list type="bullet">
    /// <item>Auto: the highest-recall rule whose precision is at least <paramref name="autoPrecision"/>; the service
    /// merges these on its own.</item>
    /// <item>Suggest: otherwise, the best-F1 rule whose precision is at least <paramref name="suggestPrecision"/>; the
    /// dispatcher confirms or rejects each suggestion.</item>
    /// </list>
    /// Types with fewer than <paramref name="minLinkable"/> duplicates in training are left out (never checked).
    /// </summary>
    public static DuplicatePolicy Tune(IReadOnlyList<LabeledRequest> requests, IEnumerable<DuplicateRule> grid,
                                       DateTime evalFrom, DateTime evalTo, double autoPrecision, double suggestPrecision,
                                       int minLinkable)
    {
        var rules = grid.OrderBy(g => g.RadiusMeters).ThenBy(g => g.Window).ToList();
        var policy = new DuplicatePolicy();
        foreach (var group in requests.GroupBy(r => r.Request.Type))
        {
            var list = group.ToList();
            (DuplicateRule Rule, TypeCounts C)? auto = null, suggest = null;
            foreach (var rule in rules)
            {
                var c = Run(list, _ => rule, evalFrom, evalTo).Total;
                if (c.Linkable < minLinkable) break;          // same for every rule of this type
                if (c.Predicted == 0) continue;
                if (c.Precision >= autoPrecision && (auto is null || c.Recall > auto.Value.C.Recall)) auto = (rule, c);
                if (c.Precision >= suggestPrecision && (suggest is null || F1(c) > F1(suggest.Value.C))) suggest = (rule, c);
            }
            var pick = auto ?? suggest;
            if (pick is { } p)
                policy.Types[group.Key] = new PolicyEntry(auto is null ? DuplicateMode.Suggest : DuplicateMode.Auto,
                    p.Rule.RadiusMeters, p.Rule.Window.TotalHours, Math.Round(p.C.Precision, 4), Math.Round(p.C.Recall, 4),
                    p.C.Linkable);
        }
        return policy;
    }

    static double F1(TypeCounts c) => c.Precision + c.Recall == 0 ? 0 : 2 * c.Precision * c.Recall / (c.Precision + c.Recall);
}
