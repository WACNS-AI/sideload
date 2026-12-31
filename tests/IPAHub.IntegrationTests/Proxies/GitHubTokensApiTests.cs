using System.Net;
using System.Text;
using Dapper;
using IPAHub.Infrastructure.Http.Proxies;
using IPAHub.IntegrationTests.Admin;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.Proxies;

/// <summary>/api/v1/admin/github-tokens: add with a check, check again, remove, roles, and a token that never leaves
/// encrypted storage.</summary>
public sealed class GitHubTokensApiTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private const string Good = "github_pat_goodabcdefghijklmnopqrstuvwxyz";
    private const string Bad = "github_pat_badabcdefghijklmnopqrstuvwxyz";
    private const string Path = "/github-tokens";

    private sealed class FakeChecker : IGitHubTokenChecker
    {
        public bool Revoked { get; set; }

        public Task<TokenCheck> CheckAsync(string token, CancellationToken ct) =>
            Task.FromResult(token == Good && !Revoked ? new TokenCheck(true, "4999 of 5000 requests left this hour", DateTimeOffset.UtcNow)
                : new TokenCheck(false, "GitHub refused the token (HTTP 401)", DateTimeOffset.UtcNow));
    }

    [MySqlFact]
    public async Task Owner_adds_checks_and_removes_a_token_that_is_never_shown()
    {
        var checker = new FakeChecker();
        using var root = new HostFactory(db);
        using var factory = root.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IGitHubTokenChecker>(checker)));
        using var owner = Client(factory, "olivia", "Owner");
        using var auditor = Client(factory, "adam", "Auditor");
        var exits = factory.Services.GetRequiredService<OutboundExits>();
        Task<bool> Used() => exits.AppliesToAsync(OutboundExits.GitHubHost, CancellationToken.None);

        Assert.False(await Used());
        Assert.Equal(HttpStatusCode.Forbidden, (await auditor.PostJson(Path, new { name = "a", token = Good, reason = "add it" })).StatusCode);
        foreach (var body in new[]
                 {
                     new { name = "a", token = Bad, reason = "add it" }, new { name = "a", token = "nonsense", reason = "add it" },
                     new { name = "", token = Good, reason = "add it" }, new { name = "a", token = Good, reason = "" }, new { name = "a", token = Good, reason = "x " + Good },
                 })
        {
            var refused = await owner.PostJson(Path, body);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.DoesNotContain(Good, await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        var created = await owner.PostJson(Path, new { name = "public read", token = Good, reason = "add it" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.JsonAsync(HttpStatusCode.Created)).GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostJson(Path, new { name = "again", token = Good, reason = "add it" })).StatusCode);
        Assert.True(await Used());

        var list = await (await auditor.Get(Path)).Content.ReadAsStringAsync();
        Assert.Contains("public read", list, StringComparison.Ordinal);
        Assert.DoesNotContain(Good, list, StringComparison.Ordinal);
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        Assert.DoesNotContain(Good, Encoding.Latin1.GetString((await c.ExecuteScalarAsync<byte[]>("SELECT TokenCiphertext FROM GitHubTokens"))!), StringComparison.Ordinal);

        // A token GitHub no longer accepts stays listed and is not used.
        checker.Revoked = true;
        var check = await (await owner.PostJson($"{Path}/{id}/check", new { reason = "still good" })).JsonAsync(HttpStatusCode.OK);
        Assert.False(check.GetProperty("checkOk").GetBoolean());
        Assert.False(await Used());

        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"{Base}{Path}/{id}?reason=not%20needed")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.DeleteAsync($"{Base}{Path}/{id}?reason=not%20needed")).StatusCode);
        var audit = string.Concat(await c.QueryAsync<string>("SELECT CONCAT_WS(' ', Action, Reason, BeforeJson, AfterJson) FROM AuditLogs WHERE TargetType = 'GitHubToken'"));
        Assert.Contains("github-token.add", audit, StringComparison.Ordinal);
        Assert.Contains("github-token.remove", audit, StringComparison.Ordinal);
        Assert.DoesNotContain(Good, audit, StringComparison.Ordinal);
    }
}
