using Dispatch311.Core;
using Microsoft.EntityFrameworkCore;

namespace Dispatch311.Api;

public sealed record NewRequest(string? Type, double? Lat, double? Lon, string? Address)
{
    public Dictionary<string, string[]> Validate()
    {
        var p = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(Type)) p["type"] = ["required"];
        if ((Lat is null) != (Lon is null)) p["location"] = ["lat and lon must be given together"];
        if (Lat is < -90 or > 90) p["lat"] = ["must be between -90 and 90"];
        if (Lon is < -180 or > 180) p["lon"] = ["must be between -180 and 180"];
        if (Lat is null && string.IsNullOrWhiteSpace(Address)) p["location"] = ["a location or a street address is required"];
        return p;
    }
}

public sealed record RequestView(string Id, string Type, DateTime Created, double? Lat, double? Lon, string? Address,
                                 string Status, string? ParentId, string? SuggestedParentId, string? MergeMode)
{
    // SQLite returns DateTime without a kind; times are stored in UTC, so say so (serialized with a trailing Z)
    public static RequestView From(RequestRow r) => new(r.Id, r.Type, DateTime.SpecifyKind(r.Created, DateTimeKind.Utc), r.Lat, r.Lon, r.Address,
        r.Closed is null ? "open" : "closed", r.ParentId, r.SuggestedParentId, r.MergeMode);
}

public sealed record IntakeResult(string Id, string Decision, string? ParentId, double? DistanceMeters, double? AgeHours);

/// <summary>
/// Runs every new request through the duplicate policy. Auto types are merged into the matching open request;
/// suggest types are saved as new requests with a suggestion the dispatcher confirms or rejects.
/// </summary>
public sealed class IntakeService(DuplicatePolicy policy, TimeProvider clock)
{
    const double MetersPerDegLat = 111_320;
    // one intake at a time: two reports of the same pothole arriving together must not both become new requests
    // (single-instance service; several instances would need a database lock instead)
    readonly SemaphoreSlim _gate = new(1, 1);
    long _seq;

    public async Task<IntakeResult> SubmitAsync(DispatchDb db, NewRequest body)
    {
        await _gate.WaitAsync();
        try
        {
            var now = clock.GetUtcNow().UtcDateTime;
            var id = await NextIdAsync(db);
            var incoming = new ServiceRequest(id, body.Type!.Trim(), now, body.Lat, body.Lon, body.Address?.Trim());
            var entry = policy.EntryFor(incoming.Type);
            DuplicateMatch? match = null;
            if (entry is not null)
            {
                var rule = new DuplicateRule(entry.RadiusMeters, TimeSpan.FromHours(entry.WindowHours));
                match = DuplicateMatcher.FindParent(incoming, await CandidatesAsync(db, incoming, rule), rule);
            }
            var row = new RequestRow
            {
                Id = id, Type = incoming.Type, Created = now, Lat = body.Lat, Lon = body.Lon, Address = incoming.Address,
                AddressKey = Addresses.Normalize(incoming.Address),
            };
            string decision = "new";
            if (match is not null && entry!.Mode == DuplicateMode.Auto)
            {
                row.ParentId = match.ParentId;
                row.MergeMode = "auto";
                decision = "merged";
            }
            else if (match is not null)
            {
                row.SuggestedParentId = match.ParentId;
                decision = "suggested";
            }
            db.Requests.Add(row);
            await db.SaveChangesAsync();
            return new IntakeResult(id, decision, match?.ParentId, match?.DistanceMeters is { } d ? Math.Round(d, 1) : null,
                                    match is null ? null : Math.Round(match.Age.TotalHours, 2));
        }
        finally { _gate.Release(); }
    }

    // open, unmerged requests of the same type created inside the window, either inside a bounding box around the
    // location or at the same normalized address; the matcher then applies the exact distance rule
    async Task<List<ServiceRequest>> CandidatesAsync(DispatchDb db, ServiceRequest r, DuplicateRule rule)
    {
        var since = r.Created - rule.Window;
        var q = db.Requests.Where(c => c.Type == r.Type && c.Closed == null && c.ParentId == null && c.Created >= since);
        var key = Addresses.Normalize(r.Address);
        if (r.HasLocation)
        {
            double dLat = rule.RadiusMeters / MetersPerDegLat;
            double dLon = rule.RadiusMeters / (MetersPerDegLat * Math.Max(0.01, Math.Cos(r.Lat!.Value * Math.PI / 180)));
            double lat = r.Lat!.Value, lon = r.Lon!.Value;
            q = q.Where(c => c.AddressKey == key ||
                             (c.Lat >= lat - dLat && c.Lat <= lat + dLat && c.Lon >= lon - dLon && c.Lon <= lon + dLon));
        }
        else
        {
            q = q.Where(c => c.AddressKey == key);
        }
        var rows = await q.ToListAsync();
        return rows.Select(c => new ServiceRequest(c.Id, c.Type, c.Created, c.Lat, c.Lon, c.Address)).ToList();
    }

    async Task<string> NextIdAsync(DispatchDb db)
    {
        if (_seq == 0) _seq = await db.Requests.CountAsync();
        return $"SR-{++_seq:D7}";
    }

    public async Task<IResult> ConfirmAsync(DispatchDb db, string id)
    {
        var row = await db.Requests.FindAsync(id);
        if (row is null) return Results.NotFound();
        if (row.SuggestedParentId is null) return Results.Conflict(new { error = "no pending suggestion" });
        var parent = await db.Requests.FindAsync(row.SuggestedParentId);
        if (parent is null || parent.Closed is not null || parent.ParentId is not null)
            return Results.Conflict(new { error = "the suggested request is no longer open" });
        if (await db.Requests.AnyAsync(c => c.ParentId == row.Id))
            return Results.Conflict(new { error = "this request already has duplicates merged into it" });
        row.ParentId = parent.Id;
        row.SuggestedParentId = null;
        row.MergeMode = "confirmed";
        await db.SaveChangesAsync();
        return Results.Ok(RequestView.From(row));
    }

    public async Task<IResult> RejectAsync(DispatchDb db, string id)
    {
        var row = await db.Requests.FindAsync(id);
        if (row is null) return Results.NotFound();
        row.SuggestedParentId = null;
        await db.SaveChangesAsync();
        return Results.Ok(RequestView.From(row));
    }

    public async Task<IResult> UnlinkAsync(DispatchDb db, string id)
    {
        var row = await db.Requests.FindAsync(id);
        if (row is null) return Results.NotFound();
        if (row.ParentId is null) return Results.Conflict(new { error = "request is not merged" });
        row.ParentId = null;
        row.MergeMode = null;
        await db.SaveChangesAsync();
        return Results.Ok(RequestView.From(row));
    }

    /// <summary>Closing a request closes every duplicate merged into it, so each reporter's ticket is resolved too.</summary>
    public async Task<IResult> CloseAsync(DispatchDb db, string id)
    {
        var row = await db.Requests.FindAsync(id);
        if (row is null) return Results.NotFound();
        if (row.Closed is not null) return Results.Conflict(new { error = "already closed" });
        var now = clock.GetUtcNow().UtcDateTime;
        row.Closed = now;
        var children = await db.Requests.Where(c => c.ParentId == id && c.Closed == null).ToListAsync();
        foreach (var c in children) c.Closed = now;
        // requests still waiting on a suggestion pointing here are no longer duplicates of an open request
        foreach (var s in await db.Requests.Where(c => c.SuggestedParentId == id).ToListAsync()) s.SuggestedParentId = null;
        await db.SaveChangesAsync();
        return Results.Ok(new { closed = 1 + children.Count });
    }
}
