using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dispatch311.Api;
using Dispatch311.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dispatch311.Tests;

sealed class FakeClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
}

public sealed class ApiTests : IDisposable
{
    // a named shared-cache in-memory database lives as long as one connection to it stays open
    static string NewDb() => $"Data Source=file:dispatch-{Guid.NewGuid():N}?mode=memory&cache=shared";
    readonly string _db = NewDb();
    readonly SqliteConnection _conn;
    readonly FakeClock _clock = new(new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero));
    readonly WebApplicationFactory<Program> _factory;
    readonly HttpClient _http;
    readonly string _policyPath = Path.GetTempFileName();

    public ApiTests()
    {
        _conn = new SqliteConnection(_db);
        _conn.Open();
        var policy = new DuplicatePolicy();
        policy.Types["Street Light Out Complaint"] = new PolicyEntry(DuplicateMode.Auto, 30, 72, 0.95, 0.5, 100);
        policy.Types["Pothole in Street Complaint"] = new PolicyEntry(DuplicateMode.Suggest, 30, 72, 0.6, 0.6, 100);
        File.WriteAllText(_policyPath, policy.ToJson());
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Dispatch:PolicyPath", _policyPath);
            b.UseSetting("ConnectionStrings:Dispatch", _db);
            b.UseSetting("Dispatch:DispatcherKey", Key);
            b.UseSetting("Dispatch:IntakePerMinute", "1000");
            b.ConfigureServices(s =>
            {
                s.RemoveAll<TimeProvider>();
                s.AddSingleton<TimeProvider>(_clock);
            });
        });
        _http = _factory.CreateClient();
        _http.DefaultRequestHeaders.Add("X-Dispatcher-Key", Key);
    }

    const string Key = "test-dispatcher-key-0123456789";

    public void Dispose()
    {
        _http.Dispose();
        _factory.Dispose();
        _conn.Dispose();
        File.Delete(_policyPath);
    }

    async Task<JsonElement> Submit(string type, double lat, double lon, string? address = null)
    {
        var resp = await _http.PostAsJsonAsync("/api/requests", new { type, lat, lon, address });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    const double Lat = 41.8781, Lon = -87.6298, North10m = 10 / 111_320.0;

    [Fact]
    public async Task Auto_type_is_merged_and_closing_the_parent_closes_duplicates()
    {
        var first = await Submit("Street Light Out Complaint", Lat, Lon);
        Assert.Equal("new", first.GetProperty("decision").GetString());
        _clock.Now = _clock.Now.AddHours(2);
        var second = await Submit("Street Light Out Complaint", Lat + North10m, Lon);
        Assert.Equal("merged", second.GetProperty("decision").GetString());
        var parentId = first.GetProperty("id").GetString()!;
        Assert.Equal(parentId, second.GetProperty("parentId").GetString());
        Assert.InRange(second.GetProperty("distanceMeters").GetDouble(), 9, 11);

        var queue = await _http.GetFromJsonAsync<JsonElement>("/api/queue");
        Assert.Equal(1, queue.GetArrayLength());                         // the duplicate is not a separate job
        Assert.Equal(1, queue[0].GetProperty("duplicates").GetInt32());

        var close = await _http.PostAsync($"/api/requests/{parentId}/close", null);
        Assert.Equal(2, (await close.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("closed").GetInt32());
        var child = await _http.GetFromJsonAsync<JsonElement>($"/api/requests/{second.GetProperty("id").GetString()}");
        Assert.Equal("closed", child.GetProperty("request").GetProperty("status").GetString());
        Assert.EndsWith("Z", child.GetProperty("request").GetProperty("created").GetString());   // UTC, not local
    }

    [Fact]
    public async Task Requests_outside_the_rule_stay_separate()
    {
        await Submit("Street Light Out Complaint", Lat, Lon);
        Assert.Equal("new", (await Submit("Street Light Out Complaint", Lat + 5 * North10m, Lon)).GetProperty("decision").GetString());
        Assert.Equal("new", (await Submit("Graffiti Removal Request", Lat, Lon)).GetProperty("decision").GetString());   // not in policy
        _clock.Now = _clock.Now.AddHours(80);                                                                              // past the window
        Assert.Equal("new", (await Submit("Street Light Out Complaint", Lat, Lon)).GetProperty("decision").GetString());
    }

    [Fact]
    public async Task Suggestion_waits_for_the_dispatcher()
    {
        var first = await Submit("Pothole in Street Complaint", Lat, Lon);
        var second = await Submit("Pothole in Street Complaint", Lat + North10m, Lon);
        Assert.Equal("suggested", second.GetProperty("decision").GetString());
        var id = second.GetProperty("id").GetString();
        var queue = await _http.GetFromJsonAsync<JsonElement>("/api/queue");
        Assert.Equal(2, queue.GetArrayLength());                         // still its own job until confirmed

        var confirm = await _http.PostAsync($"/api/requests/{id}/confirm", null);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        var row = await confirm.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(first.GetProperty("id").GetString(), row.GetProperty("parentId").GetString());
        Assert.Equal("confirmed", row.GetProperty("mergeMode").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await _http.PostAsync($"/api/requests/{id}/confirm", null)).StatusCode);

        var unlink = await _http.PostAsync($"/api/requests/{id}/unlink", null);
        Assert.Equal(HttpStatusCode.OK, unlink.StatusCode);
        Assert.Equal(2, (await _http.GetFromJsonAsync<JsonElement>("/api/queue")).GetArrayLength());
    }

    [Fact]
    public async Task Confirming_a_suggestion_for_a_closed_request_is_refused()
    {
        var first = await Submit("Pothole in Street Complaint", Lat, Lon);
        var second = await Submit("Pothole in Street Complaint", Lat, Lon);
        await _http.PostAsync($"/api/requests/{first.GetProperty("id").GetString()}/close", null);
        var resp = await _http.PostAsync($"/api/requests/{second.GetProperty("id").GetString()}/confirm", null);
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
    }

    [Fact]
    public async Task Same_address_matches_without_coordinates()
    {
        await Submit("Street Light Out Complaint", Lat, Lon, "100 W Madison St");
        var resp = await _http.PostAsJsonAsync("/api/requests", new { type = "Street Light Out Complaint", address = "100 w madison st" });
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("merged", body.GetProperty("decision").GetString());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"type\":\"Pothole in Street Complaint\"}")]
    [InlineData("{\"type\":\"Pothole in Street Complaint\",\"lat\":41.8}")]
    [InlineData("{\"type\":\"Pothole in Street Complaint\",\"lat\":91,\"lon\":0}")]
    public async Task Invalid_requests_are_rejected(string json)
    {
        var resp = await _http.PostAsync("/api/requests", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Dispatcher_endpoints_require_the_key_but_intake_is_public()
    {
        using var anon = _factory.CreateClient();
        var created = await anon.PostAsJsonAsync("/api/requests", new { type = "Street Light Out Complaint", lat = Lat, lon = Lon });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/queue")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync($"/api/requests/{id}")).StatusCode);
        foreach (var action in new[] { "confirm", "reject", "unlink", "close" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync($"/api/requests/{id}/{action}", null)).StatusCode);
        anon.DefaultRequestHeaders.Add("X-Dispatcher-Key", "wrong-key-wrong-key-wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync($"/api/requests/{id}/close", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.PostAsync($"/api/requests/{id}/close", null)).StatusCode);
    }

    [Fact]
    public async Task Dispatcher_endpoints_fail_closed_without_a_configured_key()
    {
        using var noKey = _factory.WithWebHostBuilder(b => b.UseSetting("Dispatch:DispatcherKey", ""));
        using var client = noKey.CreateClient();
        client.DefaultRequestHeaders.Add("X-Dispatcher-Key", "");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/queue")).StatusCode);
    }

    [Fact]
    public async Task Intake_is_rate_limited()
    {
        using var limited = _factory.WithWebHostBuilder(b => b.UseSetting("Dispatch:IntakePerMinute", "3"));
        using var client = limited.CreateClient();
        var codes = new List<HttpStatusCode>();
        for (int i = 0; i < 5; i++)
            codes.Add((await client.PostAsJsonAsync("/api/requests", new { type = "Graffiti Removal Request", lat = Lat, lon = Lon })).StatusCode);
        Assert.Equal(3, codes.Count(c => c == HttpStatusCode.Created));
        Assert.Equal(2, codes.Count(c => c == HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task Anonymous_load_is_capped_but_never_blocks_dispatchers()
    {
        using var capped = _factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Dispatch:PerClientPerMinute", "2");
            b.UseSetting("Dispatch:AnonymousPerMinute", "1000");
        });
        using var anon = capped.CreateClient();
        var codes = new List<HttpStatusCode>();
        for (int i = 0; i < 4; i++) codes.Add((await anon.GetAsync("/api/policy")).StatusCode);
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests], codes);

        using var dispatcher = capped.CreateClient();          // same client address, but with the key
        dispatcher.DefaultRequestHeaders.Add("X-Dispatcher-Key", Key);
        for (int i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.OK, (await dispatcher.GetAsync("/api/queue")).StatusCode);
    }

    [Fact]
    public async Task Total_anonymous_budget_backs_up_the_per_client_limit()
    {
        using var capped = _factory.WithWebHostBuilder(b => b.UseSetting("Dispatch:AnonymousPerMinute", "3"));
        using var anon = capped.CreateClient();
        var codes = new List<HttpStatusCode>();
        for (int i = 0; i < 4; i++) codes.Add((await anon.GetAsync("/api/policy")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, codes[3]);
    }

    [Fact]
    public async Task Unknown_ids_return_404()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/api/requests/SR-9999999")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsync("/api/requests/SR-9999999/close", null)).StatusCode);
    }

    [Fact]
    public async Task Concurrent_reports_of_one_problem_create_one_job()
    {
        var tasks = Enumerable.Range(0, 20).Select(_ => Submit("Street Light Out Complaint", Lat, Lon)).ToArray();
        var results = await Task.WhenAll(tasks);
        Assert.Equal(1, results.Count(r => r.GetProperty("decision").GetString() == "new"));
        Assert.Equal(20, results.Select(r => r.GetProperty("id").GetString()).Distinct().Count());
    }
}
