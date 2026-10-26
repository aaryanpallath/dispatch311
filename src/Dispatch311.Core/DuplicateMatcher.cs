namespace Dispatch311.Core;

/// <summary>
/// Picks the open request a new request duplicates, if any. Pure function shared by the API (candidates come from
/// the database) and the replay (candidates come from the in-memory index), so both apply exactly the same rule.
/// </summary>
public static class DuplicateMatcher
{
    public static DuplicateMatch? FindParent(ServiceRequest incoming, IEnumerable<ServiceRequest> openSameType, DuplicateRule rule)
    {
        string? addr = Addresses.Normalize(incoming.Address);
        DuplicateMatch? best = null;
        foreach (var c in openSameType)
        {
            if (c.Id == incoming.Id || c.Type != incoming.Type) continue;
            var age = incoming.Created - c.Created;
            if (age < TimeSpan.Zero || age > rule.Window) continue;
            bool sameAddress = addr is not null && addr == Addresses.Normalize(c.Address);
            double? dist = incoming.HasLocation && c.HasLocation
                ? Geo.DistanceMeters(incoming.Lat!.Value, incoming.Lon!.Value, c.Lat!.Value, c.Lon!.Value)
                : null;
            // the same street address always counts (geocodes for one address can differ by a few meters);
            // otherwise the request must be within the radius
            if (!sameAddress && (dist is null || dist > rule.RadiusMeters)) continue;
            var m = new DuplicateMatch(c.Id, dist, age, sameAddress);
            if (best is null || Better(m, best)) best = m;
        }
        return best;
    }

    // prefer the same address, then the nearest, then the most recent
    static bool Better(DuplicateMatch a, DuplicateMatch b)
    {
        if (a.SameAddress != b.SameAddress) return a.SameAddress;
        double da = a.DistanceMeters ?? double.MaxValue, db = b.DistanceMeters ?? double.MaxValue;
        if (da != db) return da < db;
        return a.Age < b.Age;
    }
}
