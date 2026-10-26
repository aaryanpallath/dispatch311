using System.Threading.RateLimiting;
using Dispatch311.Api;
using Dispatch311.Core;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddDbContext<DispatchDb>(o =>
    o.UseSqlite(builder.Configuration.GetConnectionString("Dispatch") ?? "Data Source=dispatch311.db"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp =>
{
    var path = builder.Configuration["Dispatch:PolicyPath"] ?? Path.Combine(AppContext.BaseDirectory, "policy.json");
    return DuplicatePolicy.FromJson(File.ReadAllText(path));
});
builder.Services.AddSingleton<IntakeService>();
// public intake: 30 submissions per minute per client address
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("intake", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = builder.Configuration.GetValue("Dispatch:IntakePerMinute", 30), Window = TimeSpan.FromMinutes(1),
        }));
});
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
    p.WithOrigins(builder.Configuration["Dispatch:WebOrigin"] ?? "http://localhost:4200")
     .WithHeaders("Content-Type", DispatcherKeyFilter.Header).WithMethods("GET", "POST")));

var app = builder.Build();
using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<DispatchDb>().Database.EnsureCreated();
app.UseCors();
app.UseRateLimiter();

var api = app.MapGroup("/api");
var dispatcher = api.MapGroup("").AddEndpointFilter<DispatcherKeyFilter>();

api.MapGet("/policy", (DuplicatePolicy p) => p.Types
    .OrderBy(kv => kv.Key)
    .Select(kv => new { type = kv.Key, mode = kv.Value.Mode.ToString().ToLowerInvariant(), kv.Value.RadiusMeters, kv.Value.WindowHours }));

api.MapPost("/requests", async (NewRequest body, IntakeService intake, DispatchDb db) =>
{
    var problems = body.Validate();
    if (problems.Count > 0) return Results.ValidationProblem(problems);
    var result = await intake.SubmitAsync(db, body);
    return Results.Created($"/api/requests/{result.Id}", result);
}).RequireRateLimiting("intake");

dispatcher.MapGet("/requests/{id}", async (string id, DispatchDb db) =>
{
    var row = await db.Requests.FindAsync(id);
    if (row is null) return Results.NotFound();
    var children = await db.Requests.Where(r => r.ParentId == id).OrderBy(r => r.Created).ToListAsync();
    return Results.Ok(new { request = RequestView.From(row), duplicates = children.Select(RequestView.From) });
});

dispatcher.MapGet("/queue", async (string? type, DispatchDb db) =>
{
    var open = db.Requests.Where(r => r.Closed == null && r.ParentId == null);
    if (!string.IsNullOrWhiteSpace(type)) open = open.Where(r => r.Type == type);
    var rows = await open
        .Select(r => new
        {
            Row = r,
            Duplicates = db.Requests.Count(c => c.ParentId == r.Id),
        })
        .OrderByDescending(x => x.Duplicates).ThenBy(x => x.Row.Created)
        .Take(200)
        .ToListAsync();
    return Results.Ok(rows.Select(x => new { request = RequestView.From(x.Row), duplicates = x.Duplicates }));
});

dispatcher.MapPost("/requests/{id}/confirm", (string id, IntakeService intake, DispatchDb db) => intake.ConfirmAsync(db, id));
dispatcher.MapPost("/requests/{id}/reject", (string id, IntakeService intake, DispatchDb db) => intake.RejectAsync(db, id));
dispatcher.MapPost("/requests/{id}/unlink", (string id, IntakeService intake, DispatchDb db) => intake.UnlinkAsync(db, id));
dispatcher.MapPost("/requests/{id}/close", (string id, IntakeService intake, DispatchDb db) => intake.CloseAsync(db, id));

app.Run();

public partial class Program;
