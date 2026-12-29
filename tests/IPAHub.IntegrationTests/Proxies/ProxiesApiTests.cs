using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Http.Proxies;
using IPAHub.IntegrationTests.Admin;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.Proxies;

/// <summary>/api/v1/admin/proxies: import, check, prune and remove, roles, and logins that never leave encrypted storage.</summary>
public sealed class ProxiesApiTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private const string Password = "s3cret-pw";
    private const string Path = "/proxies";

    /// <summary>A proxy works unless its host starts with "bad".</summary>
    private sealed class FakeChecker : IProxyChecker
    {
        public HashSet<string> Broken { get; } = [];
        public TaskCompletionSource? Gate { get; set; }

        public async Task<ProxyCheck> CheckAsync(OutboundProxy proxy, string url, TimeSpan timeout, CancellationToken ct)
        {
            if (Gate is { } gate) await gate.Task.WaitAsync(ct);
            var ok = !proxy.Host.StartsWith("bad", StringComparison.Ordinal) && !Broken.Contains(proxy.Host);
            return new ProxyCheck(ok, ok ? "HTTP 200" : "No connection to the proxy", ok ? 12 : null, DateTimeOffset.UtcNow);
        }
    }

    private sealed record Host(HostFactory Root, WebApplicationFactory<Program> Factory, FakeChecker Checker) : IDisposable
    {
        public HttpClient As(string role) => Client(Factory, "olivia", role);
        public Task Done() => Factory.Services.GetRequiredService<AdminProxyService>().Completion.WaitAsync(TimeSpan.FromSeconds(30));

        public void Dispose()
        {
            Factory.Dispose();
            Root.Dispose();
        }
    }

    private async Task<Host> StartAsync()
    {
        await using (var c = await db.Db.OpenAsync(CancellationToken.None)) await c.ExecuteAsync("DELETE FROM OutboundProxies");
        var checker = new FakeChecker();
        var root = new HostFactory(db);
        return new Host(root, root.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IProxyChecker>(checker))), checker);
    }

    private static object Import(string text) => new { text, defaultScheme = "http", urls = Array.Empty<string>(), reason = "add proxies" };

    private static async Task<JsonElement> PageAsync(HttpClient c)
    {
        var response = await c.Get(Path);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(Password, text, StringComparison.Ordinal);
        return JsonDocument.Parse(text).RootElement;
    }

    private static string[] Labels(JsonElement page) => page.GetProperty("proxies").EnumerateArray().Select(p => p.GetProperty("label").GetString()!).ToArray();

    [MySqlFact]
    public async Task Import_adds_only_working_proxies_and_keeps_logins_encrypted()
    {
        using var host = await StartAsync();
        using var owner = host.As("Owner");

        Assert.Equal(HttpStatusCode.Accepted, (await owner.PostJson(Path + "/import",
            Import($"good.example:8080:joe:{Password}\nbad.example:1\nplain.example:2\nnot a proxy {Password}"))).StatusCode);
        await host.Done();

        var page = await PageAsync(owner);
        Assert.Equal(["http://good.example:8080", "http://plain.example:2"], Labels(page));
        var first = page.GetProperty("proxies")[0];
        Assert.True(first.GetProperty("hasLogin").GetBoolean() && first.GetProperty("loginReadable").GetBoolean() && first.GetProperty("checkOk").GetBoolean());
        var run = page.GetProperty("run");
        Assert.Equal((false, 2, 1), (run.GetProperty("running").GetBoolean(), run.GetProperty("added").GetInt32(), run.GetProperty("notWorking").GetInt32()));
        Assert.Equal(JsonValueKind.Null, run.GetProperty("error").ValueKind);

        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var cipher = await c.ExecuteScalarAsync<byte[]>("SELECT LoginCiphertext FROM OutboundProxies WHERE Host = 'good.example'");
        Assert.DoesNotContain(Password, Encoding.Latin1.GetString(cipher!), StringComparison.Ordinal);
        var stored = await host.Factory.Services.GetRequiredService<OutboundProxyStore>().ListAsync(CancellationToken.None);
        Assert.Equal(Password, stored[0].Proxy!.Password);
        var audit = string.Concat(await c.QueryAsync<string>("SELECT CONCAT_WS(' ', Action, Reason, BeforeJson, AfterJson) FROM AuditLogs WHERE TargetType = 'OutboundProxy'"));
        Assert.Contains("proxy.import", audit, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, audit, StringComparison.Ordinal);

        // The same list again adds nothing.
        await owner.PostJson(Path + "/import", Import($"good.example:8080:joe:{Password}"));
        await host.Done();
        page = await PageAsync(owner);
        Assert.Equal((2, 1), (Labels(page).Length, page.GetProperty("run").GetProperty("known").GetInt32()));
    }

    [MySqlFact]
    public async Task Check_keeps_and_prune_removes_what_stopped_working_and_remove_all_empties_the_list()
    {
        using var host = await StartAsync();
        using var owner = host.As("Owner");
        await owner.PostJson(Path + "/import", Import("a.example:1 b.example:2 c.example:3"));
        await host.Done();
        host.Checker.Broken.Add("b.example");

        Assert.Equal(HttpStatusCode.Accepted, (await owner.PostJson(Path + "/check", new { reason = "check them" })).StatusCode);
        await host.Done();
        var page = await PageAsync(owner);
        Assert.Equal([true, false, true], page.GetProperty("proxies").EnumerateArray().Select(p => p.GetProperty("checkOk").GetBoolean()));

        await owner.PostJson(Path + "/prune", new { reason = "drop broken" });
        await host.Done();
        page = await PageAsync(owner);
        Assert.Equal(["http://a.example:1", "http://c.example:3"], Labels(page));

        var id = page.GetProperty("proxies")[0].GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.DeleteAsync($"{Base}{Path}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"{Base}{Path}/{id}?reason=not%20needed")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.DeleteAsync($"{Base}{Path}/{id}?reason=not%20needed")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"{Base}{Path}?reason=not%20needed")).StatusCode);
        Assert.Empty(Labels(await PageAsync(owner)));
    }

    [MySqlFact]
    public async Task One_run_at_a_time_and_a_stopped_prune_removes_nothing()
    {
        using var host = await StartAsync();
        using var owner = host.As("Owner");
        await owner.PostJson(Path + "/import", Import("a.example:1"));
        await host.Done();
        host.Checker.Broken.Add("a.example");
        host.Checker.Gate = new TaskCompletionSource();

        await owner.PostJson(Path + "/prune", new { reason = "drop broken" });
        Assert.True((await PageAsync(owner)).GetProperty("run").GetProperty("running").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostJson(Path + "/check", new { reason = "check them" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.DeleteAsync($"{Base}{Path}?reason=not%20needed")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostJson(Path + "/stop", new { })).StatusCode);
        await host.Done();

        var page = await PageAsync(owner);
        Assert.True(page.GetProperty("run").GetProperty("stopped").GetBoolean());
        Assert.Equal(["http://a.example:1"], Labels(page));
    }

    [MySqlFact]
    public async Task Everyone_may_read_only_owners_may_change_and_bad_input_is_refused()
    {
        using var host = await StartAsync();
        foreach (var role in new[] { "Operator", "Moderator", "Auditor" })
        {
            using var c = host.As(role);
            await PageAsync(c);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PostJson(Path + "/import", Import("a.example:1"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PostJson(Path + "/stop", new { })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.DeleteAsync($"{Base}{Path}?reason=not%20needed")).StatusCode);
        }

        using var owner = host.As("Owner");
        foreach (var body in new object[]
                 {
                     new { text = "a.example:1", reason = "" },
                     new { text = "", reason = "add proxies" },
                     new { text = "a.example:1", defaultScheme = "ftp", reason = "add proxies" },
                     new { text = "", urls = new[] { "http://lists.example/p.txt" }, reason = "add proxies" },
                 })
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostJson(Path + "/import", body)).StatusCode);
    }
}
