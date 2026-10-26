using Dispatch311.Api;
using Dispatch311.Core;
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
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
    p.WithOrigins(builder.Configuration["Dispatch:WebOrigin"] ?? "http://localhost:4200").AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();
using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<DispatchDb>().Database.EnsureCreated();
app.UseCors();

var api = app.MapGroup("/api");

api.MapGet("/policy", (DuplicatePolicy p) => p.Types
    .OrderBy(kv => kv.Key)
    .Select(kv => new { type = kv.Key, mode = kv.Value.Mode.ToString().ToLowerInvariant(), kv.Value.RadiusMeters, kv.Value.WindowHours }));

api.MapPost("/requests", async (NewRequest body, IntakeService intake, DispatchDb db) =>
{
    var problems = body.Validate();
    if (problems.Count > 0) return Results.ValidationProblem(problems);
    var result = await intake.SubmitAsync(db, body);
    return Results.Created($"/api/requests/{result.Id}", result);
});

api.MapGet("/requests/{id}", async (string id, DispatchDb db) =>
{
    var row = await db.Requests.FindAsync(id);
    if (row is null) return Results.NotFound();
    var children = await db.Requests.Where(r => r.ParentId == id).OrderBy(r => r.Created).ToListAsync();
    return Results.Ok(new { request = RequestView.From(row), duplicates = children.Select(RequestView.From) });
});

api.MapGet("/queue", async (string? type, DispatchDb db) =>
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

api.MapPost("/requests/{id}/confirm", (string id, IntakeService intake, DispatchDb db) => intake.ConfirmAsync(db, id));
api.MapPost("/requests/{id}/reject", (string id, IntakeService intake, DispatchDb db) => intake.RejectAsync(db, id));
api.MapPost("/requests/{id}/unlink", (string id, IntakeService intake, DispatchDb db) => intake.UnlinkAsync(db, id));
api.MapPost("/requests/{id}/close", (string id, IntakeService intake, DispatchDb db) => intake.CloseAsync(db, id));

app.Run();

public partial class Program;
