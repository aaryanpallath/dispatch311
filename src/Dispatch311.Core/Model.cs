namespace Dispatch311.Core;

/// <summary>A 311 service request as the intake desk sees it at creation time.</summary>
public sealed record ServiceRequest(
    string Id,
    string Type,
    DateTime Created,
    double? Lat,
    double? Lon,
    string? Address)
{
    public bool HasLocation => Lat is not null && Lon is not null;
}

/// <summary>How close (in space and time) a new request must be to an open one of the same type to be merged.</summary>
public sealed record DuplicateRule(double RadiusMeters, TimeSpan Window);

/// <summary>The open request a new one was matched to.</summary>
public sealed record DuplicateMatch(string ParentId, double? DistanceMeters, TimeSpan Age, bool SameAddress);

public static class Geo
{
    const double EarthRadiusM = 6_371_000;

    public static double DistanceMeters(double lat1, double lon1, double lat2, double lon2)
    {
        double p1 = lat1 * Math.PI / 180, p2 = lat2 * Math.PI / 180;
        double dp = p2 - p1, dl = (lon2 - lon1) * Math.PI / 180;
        double a = Math.Sin(dp / 2) * Math.Sin(dp / 2) + Math.Cos(p1) * Math.Cos(p2) * Math.Sin(dl / 2) * Math.Sin(dl / 2);
        return 2 * EarthRadiusM * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }
}

public static class Addresses
{
    /// <summary>Upper-cases and collapses whitespace so "123  n main st" and "123 N MAIN ST" compare equal.</summary>
    public static string? Normalize(string? address) =>
        string.IsNullOrWhiteSpace(address)
            ? null
            : string.Join(' ', address.ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
