using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Contracts;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using IPAHub.IntegrationTests.Security;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.AdminUnlisted;

/// <summary>The private feed token endpoints (design section 7): create, rotate and revoke, who may call them, and that the
/// token is shown once and stored nowhere but as its hash.</summary>
[Collection(PublicApiCollection.Name)]
public sealed partial class AdminUnlistedFeedTokenTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly AdminUnlistedSeed _seed = new(db);

    private static readonly (string? Hash, string? Prefix, DateTime? CreatedAt) NoToken = (null, null, null);

    [GeneratedRegex("^ihf_[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    private static string Text(long id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private async Task<(string? Hash, string? Prefix, DateTime? CreatedAt)> StoredAsync(long id) =>
        (await _seed.QueryAsync<(string?, string?, DateTime?)>(
            "SELECT FeedTokenHash, FeedTokenPrefix, FeedTokenCreatedAt FROM Sources WHERE Id = @id", new { id })).Single();

    /// <summary>Neither the token nor its hash appears in the source list, the source, the audit trail or the audit table.</summary>
    private async Task AssertNowhereAsync(HttpClient c, long id, params string[] secrets)
    {
        var bodies = new[]
        {
            await (await c.Get("/sources?limit=200")).Content.ReadAsStringAsync(),
            await (await c.Get($"/sources?visibility=Unlisted&limit=200")).Content.ReadAsStringAsync(),
            await (await c.Get($"/sources/{id}")).Content.ReadAsStringAsync(),
            await (await c.Get("/audit?limit=200")).Content.ReadAsStringAsync(),
            await (await c.Get($"/audit?targetType=Source&targetId={Text(id)}")).Content.ReadAsStringAsync(),
        };
        foreach (var secret in secrets)
        {
            foreach (var body in bodies) Assert.DoesNotContain(secret, body, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, await _seed.ScalarAsync<int>(
                "SELECT COUNT(*) FROM AuditLogs WHERE LOCATE(@secret, COALESCE(BeforeJson, '')) > 0 OR LOCATE(@secret, COALESCE(AfterJson, '')) > 0 OR LOCATE(@secret, COALESCE(Reason, '')) > 0",
                new { secret }));
        }
    }

    private static async Task<JsonElement> AuditAsync(HttpClient c, string action, long id)
    {
        var page = await (await c.Get($"/audit?action={action}&targetId={Text(id)}")).JsonAsync(HttpStatusCode.OK);
        return page.GetProperty("items").EnumerateArray().First();
    }

    private static void AssertTokenView(string? json, string prefix)
    {
        Assert.NotNull(json);
        var view = JsonDocument.Parse(json).RootElement;
        Assert.Equal(["prefix", "createdAt"], view.EnumerateObject().Select(p => p.Name).ToList());
        Assert.Equal(prefix, view.GetProperty("prefix").GetString());
    }

    [MySqlFact]
    public async Task The_owner_creates_rotates_and_an_operator_revokes_a_token_shown_once_and_stored_as_its_hash()
    {
        using var factory = new HostFactory(db);
        using var owner = factory.ClientAs("olivia", "Owner");
        using var op = factory.ClientAs("op", "Operator");
        var id = await _seed.SourceAsync(SourceVisibility.Unlisted);

        // Create.
        var response = await owner.PostJson($"/sources/{id}/feed-token", new { reason = "hand it to the publisher" });
        Assert.True(response.Headers.CacheControl?.NoStore, "Cache-Control: no-store");
        Assert.Null(response.Headers.Location);
        var created = await response.JsonAsync(HttpStatusCode.OK);
        var token = created.GetProperty("token").GetString()!;
        Assert.Matches(TokenPattern(), token);
        Assert.Equal(id, created.GetProperty("sourceId").GetInt64());
        Assert.Equal(token[..PrivateFeedToken.PrefixLength], created.GetProperty("prefix").GetString());
        Assert.False(created.GetProperty("rotated").GetBoolean());
        var feeds = created.GetProperty("feeds").EnumerateArray().ToList();
        Assert.Equal(InstallerKeys.All, feeds.Select(f => f.GetProperty("installer").GetString()!).ToList());
        foreach (var f in feeds)
        {
            var installer = f.GetProperty("installer").GetString()!;
            var url = f.GetProperty("url").GetString()!;
            Assert.Equal($"https://hub.test/private/{token}/{installer}.json", url);
            var add = f.GetProperty("addLink");
            switch (installer)
            {
                case InstallerKeys.AltStore or InstallerKeys.SideStore or InstallerKeys.LiveContainer:
                    Assert.Equal($"{installer}://source?url={Uri.EscapeDataString(url)}", add.GetString());
                    break;
                case InstallerKeys.Feather or InstallerKeys.KSign:
                    Assert.Equal($"{installer}://source/{url}", add.GetString());
                    break;
                default:
                    Assert.Equal(JsonValueKind.Null, add.ValueKind);
                    break;
            }
        }

        var stored = await StoredAsync(id);
        Assert.Equal(PrivateFeedToken.Hash(token), stored.Hash);
        Assert.Equal(token[..12], stored.Prefix);
        Assert.Equal(created.GetProperty("createdAt").GetDateTimeOffset(), new DateTimeOffset(DateTime.SpecifyKind(stored.CreatedAt!.Value, DateTimeKind.Utc)));
        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM Sources WHERE Id = @id AND FeedTokenHash = @token", new { id, token }));
        var shown = await (await owner.Get($"/sources/{id}")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(token[..12], shown.GetProperty("privateFeed").GetProperty("prefix").GetString());
        Assert.Equal(created.GetProperty("createdAt").GetDateTimeOffset(), shown.GetProperty("privateFeed").GetProperty("createdAt").GetDateTimeOffset());
        var createAudit = await AuditAsync(owner, AdminFeedTokenActions.Create, id);
        Assert.Equal(JsonValueKind.Null, createAudit.GetProperty("beforeJson").ValueKind);
        AssertTokenView(createAudit.GetProperty("afterJson").GetString(), token[..12]);
        await AssertNowhereAsync(owner, id, token, PrivateFeedToken.Hash(token));

        // Rotate: the old hash is gone in the same statement.
        var rotatedResponse = await owner.PostJson($"/sources/{id}/feed-token", new { reason = "the link leaked" });
        Assert.True(rotatedResponse.Headers.CacheControl?.NoStore, "Cache-Control: no-store");
        var rotated = await rotatedResponse.JsonAsync(HttpStatusCode.OK);
        var token2 = rotated.GetProperty("token").GetString()!;
        Assert.True(rotated.GetProperty("rotated").GetBoolean());
        Assert.NotEqual(token, token2);
        Assert.Equal(PrivateFeedToken.Hash(token2), (await StoredAsync(id)).Hash);
        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM Sources WHERE FeedTokenHash = @old", new { old = PrivateFeedToken.Hash(token) }));
        var rotateAudit = await AuditAsync(owner, AdminFeedTokenActions.Rotate, id);
        AssertTokenView(rotateAudit.GetProperty("beforeJson").GetString(), token[..12]);
        AssertTokenView(rotateAudit.GetProperty("afterJson").GetString(), token2[..12]);
        await AssertNowhereAsync(owner, id, token, PrivateFeedToken.Hash(token), token2, PrivateFeedToken.Hash(token2));

        // An operator may revoke but not create.
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostJson($"/sources/{id}/feed-token", new { reason = "operator tries" })).StatusCode);
        var revoked = await (await op.PostJson($"/sources/{id}/feed-token/revoke", new { reason = "publisher left" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, revoked.GetProperty("privateFeed").ValueKind);
        Assert.Equal("Unlisted", revoked.GetProperty("visibility").GetString());
        Assert.Equal(NoToken, await StoredAsync(id));
        var revokeAudit = await AuditAsync(op, AdminFeedTokenActions.Revoke, id);
        AssertTokenView(revokeAudit.GetProperty("beforeJson").GetString(), token2[..12]);
        Assert.Equal(JsonValueKind.Null, revokeAudit.GetProperty("afterJson").ValueKind);
        await AssertNowhereAsync(op, id, token, PrivateFeedToken.Hash(token), token2, PrivateFeedToken.Hash(token2));

        // Revoking twice: nothing to revoke.
        var again = await op.PostJson($"/sources/{id}/feed-token/revoke", new { reason = "publisher left" });
        await again.AssertProblemAsync(HttpStatusCode.Conflict);
        Assert.Contains($"Source {id} has no private feed token.", await again.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(1, await AuditCountAsync(db.Db, AdminFeedTokenActions.Revoke, Text(id)));
    }

    [MySqlFact]
    public async Task Only_an_existing_unlisted_source_gets_a_token_and_every_call_needs_a_reason()
    {
        using var factory = new HostFactory(db);
        using var owner = factory.ClientAs("olivia", "Owner");
        using var auditor = factory.ClientAs("audrey", "Auditor");
        var listed = await _seed.SourceAsync(SourceVisibility.Listed);
        var pending = await _seed.SourceAsync(SourceVisibility.Unlisted, RightsState.Unknown, SourceStatus.PendingApproval);

        var refused = await owner.PostJson($"/sources/{listed}/feed-token", new { reason = "try a listed one" });
        await refused.AssertProblemAsync(HttpStatusCode.Conflict);
        Assert.Contains("Only an unlisted source can have a private feed.", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(NoToken, await StoredAsync(listed));

        var missing = await owner.PostJson("/sources/999999999/feed-token", new { reason = "no such source" });
        await missing.AssertProblemAsync(HttpStatusCode.NotFound);
        Assert.Contains("Source 999999999 not found.", await missing.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        await (await owner.PostJson("/sources/999999999/feed-token/revoke", new { reason = "no such source" })).AssertProblemAsync(HttpStatusCode.NotFound);

        await (await owner.PostJson($"/sources/{pending}/feed-token", new { reason = "ab" })).AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await owner.PostJson($"/sources/{pending}/feed-token/revoke", new { reason = " " })).AssertProblemAsync(HttpStatusCode.BadRequest);
        Assert.Equal(NoToken, await StoredAsync(pending));

        // The rights rule is not needed for a token (the feed answers 404 until the source meets it).
        var token = (await (await owner.PostJson($"/sources/{pending}/feed-token", new { reason = "prepare the link" })).JsonAsync(HttpStatusCode.OK))
            .GetProperty("token").GetString()!;
        Assert.Equal(PrivateFeedToken.Hash(token), (await StoredAsync(pending)).Hash);

        Assert.Equal(HttpStatusCode.Forbidden, (await auditor.PostJson($"/sources/{pending}/feed-token", new { reason = "auditor tries" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await auditor.PostJson($"/sources/{pending}/feed-token/revoke", new { reason = "auditor tries" })).StatusCode);
        Assert.Equal(PrivateFeedToken.Hash(token), (await StoredAsync(pending)).Hash);
        await AssertNowhereAsync(auditor, pending, token, PrivateFeedToken.Hash(token));
    }

    [MySqlFact]
    public async Task No_api_key_can_create_a_token_and_a_cookie_session_needs_the_csrf_header()
    {
        using var f = new SecurityHostFactory(db);
        using var owner = f.NewClient();
        await owner.SignInAsync("owner", SecurityHostFactory.OwnerPassword);
        var id = await _seed.SourceAsync(SourceVisibility.Unlisted);

        var keyResponse = await owner.PostAsJsonAsync("/api/v1/admin/apikeys",
            new CreateApiKeyRequest("unlisted-operate", ["admin.read", "admin.operate", "admin.moderate", "admin.publish"], 1, "integration test"));
        Assert.Equal(HttpStatusCode.Created, keyResponse.StatusCode);
        using var key = f.NewClient();
        key.DefaultRequestHeaders.Add("X-Api-Key", (await keyResponse.Content.ReadFromJsonAsync<CreatedApiKeyDto>())!.Secret);

        Assert.Equal(HttpStatusCode.Forbidden, (await key.PostAsJsonAsync($"{Base}/sources/{id}/feed-token", new ReasonRequest("a key tries"))).StatusCode);
        Assert.Equal(NoToken, await StoredAsync(id));

        // A cookie session without the CSRF header is refused; with it, the owner gets the token.
        using var noCsrf = f.NewClient();
        Assert.Equal(HttpStatusCode.OK, (await noCsrf.LoginAsync("owner", SecurityHostFactory.OwnerPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await noCsrf.PostAsJsonAsync($"{Base}/sources/{id}/feed-token", new ReasonRequest("no csrf header"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await noCsrf.PostAsJsonAsync($"{Base}/sources/{id}/feed-token/revoke", new ReasonRequest("no csrf header"))).StatusCode);
        Assert.Equal(NoToken, await StoredAsync(id));

        var created = await owner.PostAsJsonAsync($"{Base}/sources/{id}/feed-token", new ReasonRequest("hand it out"));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var token = (await created.Content.ReadFromJsonAsync<PrivateFeedCreatedDto>(ApiSeed.Json))!.Token;
        Assert.Equal(PrivateFeedToken.Hash(token), (await StoredAsync(id)).Hash);

        // The key holds admin.operate: it may revoke.
        Assert.Equal(HttpStatusCode.OK, (await key.PostAsJsonAsync($"{Base}/sources/{id}/feed-token/revoke", new ReasonRequest("a key revokes"))).StatusCode);
        Assert.Equal(NoToken, await StoredAsync(id));
    }
}

/// <summary>The audit actions of the token endpoints, as the contract names them.</summary>
internal static class AdminFeedTokenActions
{
    public const string Create = "source.feed_token.create";
    public const string Rotate = "source.feed_token.rotate";
    public const string Revoke = "source.feed_token.revoke";
}
