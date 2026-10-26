namespace Dispatch311.Core;

/// <summary>
/// In-memory index of open requests by type and ~250 m grid cell (plus normalized address), so a duplicate check
/// looks at a handful of nearby candidates instead of every open request in the city.
/// </summary>
public sealed class OpenRequestIndex
{
    public const double CellMeters = 250;
    const double MetersPerDegLat = 111_320;

    readonly Dictionary<(string Type, int X, int Y), Dictionary<string, ServiceRequest>> _cells = new();
    readonly Dictionary<(string Type, string Address), Dictionary<string, ServiceRequest>> _byAddress = new();
    readonly Dictionary<string, ServiceRequest> _open = new();

    public int Count => _open.Count;

    static (int, int) Cell(double lat, double lon)
    {
        // longitude degrees shrink with latitude; use the request's own latitude for the scale
        double mPerDegLon = MetersPerDegLat * Math.Cos(lat * Math.PI / 180);
        return ((int)Math.Floor(lon * mPerDegLon / CellMeters), (int)Math.Floor(lat * MetersPerDegLat / CellMeters));
    }

    public void Add(ServiceRequest r)
    {
        if (!_open.TryAdd(r.Id, r)) return;
        if (r.HasLocation)
        {
            var (x, y) = Cell(r.Lat!.Value, r.Lon!.Value);
            Bucket(_cells, (r.Type, x, y))[r.Id] = r;
        }
        if (Addresses.Normalize(r.Address) is { } a) Bucket(_byAddress, (r.Type, a))[r.Id] = r;
    }

    public bool Remove(string id)
    {
        if (!_open.Remove(id, out var r)) return false;
        if (r.HasLocation)
        {
            var (x, y) = Cell(r.Lat!.Value, r.Lon!.Value);
            if (_cells.TryGetValue((r.Type, x, y), out var b)) b.Remove(id);
        }
        if (Addresses.Normalize(r.Address) is { } a && _byAddress.TryGetValue((r.Type, a), out var ab)) ab.Remove(id);
        return true;
    }

    /// <summary>Open requests of the same type that could be within <paramref name="radiusMeters"/> or at the same address.</summary>
    public IEnumerable<ServiceRequest> Candidates(ServiceRequest r, double radiusMeters)
    {
        var seen = new HashSet<string>();
        if (Addresses.Normalize(r.Address) is { } a && _byAddress.TryGetValue((r.Type, a), out var ab))
            foreach (var c in ab.Values) if (seen.Add(c.Id)) yield return c;
        if (!r.HasLocation) yield break;
        var (x, y) = Cell(r.Lat!.Value, r.Lon!.Value);
        int k = (int)Math.Ceiling(radiusMeters / CellMeters);
        for (int dx = -k; dx <= k; dx++)
        for (int dy = -k; dy <= k; dy++)
            if (_cells.TryGetValue((r.Type, x + dx, y + dy), out var b))
                foreach (var c in b.Values) if (seen.Add(c.Id)) yield return c;
    }

    static Dictionary<string, ServiceRequest> Bucket<TKey>(Dictionary<TKey, Dictionary<string, ServiceRequest>> d, TKey key)
        where TKey : notnull
    {
        if (!d.TryGetValue(key, out var b)) d[key] = b = new Dictionary<string, ServiceRequest>();
        return b;
    }
}
