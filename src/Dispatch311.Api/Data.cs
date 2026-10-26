using Microsoft.EntityFrameworkCore;

namespace Dispatch311.Api;

public sealed class RequestRow
{
    public required string Id { get; set; }
    public required string Type { get; set; }
    public DateTime Created { get; set; }
    public double? Lat { get; set; }
    public double? Lon { get; set; }
    public string? Address { get; set; }
    public string? AddressKey { get; set; }           // normalized address, indexed for same-address lookups
    public DateTime? Closed { get; set; }
    public string? ParentId { get; set; }             // set when merged into an open request
    public string? SuggestedParentId { get; set; }    // a likely duplicate waiting for the dispatcher
    public string? MergeMode { get; set; }            // "auto" or "confirmed", for audit
}

public sealed class DispatchDb(DbContextOptions<DispatchDb> options) : DbContext(options)
{
    public DbSet<RequestRow> Requests => Set<RequestRow>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        var r = b.Entity<RequestRow>();
        r.HasKey(x => x.Id);
        r.HasIndex(x => new { x.Type, x.Closed, x.ParentId, x.Created });
        r.HasIndex(x => new { x.Type, x.AddressKey });
        r.HasIndex(x => x.ParentId);
    }
}
