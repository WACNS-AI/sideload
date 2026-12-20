using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Contracts;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using static IPAHub.IntegrationTests.UnlistedAcceptance.Acceptance;

namespace IPAHub.IntegrationTests.UnlistedAcceptance;

/// <summary>
/// What changes a private feed at once (design sections 5 to 7): rotation, revoke, the rights rule (rights, quarantine),
/// takedowns, and the request budgets. Each fact builds its own acceptance world (its own marker and sources) in the
/// class's database and its own host, so the facts hold in any order.
/// </summary>
[Collection(PublicApiCollection.Name)]
public sealed class UnlistedFeedScenarioTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static async Task<HttpResponseMessage> PatchAsync(HttpClient c, long id, object body) =>
        await c.PatchAsJsonAsync($"{AdminBase}/sources/{id}", body);

    private static async Task<JsonElement> OkJsonAsync(HttpResponseMessage r, string what)
    {
        using (r)
        {
            var body = await r.Content.ReadAsStringAsync();
            Assert.True(r.StatusCode == HttpStatusCode.OK, $"{what}: expected 200, got {(int)r.StatusCode}: {Clip(body)}");
            return JsonDocument.Parse(body).RootElement.Clone();
        }
    }

    private static async Task<Dictionary<string, JsonElement>> FeedAsync(HttpClient client, string token, string installer = InstallerKeys.AltStore)
    {
        using var r = await client.GetAsync(FeedPath(token, installer));
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == HttpStatusCode.OK, $"private feed {installer}: expected 200, got {(int)r.StatusCode}: {Clip(body)}");
        AssertPrivateHeaders($"private feed {installer}", r);
        return FeedEntries(installer, JsonDocument.Parse(body).RootElement);
    }

    [MySqlFact]
    public async Task Rotation_and_revoke_kill_the_old_url_on_the_next_request()
    {
        var w = await MarkerWorld.SeedAsync(db);
        using var host = new HostFactory(db);
        var logs = new LogCapture();
        using var factory = Acceptance.Host(host, logs);
        using var client = Anonymous(factory);
        using var owner = As(factory, "owner", "Owner");
        using var operatorClient = As(factory, "op", "Operator");
        var baseline = await MarkerSweepTests.NotFoundAsync(client, FeedPath(RandomToken(), InstallerKeys.AltStore), "a random token");

        var first = await IssueTokenAsync(owner, w.U, expectRotated: false);
        Assert.Equal(3, (await FeedAsync(client, first.Token)).Count);

        // Rotation: the old URL is dead when the call returns, the new one works.
        var second = await IssueTokenAsync(owner, w.U, expectRotated: true);
        Assert.NotEqual(first.Token, second.Token);
        foreach (var installer in InstallerKeys.All)
        {
            var (body, headers) = await MarkerSweepTests.NotFoundAsync(client, FeedPath(first.Token, installer), $"the rotated-away token ({installer})");
            Assert.Equal(baseline.Body, body);
            Assert.Equal(baseline.Headers, headers);
        }

        Assert.Equal(3, (await FeedAsync(client, second.Token, InstallerKeys.Feather)).Count);

        // Revoke (Operator): the current URL is dead at once; the source shows no feed; a second revoke is a conflict.
        var revoked = await OkJsonAsync(await operatorClient.PostAsJsonAsync($"{AdminBase}/sources/{w.U}/feed-token/revoke",
            new { reason = "acceptance revoke" }), "revoke");
        Assert.Equal(JsonValueKind.Null, revoked.TryGetProperty("privateFeed", out var pf) ? pf.ValueKind : JsonValueKind.Null);
        var (afterRevoke, afterRevokeHeaders) = await MarkerSweepTests.NotFoundAsync(client, FeedPath(second.Token, InstallerKeys.AltStore), "the revoked token");
        Assert.Equal(baseline.Body, afterRevoke);
        Assert.Equal(baseline.Headers, afterRevokeHeaders);
        using (var again = await operatorClient.PostAsJsonAsync($"{AdminBase}/sources/{w.U}/feed-token/revoke", new { reason = "acceptance revoke" }))
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);

        // The audit trail names every step by prefix only.
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var audit = (await c.QueryAsync<(string Action, string? Before, string? After)>(
            "SELECT Action, BeforeJson, AfterJson FROM AuditLogs WHERE TargetType = 'Source' AND TargetId = @id ORDER BY Id",
            new { id = w.U.ToString(System.Globalization.CultureInfo.InvariantCulture) })).ToList();
        Assert.Equal(["source.feed_token.create", "source.feed_token.rotate", "source.feed_token.revoke"],
            audit.Select(a => a.Action).Where(a => a.StartsWith("source.feed_token.", StringComparison.Ordinal)));
        var secrets = new List<(string, string)>
        {
            ("the first token", first.Token), ("the first token's hash", PrivateFeedToken.Hash(first.Token)),
            ("the second token", second.Token), ("the second token's hash", PrivateFeedToken.Hash(second.Token)),
            ("a feed path", "/private/ihf_"),
        };
        foreach (var (action, before, after) in audit)
            AssertNoLeak($"audit row {action}", (before ?? "") + (after ?? ""), secrets);
        Assert.Contains(audit, a => a.Action == "source.feed_token.rotate" && (a.Before ?? "").Contains(first.Prefix, StringComparison.Ordinal)
                                    && (a.After ?? "").Contains(second.Prefix, StringComparison.Ordinal));
        AssertLogsClean("rotation and revoke", logs, [first.Token, second.Token]);
    }

    [MySqlFact]
    public async Task Rights_quarantine_and_takedown_apply_to_the_feed_at_once()
    {
        var w = await MarkerWorld.SeedAsync(db);
        using var host = new HostFactory(db);
        var logs = new LogCapture();
        using var factory = Acceptance.Host(host, logs);
        using var client = Anonymous(factory);
        using var owner = As(factory, "owner", "Owner");
        using var operatorClient = As(factory, "op", "Operator");
        using var moderator = As(factory, "mo", "Moderator");
        var baseline = await MarkerSweepTests.NotFoundAsync(client, FeedPath(RandomToken(), InstallerKeys.AltStore), "a random token");
        var token = (await IssueTokenAsync(owner, w.U, expectRotated: false)).Token;
        Assert.Equal(3, (await FeedAsync(client, token)).Count);

        // Rights no longer Permitted: the same 404 as any wrong token, at once. Back to Permitted: served again.
        await OkJsonAsync(await PatchAsync(operatorClient, w.U, new { rights = "Unknown", reason = "rights in question" }), "rights Unknown");
        var (unknown, unknownHeaders) = await MarkerSweepTests.NotFoundAsync(client, FeedPath(token, InstallerKeys.AltStore), "rights Unknown");
        Assert.Equal(baseline.Body, unknown);
        Assert.Equal(baseline.Headers, unknownHeaders);
        await OkJsonAsync(await PatchAsync(operatorClient, w.U, new { rights = "Permitted", rightsEvidence = "owner permission", reason = "rights confirmed" }),
            "rights Permitted");
        var restored = await FeedAsync(client, token);
        Assert.Equal(new[] { w.OnlyU.Bundle, w.Shared1.Bundle, w.Shared2.Bundle }.Order(StringComparer.Ordinal), restored.Keys.Order(StringComparer.Ordinal));

        // A takedown of ONLY-U: the feed no longer lists it, the other listings stay.
        await OkJsonAsync(await moderator.PostAsJsonAsync($"{AdminBase}/catalog/moderate",
            new { targetType = "application", targetId = w.OnlyUAppId, action = "takedown", reason = "takedown notice" }), "takedown");
        foreach (var installer in InstallerKeys.All)
        {
            var entries = await FeedAsync(client, token, installer);
            Assert.False(entries.ContainsKey(w.OnlyU.Bundle), $"private feed {installer} still lists the taken-down ONLY-U");
            Assert.True(entries.ContainsKey(w.Shared1.Bundle) && entries.ContainsKey(w.Shared2.Bundle), $"private feed {installer} lost SHARED-1/2");
        }

        // Quarantine: 404 at once.
        await OkJsonAsync(await PatchAsync(operatorClient, w.U, new { trust = "Quarantined", reason = "suspicious" }), "quarantine");
        var (quarantined, quarantinedHeaders) = await MarkerSweepTests.NotFoundAsync(client, FeedPath(token, InstallerKeys.AltStore), "a quarantined source");
        Assert.Equal(baseline.Body, quarantined);
        Assert.Equal(baseline.Headers, quarantinedHeaders);
        AssertLogsClean("rights, takedown and quarantine", logs, [token]);
    }

    [MySqlFact]
    public async Task Failed_lookups_and_the_request_budget_end_in_a_constant_429()
    {
        var w = await MarkerWorld.SeedAsync(db);
        using var host = new HostFactory(db);
        var logs = new LogCapture();

        string token;
        using (var setup = Acceptance.Host(host, logs))
        using (var owner = As(setup, "owner", "Owner"))
            token = (await IssueTokenAsync(owner, w.U, expectRotated: false)).Token;

        // Three failed lookups allowed per window; after that every request of the network is 429, the valid token too.
        using (var factory = Acceptance.Host(host, logs, perMinute: 1000, failuresPerWindow: 3, failureWindowMinutes: 10))
        using (var client = Anonymous(factory))
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(FeedPath(token, InstallerKeys.AltStore))).StatusCode);
            for (var i = 0; i < 3; i++)
                await MarkerSweepTests.NotFoundAsync(client, FeedPath(RandomToken(), InstallerKeys.AltStore), $"bad token {i + 1}");
            await AssertTooManyAsync(client, FeedPath(RandomToken(), InstallerKeys.AltStore), "a bad token past the failure budget");
            await AssertTooManyAsync(client, "/private/ihf_xyz/altstore.json", "a malformed token past the failure budget");
            await AssertTooManyAsync(client, FeedPath(token, InstallerKeys.AltStore), "the valid token past the failure budget");
        }

        // The per-minute request budget.
        using (var factory = Acceptance.Host(host, logs, perMinute: 2, failuresPerWindow: 1000))
        using (var client = Anonymous(factory))
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(FeedPath(token, InstallerKeys.AltStore))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(FeedPath(token, InstallerKeys.ESign))).StatusCode);
            await AssertTooManyAsync(client, FeedPath(token, InstallerKeys.Scarlet), "the valid token past the request budget");
        }

        AssertLogsClean("the request budgets", logs, [token]);
    }

    private static async Task AssertTooManyAsync(HttpClient client, string path, string what)
    {
        using var r = await client.GetAsync(path);
        var body = Encoding.UTF8.GetString(await r.Content.ReadAsByteArrayAsync());
        Assert.True(r.StatusCode == HttpStatusCode.TooManyRequests, $"{what}: expected 429, got {(int)r.StatusCode}: {Clip(body)}");
        Assert.Equal(TooManyBody, body);
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
        Assert.True(r.Headers.RetryAfter is not null, $"{what}: no Retry-After");
        AssertPrivateHeaders(what, r);
    }
}
