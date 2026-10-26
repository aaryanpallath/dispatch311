using Dispatch311.Core;

namespace Dispatch311.Tests;

public class CoreTests
{
    static readonly DateTime T0 = new(2026, 9, 1, 8, 0, 0);
    const double Lat = 41.8781, Lon = -87.6298;   // ~ downtown Chicago
    const double MPerDegLat = 111_320;

    static ServiceRequest Req(string id, double northMeters = 0, double hours = 0, string type = "Pothole", string? addr = null) =>
        new(id, type, T0.AddHours(hours), Lat + northMeters / MPerDegLat, Lon, addr);

    [Fact]
    public void Haversine_matches_known_distance()
    {
        // one degree of latitude is ~111.2 km on a 6,371 km sphere
        Assert.InRange(Geo.DistanceMeters(41, -87, 42, -87), 111_150, 111_250);
        Assert.Equal(0, Geo.DistanceMeters(Lat, Lon, Lat, Lon), 6);
    }

    [Fact]
    public void Address_normalization_ignores_case_and_spacing()
    {
        Assert.Equal("123 N MAIN ST", Addresses.Normalize("  123  n main  St "));
        Assert.Null(Addresses.Normalize("   "));
    }

    [Fact]
    public void Matcher_applies_radius_window_type_and_order()
    {
        var rule = new DuplicateRule(50, TimeSpan.FromHours(24));
        var incoming = Req("new", hours: 10);
        Assert.Equal("a", DuplicateMatcher.FindParent(incoming, [Req("a", northMeters: 40)], rule)?.ParentId);
        Assert.Null(DuplicateMatcher.FindParent(incoming, [Req("far", northMeters: 60)], rule));
        Assert.Null(DuplicateMatcher.FindParent(incoming, [Req("old", hours: -15)], rule));            // 25 h before
        Assert.Null(DuplicateMatcher.FindParent(incoming, [Req("later", hours: 11)], rule));           // created after
        Assert.Null(DuplicateMatcher.FindParent(incoming, [Req("other", type: "Graffiti")], rule));
        // nearest wins over more recent
        var m = DuplicateMatcher.FindParent(incoming, [Req("near-old", 5, 1), Req("far-new", 30, 9)], rule);
        Assert.Equal("near-old", m?.ParentId);
    }

    [Fact]
    public void Same_address_matches_beyond_radius_and_wins()
    {
        var rule = new DuplicateRule(10, TimeSpan.FromDays(7));
        var incoming = Req("new", hours: 1, addr: "100 W Madison St");
        var m = DuplicateMatcher.FindParent(incoming, [Req("geo", northMeters: 3), Req("addr", northMeters: 80, addr: "100 W MADISON ST")], rule);
        Assert.Equal("addr", m?.ParentId);
        Assert.True(m!.SameAddress);
        // with no coordinates at all, only the address can match
        var noLoc = incoming with { Lat = null, Lon = null };
        Assert.Equal("addr", DuplicateMatcher.FindParent(noLoc, [Req("geo"), Req("addr", 80, addr: "100 w madison st")], rule)?.ParentId);
    }

    [Fact]
    public void Index_returns_neighbors_across_cell_edges_and_forgets_removed()
    {
        var idx = new OpenRequestIndex();
        idx.Add(Req("a", northMeters: 240));
        idx.Add(Req("b", northMeters: 2_000));
        idx.Add(Req("c", northMeters: 0, type: "Graffiti"));
        var ids = idx.Candidates(Req("q"), 250).Select(r => r.Id).ToList();
        Assert.Contains("a", ids);
        Assert.DoesNotContain("b", ids);
        Assert.DoesNotContain("c", ids);
        Assert.True(idx.Remove("a"));
        Assert.Empty(idx.Candidates(Req("q"), 250));
        Assert.False(idx.Remove("a"));
    }

    static LabeledRequest L(ServiceRequest r, double? closedAfterHours = null, string? cityParent = null) =>
        new(r, closedAfterHours is { } h ? r.Created.AddHours(h) : null, cityParent is not null, cityParent);

    [Fact]
    public void Replay_scores_against_city_groups_and_respects_closing()
    {
        var data = new List<LabeledRequest>
        {
            L(Req("p1", hours: 0), closedAfterHours: 5),
            L(Req("d1", northMeters: 10, hours: 1), cityParent: "p1"),     // true duplicate, found
            L(Req("x1", northMeters: 20, hours: 2)),                       // city says distinct: a wrong merge
            L(Req("d2", northMeters: 5, hours: 6), cityParent: "p1"),      // p1 closed at 5 h: cannot be merged
            L(Req("solo", northMeters: 5_000, hours: 3)),
        };
        var r = Replay.Run(data, _ => new DuplicateRule(50, TimeSpan.FromDays(1)), T0, T0.AddDays(1));
        Assert.Equal(5, r.Total.Evaluated);
        Assert.Equal(2, r.Total.Linkable);     // d1 and d2 have an earlier member of their group
        Assert.Equal(2, r.Total.Predicted);    // d1 and x1 merged into p1
        Assert.Equal(1, r.Total.Correct);
        Assert.Equal(0.5, r.Total.Precision);
        Assert.Equal(0.5, r.Total.Recall);
    }

    [Fact]
    public void Replay_warmup_rows_are_not_scored()
    {
        var data = new List<LabeledRequest> { L(Req("p", hours: -30)), L(Req("d", 5, -29), cityParent: "p"), L(Req("e", 5, 2), cityParent: "p") };
        var r = Replay.Run(data, _ => new DuplicateRule(50, TimeSpan.FromDays(3)), T0, T0.AddDays(1));
        Assert.Equal(1, r.Total.Evaluated);
        Assert.Equal(1, r.Total.Correct);
    }

    [Fact]
    public void Tune_picks_auto_when_precise_and_suggest_otherwise()
    {
        var data = new List<LabeledRequest>();
        for (int i = 0; i < 40; i++)
        {
            // clean type: duplicates sit on top of their parent
            data.Add(L(Req($"c{i}", northMeters: i * 1_000, hours: i, type: "Clean")));
            data.Add(L(Req($"cd{i}", northMeters: i * 1_000 + 2, hours: i + 1, type: "Clean"), cityParent: $"c{i}"));
            // noisy type: a distinct request 5 m away for every duplicate
            data.Add(L(Req($"n{i}", northMeters: i * 1_000, hours: i, type: "Noisy")));
            data.Add(L(Req($"nd{i}", northMeters: i * 1_000 + 2, hours: i + 1, type: "Noisy"), cityParent: $"n{i}"));
            data.Add(L(Req($"nx{i}", northMeters: i * 1_000 + 5, hours: i + 2, type: "Noisy")));
        }
        var grid = new[] { new DuplicateRule(10, TimeSpan.FromDays(3)) };
        var p = Replay.Tune(data, grid, T0, T0.AddDays(10), autoPrecision: 0.9, suggestPrecision: 0.4, minLinkable: 30);
        Assert.Equal(DuplicateMode.Auto, p.Types["Clean"].Mode);
        Assert.Equal(DuplicateMode.Suggest, p.Types["Noisy"].Mode);
        Assert.NotNull(p.RuleFor("Clean"));
        Assert.Null(p.RuleFor("Noisy"));
        Assert.NotNull(p.SuggestRuleFor("Noisy"));
        // too few duplicates to measure: left out entirely
        var few = Replay.Tune(data.Take(10).ToList(), grid, T0, T0.AddDays(10), 0.9, 0.4, 30);
        Assert.Empty(few.Types);
        // round-trips through JSON as the API loads it
        Assert.Equal(DuplicateMode.Suggest, DuplicatePolicy.FromJson(p.ToJson()).Types["Noisy"].Mode);
    }

    [Fact]
    public void Csv_handles_quotes_commas_and_newlines()
    {
        var rows = Csv.Read(new StringReader("a,b,c\n\"x, y\",\"he said \"\"hi\"\"\",\"line1\nline2\"\r\n1,,3")).ToList();
        Assert.Equal(3, rows.Count);
        Assert.Equal(["x, y", "he said \"hi\"", "line1\nline2"], rows[1]);
        Assert.Equal(["1", "", "3"], rows[2]);
        Assert.Throws<FormatException>(() => Csv.Read(new StringReader("a,\"open")).ToList());
    }

    [Fact]
    public void Chicago_loader_reads_labels()
    {
        const string csv = "sr_number,sr_type,created_date,closed_date,duplicate,parent_sr_number,street_address,latitude,longitude\n" +
                           "SR1,Pothole,2026-09-01T08:00:00.000,,false,,\"10 W ELM ST\",41.9,-87.6\n" +
                           "SR2,Pothole,2026-09-01T09:00:00.000,2026-09-02T09:00:00.000,true,SR1,,,\n";
        var rows = Csv.LoadChicago311(new StringReader(csv)).ToList();
        Assert.Equal("SR1", rows[1].ClusterId);
        Assert.True(rows[1].CityDuplicate);
        Assert.False(rows[1].Request.HasLocation);
        Assert.Equal(new DateTime(2026, 9, 2, 9, 0, 0), rows[1].Closed);
        Assert.Equal(41.9, rows[0].Request.Lat);
    }
}
