using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Watcher.Server.Tests;

public partial class ReportFactsTests
{
    [Theory]
    [InlineData("docs.google.com/document/d/SECRET/edit?token=SECRET", "docs.google.com", "/document/d/{id}/edit")]
    [InlineData("https://www.youtube.com/watch?v=SECRET", "youtube.com", "/watch")]
    [InlineData("https://company.test/ru/CRM/orders/123?person=SECRET", "company.test", "/crm/orders/{id}")]
    [InlineData("https://company.test/crm/clients", "company.test", "/crm/clients")]
    [InlineData("https://company.test/catalog/products", "company.test", "/catalog/products")]
    [InlineData("company.test/SECRET/reports", "company.test", "/{id}/{...}")]
    [InlineData("company.test/reports", "company.test", "/reports")]
    [InlineData("company.test/", "company.test", "/")]
    [InlineData("company.test/crm/orders/view/SECRET", "company.test", "/crm/orders/view/{...}")]
    [InlineData("company.test:8443/tasks/123", "company.test:8443", "/tasks/{id}")]
    [InlineData("пример.рф/новости/SECRET", "пример.рф", "/{id}/{...}")]
    [InlineData("company.test/invite/SECRET#x", "company.test", "/{id}/{...}")]
    [InlineData("company.test/%252f", "company.test", null)]
    [InlineData("company.test/x%40example.org", "company.test", null)]
    [InlineData("company.test/../search", "company.test", null)]
    [InlineData("company.test.evil.test/watch", "company.test", null)]
    [InlineData("https://foo@company.test/watch", "company.test", null)]
    public void RouteTemplate(string url, string host, string? expected)
    {
        Assert.Equal(expected, ActivityPage.Classify(url, host, "path"));
        Assert.True(ActivityPage.Allowed(host, expected, "path"));
        Assert.Null(ActivityPage.Classify(url, host, "domain"));
        Assert.Null(ActivityPage.Classify(url, host, "category"));
    }

    [Fact]
    public void RouteValidationRejectsUnknownTextAndParameters()
    {
        foreach (var value in new[] { "/crm/orders/123", "/Alice", "/crm?token=x", "/{id}/orders", "//", "/crm/orders/view/edit", "tasks" })
            Assert.False(ActivityPage.Allowed("company.test", value, "path"));
        Assert.False(ActivityPage.Allowed(null, "/orders", "path"));
        Assert.False(ActivityPage.Allowed("company.test", "/orders", "domain"));
    }

    [Fact]
    public void PathBreakdownClipsWorkHoursAndSeparatesUsers()
    {
        var day = new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);
        ReportActivity[] intervals = [
            new("pc", "alice", "chrome", day.AddHours(9).AddSeconds(-15), 30, Site: "portal.test", WithoutVideo: true, Page: "/reports"),
            new("pc", "alice", "chrome", day.AddHours(12), 10, Site: "portal.test"),
            new("pc", "alice", "chrome", day.AddHours(19), 60, Site: "portal.test", WithoutVideo: true, Page: "/crm/orders"),
            new("pc", "bob", "chrome", day.AddHours(10), 50, Site: "portal.test", WithoutVideo: true, Page: "/crm/clients")
        ];
        var facts = ReportFacts.Compute([], intervals, day, day.AddDays(1), TimeSpan.Zero, new AppKinds.Map(null));
        var site = Assert.Single(ReportFacts.Aggregate(facts, true, "alice").Subjects);
        Assert.Equal(25, site.Seconds);
        Assert.Collection(site.Paths!,
            row => Assert.Equal(new SitePathUsage("/reports", 15), row),
            row => Assert.Equal(new SitePathUsage(null, 10), row));
    }

    [Fact]
    public async Task DomainBreakdownPreservesScopeAndTotals()
    {
        var a = await ActivityStation("path-test");
        using var agent = a.Client;
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id FROM agent_credentials WHERE host_id=$id";
        cmd.Parameters.AddWithValue("$id", a.Host);
        _db.ConfirmActivity((long)cmd.ExecuteScalar()!, a.Batch.PolicyRevision, DateTime.UtcNow.AddMinutes(2));
        var cfg = new { config = new { siteDetail = "path" } };
        (await _admin.PutAsJsonAsync($"/api/fleet/{a.Host}/config", cfg)).EnsureSuccessStatusCode();
        var start = a.Batch.StartUtc;
        string?[] paths = ["/crm/orders", "/crm/clients", "/crm/orders", null];
        var batch = a.Batch with
        {
            PolicyRevision = _db.GetEffectiveConfig("path-test")!.PolicyRevision,
            Intervals = paths.Select((path, i) => new ActivityInterval(start.AddSeconds(10 * i),
                start.AddSeconds(10 * (i + 1)), "chrome", null, "company.test", path)).ToArray()
        };
        (await agent.PostAsJsonAsync("/api/activity", batch)).EnsureSuccessStatusCode();
        _service.RunOnce();
        Assert.Empty(_db.LoadReportFacts(Day, Day, [], null, null, null).Subjects);
        var facts = _db.LoadReportFacts(Day, Day, [a.Group], null, null, null);
        var domain = Assert.Single(ReportFacts.Aggregate(facts, false).Subjects);
        Assert.Equal("company.test", domain.Subject);
        Assert.Equal(1, domain.Variants);
        Assert.Equal(40, domain.Seconds);
        Assert.Equal(3, domain.Paths!.Count);
        Assert.Equal(20, domain.Paths.Single(p => p.Path == "/crm/orders").Seconds);
        Assert.Equal(10, domain.Paths.Single(p => p.Path is null).Seconds);
        Assert.Equal(domain.Seconds, domain.Paths.Sum(p => p.Seconds));
        Assert.Empty(ReportFacts.Aggregate(facts, false, "other-user").Subjects);
        var page = await _admin.GetFromJsonAsync<JsonElement>($"/api/reports/activity?from={Day}&to={Day}&host=path-test");
        Assert.Equal(3, page.GetProperty("subjects")[0].GetProperty("paths").GetArrayLength());
        Assert.True(_db.DeleteActivity(a.Host, batch.BatchId));
        _service.RunOnce();
        Assert.Empty(_db.LoadReportFacts(Day, Day, [a.Group], null, null, null).Subjects);
    }

    [Theory]
    [InlineData("{\"inputCounters\":true,\"inputCounters\":false}")]
    [InlineData("{\"inputCounters\":1}")]
    [InlineData("{\"inputSummary\":true,\"inputSummary\":false}")]
    [InlineData("{\"inputSummary\":1}")]
    [InlineData("{\"siteDetail\":\"url\"}")]
    [InlineData("{\"siteDetail\":\"category\"}")]
    [InlineData("{\"siteDetail\":null}")]
    public void RejectUnsafeOptions(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.NotNull(AgentConfigValidation.Validate(doc.RootElement));
    }

    [Fact]
    public async Task ThousandUrlsYieldOneSiteHintAndOneTemplate()
    {
        var a = await ActivityStation("portal");
        using var agent = a.Client;
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id FROM agent_credentials WHERE host_id=$id";
        cmd.Parameters.AddWithValue("$id", a.Host);
        _db.ConfirmActivity((long)cmd.ExecuteScalar()!, a.Batch.PolicyRevision, DateTime.UtcNow.AddMinutes(2));
        var cfg = new { config = new { siteDetail = "path" } };
        (await _admin.PutAsJsonAsync($"/api/fleet/{a.Host}/config", cfg)).EnsureSuccessStatusCode();
        long revision = _db.GetEffectiveConfig("portal")!.PolicyRevision;
        const string site = "portal.example";
        for (int n = 0; n < 10; n++)
        {
            var start = a.Batch.StartUtc.AddMinutes(n);
            var intervals = Enumerable.Range(0, 100).Select(i =>
            {
                string address = $"https://{site}/tasks/SECRET-{n}-{i}?token=SECRET#fragment";
                var page = ActivityPage.Classify(address, site, "path");
                return new ActivityInterval(start.AddMilliseconds(i * 500), start.AddMilliseconds((i + 1) * 500),
                    "chrome", $"Portal {n * 100 + i}", site, page);
            }).ToArray();
            var batch = a.Batch with
            {
                BatchId = Guid.NewGuid(),
                StartUtc = start,
                EndUtc = start.AddSeconds(50),
                PolicyRevision = revision,
                Intervals = intervals
            };
            Assert.DoesNotContain("SECRET", JsonSerializer.Serialize(batch));
            (await agent.PostAsJsonAsync("/api/activity", batch)).EnsureSuccessStatusCode();
        }
        Assert.Equal(site, Assert.Single(_db.KnownForHosts(["portal"]).Sites));
        cmd.CommandText = """
            SELECT COUNT(*) FROM activity_intervals i JOIN activity_batches b ON i.batch=b.id
            WHERE b.host_id=$id AND i.page='/tasks/{id}' AND i.site='portal.example'
            """;
        Assert.Equal(1000L, (long)cmd.ExecuteScalar()!);
    }

    [Fact]
    public async Task DetailPolicyAndSourceAreScoped()
    {
        var a = await ActivityStation("details");
        using var agent = a.Client;
        var batch = a.Batch with { Input = new(20000, 24000, 1000), Counters = new(17, 0, 200) };
        Assert.False((batch with { Counters = new(-1, 0, 0) }).Valid());
        Assert.False((batch with { Counters = new(0, 0, 45001) }).Valid());
        Assert.NotEqual(HttpStatusCode.OK, (await agent.PostAsJsonAsync("/api/activity",
            a.Batch with { Counters = batch.Counters })).StatusCode);
        batch.Intervals[1] = batch.Intervals[1] with { Site = "youtube.com", Page = "/watch" };
        async Task<HttpStatusCode> Send(ActivityBatch b) =>
            (await agent.PostAsJsonAsync("/api/activity", b)).StatusCode;
        Assert.False((batch with { Input = new(45001, 0, 0) }).Valid());
        Assert.NotEqual(HttpStatusCode.OK, await Send(batch));
        Assert.NotEqual(HttpStatusCode.OK, await Send(batch with { Input = null }));
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id FROM agent_credentials WHERE host_id=$id";
        cmd.Parameters.AddWithValue("$id", a.Host);
        _db.ConfirmActivity((long)cmd.ExecuteScalar()!, batch.PolicyRevision, DateTime.UtcNow.AddMinutes(2));
        var cfg = new { config = new { inputSummary = true, inputCounters = true, siteDetail = "path" } };
        (await _admin.PutAsJsonAsync($"/api/fleet/{a.Host}/config", cfg)).EnsureSuccessStatusCode();
        batch = batch with { PolicyRevision = _db.GetEffectiveConfig("details")!.PolicyRevision };
        Assert.Equal(HttpStatusCode.OK, await Send(batch));
        Assert.Equal(HttpStatusCode.OK, await Send(batch));
        Assert.Equal(HttpStatusCode.Conflict, await Send(batch with { Input = new(19000, 25000, 1000) }));
        var from = batch.StartUtc;
        var to = batch.EndUtc;
        Assert.Empty(_db.ReportSource(from, to, false, [], null, null, null, null, 50, null, true).Rows);
        var row = Assert.Single(_db.ReportSource(from, to, false, [a.Group], null, null, null, null, 50, null, true).Rows);
        Assert.Equal(20000L, row.RecentMs);
        Assert.Equal(17L, row.MouseClicks);
        Assert.Equal(0L, row.KeyPresses);
        Assert.Equal(200L, row.MouseMoveMs);
        Assert.Null(row.Process);
        var page = await _admin.GetFromJsonAsync<JsonElement>($"/api/reports/source?from={Day}&to={Day}&kind=input");
        Assert.Equal(17, page.GetProperty("items")[0].GetProperty("input").GetProperty("mouseClicks").GetInt32());
        Assert.Equal(24000, page.GetProperty("items")[0].GetProperty("input").GetProperty("idleMs").GetInt32());
        var windows = _db.ReportSource(from, to, true, [a.Group], null, null, null, "chrome", 50, null);
        Assert.Equal("/watch", Assert.Single(windows.Rows).Page);
        Assert.True(_db.DeleteActivity(a.Host, batch.BatchId));
        var independent = batch with { BatchId = Guid.NewGuid(), Input = null };
        Assert.Equal(HttpStatusCode.OK, await Send(independent));
        var only = Assert.Single(_db.ReportSource(from, to, false, [a.Group], null, null, null, null, 50, null, true).Rows);
        Assert.Null(only.RecentMs);
        Assert.Equal(17L, only.MouseClicks);
        Assert.True(_db.DeleteActivity(a.Host, independent.BatchId));
        Assert.Empty(_db.ReportSource(from, to, false, [a.Group], null, null, null, null, 50, null, true).Rows);
    }
}
