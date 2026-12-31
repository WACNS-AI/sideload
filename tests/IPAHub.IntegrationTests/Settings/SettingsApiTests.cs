using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using IPAHub.Application.Ingestion;
using IPAHub.Contracts.Admin;
using IPAHub.Host;
using IPAHub.Host.Workers;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Settings;
using IPAHub.IntegrationTests.Infrastructure;
using IPAHub.IntegrationTests.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.Settings;

/// <summary>GET/PUT /admin/settings, POST /admin/settings/reset and POST /admin/system/restart against MySQL.</summary>
public sealed class SettingsApiTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private const string Depth = "Ingestion:MaxJsonDepth";
    private const string PerHour = "DownloadChecks:MaxPerHour";
    private const string Name = "Publication:RepositoryName";

    private sealed class RecordingRestarter : IApplicationRestarter
    {
        public int Requests;
        public void RequestRestart() => Interlocked.Increment(ref Requests);
    }

    private sealed class Host : IDisposable
    {
        /// <param name="withoutRefresher">Removes the 15 s background refresh of the database layer, so a test that calls
        /// RefreshAsync itself is not raced by it.</param>
        public Host(MySqlFixture db, bool withoutRefresher = false)
        {
            Inner = new HostFactory(db);
            Factory = Inner.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IApplicationRestarter>();
                s.AddSingleton<IApplicationRestarter>(Restarter);
                if (withoutRefresher)
                    foreach (var refresher in s.Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(SystemSettingsRefresher)).ToList())
                        s.Remove(refresher);
            }));
            Owner = Client(Factory, "owner-user", "Owner");
            Operator = Client(Factory, "op-user", "Operator");
            Auditor = Client(Factory, "audit-user", "Auditor");
        }

        public HostFactory Inner { get; }
        public Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory { get; }
        public RecordingRestarter Restarter { get; } = new();
        public HttpClient Owner { get; }
        public HttpClient Operator { get; }
        public HttpClient Auditor { get; }

        public void Dispose()
        {
            Owner.Dispose();
            Operator.Dispose();
            Auditor.Dispose();
            Factory.Dispose();
            Inner.Dispose();
        }
    }

    private async Task ClearAsync(params string[] keys)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("DELETE FROM SystemSettings WHERE `Key` IN @keys", new { keys });
    }

    /// <summary>"before value|before source|after value|after source" of the newest audit entry.</summary>
    private Task<string> LastAuditAsync(string action, string key) => ScalarAsync<string>(db.Db, """
        SELECT CONCAT_WS('|', JSON_UNQUOTE(JSON_EXTRACT(BeforeJson, '$.value')), JSON_UNQUOTE(JSON_EXTRACT(BeforeJson, '$.source')),
                              JSON_UNQUOTE(JSON_EXTRACT(AfterJson, '$.value')), JSON_UNQUOTE(JSON_EXTRACT(AfterJson, '$.source')))
        FROM AuditLogs WHERE Action = @action AND TargetId = @key ORDER BY Id DESC LIMIT 1
        """, new { action, key });

    private static Task<HttpResponseMessage> Put(HttpClient c, object body) => c.PutAsJsonAsync(Base + "/settings", body);

    private static JsonElement Setting(JsonElement page, string key) =>
        page.GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("key").GetString() == key);

    private static async Task AssertInvalidAsync(HttpResponseMessage response, string field)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(SettingErrorCodes.InvalidSetting, problem.GetProperty("code").GetString());
        Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), $"no error for {field}: {problem}");
    }

    [MySqlFact]
    public async Task The_page_lists_registry_settings_with_their_source_and_never_internal_rows()
    {
        await ClearAsync(Depth, PerHour, Name);
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            await c.ExecuteAsync("""
                INSERT INTO SystemSettings (`Key`, Value, Version, UpdatedAt, UpdatedBy) VALUES
                ('Ingestion:AcceptShrink:991', 'abc', 1, UTC_TIMESTAMP(6), 'test')
                ON DUPLICATE KEY UPDATE Value = VALUES(Value)
                """);
        }

        using var host = new Host(db);
        var page = await (await host.Auditor.Get("/settings")).JsonAsync(HttpStatusCode.OK);
        var keys = page.GetProperty("settings").EnumerateArray().Select(s => s.GetProperty("key").GetString()!).ToList();
        Assert.Contains(Depth, keys);
        Assert.Contains("Worker:Concurrency", keys); // host settings are part of the registry
        Assert.DoesNotContain(keys, k => k.StartsWith("Ingestion:AcceptShrink", StringComparison.Ordinal));
        Assert.DoesNotContain(MySqlPublicationControl.PinKey, keys);
        Assert.DoesNotContain("Database:ConnectionString", keys);

        var depth = Setting(page, Depth);
        Assert.Equal("int", depth.GetProperty("type").GetString());
        Assert.Equal("64", depth.GetProperty("defaultValue").GetString());
        Assert.Equal("16", depth.GetProperty("min").GetString());
        Assert.Equal("128", depth.GetProperty("max").GetString());
        Assert.Equal("restart", depth.GetProperty("applies").GetString());
        Assert.Equal("config", depth.GetProperty("source").GetString()); // appsettings.json sets it
        Assert.Equal("64", depth.GetProperty("currentValue").GetString());
        Assert.Equal(0, depth.GetProperty("version").GetInt32());
        Assert.Equal(JsonValueKind.Null, depth.GetProperty("updatedAt").ValueKind);
        Assert.False(depth.GetProperty("sensitive").GetBoolean());
        Assert.Equal("live", Setting(page, PerHour).GetProperty("applies").GetString());
        Assert.Equal("default", Setting(page, "Publication:IconUrl").GetProperty("source").GetString());
        Assert.False(page.GetProperty("restartPending").GetBoolean());
    }

    [MySqlFact]
    public async Task Save_validates_audits_and_flags_a_restart_for_restart_only_settings()
    {
        await ClearAsync(Depth, PerHour);
        using var host = new Host(db);

        var saved = await (await Put(host.Owner, new { key = Depth, value = " 100 ", expectedVersion = 0, reason = "deeper repositories" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal("100", saved.GetProperty("currentValue").GetString());
        Assert.Equal("db", saved.GetProperty("source").GetString());
        Assert.Equal(1, saved.GetProperty("version").GetInt32());
        Assert.Equal("owner-user", saved.GetProperty("updatedBy").GetString());
        Assert.Equal("100", await ScalarAsync<string>(db.Db, "SELECT Value FROM SystemSettings WHERE `Key` = @k", new { k = Depth }));

        // Audit carries the value before (configuration) and after (database).
        Assert.Equal("64|config|100|db", await LastAuditAsync(SettingsService.UpdateAction, Depth));

        // A live setting does not need a restart; a restart-only one does.
        await (await Put(host.Owner, new { key = PerHour, value = "50", expectedVersion = 0, reason = "gentler probing" })).JsonAsync(HttpStatusCode.OK);
        var page = await (await host.Owner.Get("/settings")).JsonAsync(HttpStatusCode.OK);
        Assert.True(page.GetProperty("restartPending").GetBoolean());
        var pending = page.GetProperty("restartPendingKeys").EnumerateArray().Select(k => k.GetString()).ToList();
        Assert.Equal([Depth], pending);
        Assert.Equal("db", Setting(page, PerHour).GetProperty("source").GetString());

        // Reset to the start-up state clears the pending restart.
        await (await host.Owner.PostAsJsonAsync(Base + "/settings/reset", new { key = Depth, expectedVersion = 1, reason = "back to default" }))
            .JsonAsync(HttpStatusCode.OK);
        page = await (await host.Owner.Get("/settings")).JsonAsync(HttpStatusCode.OK);
        Assert.False(page.GetProperty("restartPending").GetBoolean());
        await ClearAsync(PerHour);
    }

    [MySqlFact]
    public async Task Invalid_values_are_400_with_the_invalid_setting_code()
    {
        await ClearAsync(Depth, Name, "Ingestion:MaxResponseBytes", "Ingestion:MaxDecompressedBytes", "Publication:IconUrl", "DownloadChecks:Enabled");
        using var host = new Host(db);

        await AssertInvalidAsync(await Put(host.Owner, new { key = Depth, value = "129", expectedVersion = 0, reason = "too deep" }), "value");
        await AssertInvalidAsync(await Put(host.Owner, new { key = Depth, value = "deep", expectedVersion = 0, reason = "not a number" }), "value");
        await AssertInvalidAsync(await Put(host.Owner, new { key = "DownloadChecks:Enabled", value = "maybe", expectedVersion = 0, reason = "not a bool" }), "value");
        await AssertInvalidAsync(await Put(host.Owner, new { key = Name, value = "", expectedVersion = 0, reason = "empty name" }), "value");
        await AssertInvalidAsync(await Put(host.Owner, new { key = "Publication:IconUrl", value = "http://x.example.com/i.png", expectedVersion = 0, reason = "plain http" }),
            "value");
        await AssertInvalidAsync(await Put(host.Owner, new { key = Depth, value = "32", expectedVersion = 0, reason = "x" }), "reason");
        await AssertInvalidAsync(await Put(host.Owner, new { key = Depth, value = "32", expectedVersion = -1, reason = "negative version" }), "expectedVersion");
        // Relation: the compressed limit may not exceed the decompressed limit (100 MiB from configuration).
        await AssertInvalidAsync(await Put(host.Owner, new { key = "Ingestion:MaxResponseBytes", value = "104857601", expectedVersion = 0, reason = "too big" }),
            "value");

        Assert.Equal(0, await ScalarAsync<long>(db.Db, "SELECT COUNT(*) FROM SystemSettings WHERE `Key` IN @keys",
            new { keys = new[] { Depth, Name, "Ingestion:MaxResponseBytes", "Publication:IconUrl", "DownloadChecks:Enabled" } }));
    }

    [MySqlFact]
    public async Task Unknown_and_internal_keys_are_404_and_the_old_patch_route_is_gone()
    {
        using var host = new Host(db);
        await (await Put(host.Owner, new { key = "Nope:Missing", value = "1", expectedVersion = 0, reason = "unknown key" })).AssertProblemAsync(HttpStatusCode.NotFound);
        await (await Put(host.Owner, new { key = MySqlPublicationControl.PinKey, value = "1", expectedVersion = 0, reason = "internal key" }))
            .AssertProblemAsync(HttpStatusCode.NotFound);
        await (await Put(host.Owner, new { key = "Ingestion:AcceptShrink:5", value = "abc", expectedVersion = 0, reason = "internal key" }))
            .AssertProblemAsync(HttpStatusCode.NotFound);
        await (await host.Owner.PostAsJsonAsync(Base + "/settings/reset", new { key = "Database:ConnectionString", expectedVersion = 0, reason = "nope" }))
            .AssertProblemAsync(HttpStatusCode.NotFound);
        var patch = await host.Owner.PatchJson("/settings", new { key = Depth, value = "32", expectedVersion = 0, reason = "old route" });
        Assert.Equal(HttpStatusCode.MethodNotAllowed, patch.StatusCode);
    }

    [MySqlFact]
    public async Task Concurrent_writers_get_409()
    {
        await ClearAsync(Name);
        using var host = new Host(db);
        await (await Put(host.Owner, new { key = Name, value = "First", expectedVersion = 0, reason = "first name" })).JsonAsync(HttpStatusCode.OK);
        await (await Put(host.Owner, new { key = Name, value = "Again", expectedVersion = 0, reason = "stale create" })).AssertProblemAsync(HttpStatusCode.Conflict);
        var second = await (await Put(host.Owner, new { key = Name, value = "Second", expectedVersion = 1, reason = "second name" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(2, second.GetProperty("version").GetInt32());
        await (await Put(host.Owner, new { key = Name, value = "Stale", expectedVersion = 1, reason = "stale write" })).AssertProblemAsync(HttpStatusCode.Conflict);
        await (await host.Owner.PostAsJsonAsync(Base + "/settings/reset", new { key = Name, expectedVersion = 1, reason = "stale reset" }))
            .AssertProblemAsync(HttpStatusCode.Conflict);
        Assert.Equal("Second", await ScalarAsync<string>(db.Db, "SELECT Value FROM SystemSettings WHERE `Key` = @k", new { k = Name }));
        Assert.Equal(2, await ScalarAsync<long>(db.Db,
            "SELECT COUNT(*) FROM AuditLogs WHERE Action = 'settings.update' AND TargetId = @k AND Reason IN ('first name', 'second name')", new { k = Name }));
        await ClearAsync(Name);
    }

    [MySqlFact]
    public async Task Reset_deletes_the_row_and_the_value_returns_to_configuration()
    {
        await ClearAsync(Depth);
        using var host = new Host(db);
        await (await Put(host.Owner, new { key = Depth, value = "100", expectedVersion = 0, reason = "deeper" })).JsonAsync(HttpStatusCode.OK);

        var reset = await (await host.Owner.PostAsJsonAsync(Base + "/settings/reset", new { key = Depth, expectedVersion = 1, reason = "back to config" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal("64", reset.GetProperty("currentValue").GetString());
        Assert.Equal("config", reset.GetProperty("source").GetString());
        Assert.Equal(0, reset.GetProperty("version").GetInt32());
        Assert.Equal(0, await ScalarAsync<long>(db.Db, "SELECT COUNT(*) FROM SystemSettings WHERE `Key` = @k", new { k = Depth }));
        Assert.Equal("100|db|64|config", await LastAuditAsync(SettingsService.ResetAction, Depth));

        // Nothing stored: resetting with version 0 changes nothing and is not audited.
        var resets = await AuditCountAsync(db.Db, SettingsService.ResetAction, Depth);
        await (await host.Owner.PostAsJsonAsync(Base + "/settings/reset", new { key = Depth, expectedVersion = 0, reason = "already default" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(resets, await AuditCountAsync(db.Db, SettingsService.ResetAction, Depth));
    }

    [MySqlFact]
    public async Task Only_owners_change_settings_or_restart_and_every_admin_role_reads()
    {
        await ClearAsync(Depth);
        using var host = new Host(db);
        await (await host.Operator.Get("/settings")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(host.Operator, new { key = Depth, value = "32", expectedVersion = 0, reason = "operator" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await host.Operator.PostAsJsonAsync(Base + "/settings/reset", new { key = Depth, expectedVersion = 0, reason = "operator" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Operator.PostJson("/system/restart", new { reason = "operator restart" })).StatusCode);
        Assert.Equal(0, host.Restarter.Requests);
    }

    [Fact]
    public void Settings_about_sign_in_api_keys_secrets_and_shrinks_are_owner_only()
    {
        var all = SettingsCatalog.Definitions.Concat(HostSettingDefinitions.All).ToList();
        Assert.Equal(
            [
                "Ingestion:MinRetainedShare", "Ingestion:ShrinkAutoAcceptHours", "Ingestion:ShrinkAutoAcceptObservations",
                "Security:ApiKeyTouchSeconds", "Security:TotpIssuer",
            ],
            all.Where(d => d.OwnerOnly).Select(d => d.Key).Order(StringComparer.Ordinal).ToList());
        // A new setting of these kinds must be marked too.
        Assert.All(all.Where(d => d.Sensitive || d.Key.StartsWith("Security:", StringComparison.Ordinal)), d => Assert.True(d.OwnerOnly, d.Key));
        Assert.True((all[0] with { Sensitive = true }).OwnerOnly);
    }

    [MySqlFact]
    public async Task A_key_with_the_settings_scope_changes_settings_but_not_the_owner_only_ones_and_nothing_else()
    {
        const string pause = "Telegram:PauseSeconds";
        const string issuer = "Security:TotpIssuer";
        await ClearAsync(pause, issuer);
        using var f = new SecurityHostFactory(db);
        using var owner = f.NewClient();
        await owner.SignInAsync("owner", SecurityHostFactory.OwnerPassword);
        using var key = await KeyAsync(f, owner, "admin.settings");
        using var others = await KeyAsync(f, owner, "admin.read", "admin.operate", "admin.moderate", "admin.publish");

        var body = new { key = pause, value = "3", expectedVersion = 0, reason = "slower" };
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(others, body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await others.PostAsJsonAsync(Base + "/settings/reset", new { key = pause, expectedVersion = 0, reason = "reset" })).StatusCode);

        var saved = await (await Put(key, body)).JsonAsync(HttpStatusCode.OK);
        Assert.Equal("3", saved.GetProperty("currentValue").GetString());
        Assert.StartsWith("apikey:", saved.GetProperty("updatedBy").GetString(), StringComparison.Ordinal);
        Assert.Equal(1, await ScalarAsync<long>(db.Db,
            "SELECT COUNT(*) FROM AuditLogs WHERE Action = 'settings.update' AND TargetId = @k AND ActorName LIKE 'apikey:%'", new { k = pause }));
        await (await key.PostAsJsonAsync(Base + "/settings/reset", new { key = pause, expectedVersion = 1, reason = "back" })).JsonAsync(HttpStatusCode.OK);

        // Owner-only settings: listed as such, refused for the key in any spelling, still open to the owner.
        var page = await (await key.GetAsync(Base + "/settings")).JsonAsync(HttpStatusCode.OK);
        Assert.True(Setting(page, issuer).GetProperty("ownerOnly").GetBoolean());
        Assert.False(Setting(page, pause).GetProperty("ownerOnly").GetBoolean());
        foreach (var spelling in new[] { issuer, " security:totpissuer " })
        {
            var refused = await (await Put(key, new { key = spelling, value = "Other", expectedVersion = 0, reason = "by key" })).JsonAsync(HttpStatusCode.Forbidden);
            Assert.Contains("signed-in owner", refused.GetProperty("detail").GetString(), StringComparison.Ordinal);
        }

        await (await Put(owner, new { key = issuer, value = "Other", expectedVersion = 0, reason = "by owner" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await key.PostAsJsonAsync(Base + "/settings/reset", new { key = issuer, expectedVersion = 1, reason = "by key" })).StatusCode);
        Assert.Equal("Other", await ScalarAsync<string>(db.Db, "SELECT Value FROM SystemSettings WHERE `Key` = @k", new { k = issuer }));
        await ClearAsync(pause, issuer);

        // Everything else stays closed: keys, users, restart, secrets, sources.
        var reason = new ReasonRequest("by key");
        Assert.Equal(HttpStatusCode.Forbidden, (await key.PostAsJsonAsync(Base + "/apikeys", new CreateApiKeyRequest("x", ["admin.settings"], 1, "by key"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await key.GetAsync(Base + "/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await key.PostAsJsonAsync(Base + "/system/restart", reason)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await key.PostAsJsonAsync(Base + "/telegram/resume", reason)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await key.DeleteAsync(Base + "/telegram/account?reason=bykey")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await key.PostAsJsonAsync(Base + "/jobs/999999999/retry", reason)).StatusCode);
    }

    private static async Task<HttpClient> KeyAsync(SecurityHostFactory f, HttpClient owner, params string[] scopes)
    {
        var created = await owner.PostAsJsonAsync(Base + "/apikeys", new CreateApiKeyRequest("settings test", scopes, 1, "integration test"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var c = f.NewClient();
        c.DefaultRequestHeaders.Add("X-Api-Key", (await created.Content.ReadFromJsonAsync<CreatedApiKeyDto>())!.Secret);
        return c;
    }

    [MySqlFact]
    public async Task Restart_is_audited_answers_202_and_asks_the_host_to_stop()
    {
        using var host = new Host(db);
        await AssertInvalidAsync(await host.Owner.PostJson("/system/restart", new { reason = "" }), "reason");
        Assert.Equal(0, host.Restarter.Requests);

        var response = await host.Owner.PostJson("/system/restart", new { reason = "apply new limits" });
        var body = await response.JsonAsync(HttpStatusCode.Accepted);
        Assert.True(body.GetProperty("restarting").GetBoolean());
        Assert.Equal(1, host.Restarter.Requests);
        Assert.Equal(1, await ScalarAsync<long>(db.Db,
            "SELECT COUNT(*) FROM AuditLogs WHERE Action = 'system.restart' AND ActorName = 'owner-user' AND Reason = 'apply new limits'"));
    }

    [MySqlFact]
    public async Task The_database_layer_is_attached_at_start_up_and_refreshes_live_consumers()
    {
        await ClearAsync(PerHour, "DownloadChecks:Enabled");
        // Regression: with the host's own refresher running, a tick between the PUT and RefreshAsync applied the change
        // first and RefreshAsync returned false now and then.
        using var host = new Host(db, withoutRefresher: true);
        var owner = host.Owner;
        Assert.DoesNotContain(host.Factory.Services.GetServices<IHostedService>(), h => h is SystemSettingsRefresher);
        var config = host.Factory.Services.GetRequiredService<IConfiguration>();
        var layer = SystemSettingsConfiguration.Find(config);
        Assert.NotNull(layer);
        Assert.NotNull(layer.StartupValues);
        var monitor = host.Factory.Services.GetRequiredService<IOptionsMonitor<DownloadCheckOptions>>();
        Assert.Equal(600, monitor.CurrentValue.MaxPerHour);

        await (await Put(owner, new { key = PerHour, value = "42", expectedVersion = 0, reason = "slower" })).JsonAsync(HttpStatusCode.OK);
        Assert.True(await layer.RefreshAsync(CancellationToken.None));
        Assert.Equal("42", config[PerHour]);
        Assert.Equal(42, monitor.CurrentValue.MaxPerHour);
        Assert.False(await layer.RefreshAsync(CancellationToken.None)); // unchanged fingerprint: no reload

        await (await owner.PostAsJsonAsync(Base + "/settings/reset", new { key = PerHour, expectedVersion = 1, reason = "back" })).JsonAsync(HttpStatusCode.OK);
        Assert.True(await layer.RefreshAsync(CancellationToken.None));
        Assert.Equal(600, monitor.CurrentValue.MaxPerHour);
    }

    [MySqlFact]
    public async Task The_host_runs_the_settings_refresher()
    {
        using var host = new Host(db);
        Assert.Contains(host.Factory.Services.GetServices<IHostedService>(), h => h is SystemSettingsRefresher);
    }

    /// <summary>Regression: reset skipped the cross-setting rules a save enforces, so resetting the Offline threshold to its
    /// configured 6 left a stored Degraded threshold of 50 above it.</summary>
    [MySqlFact]
    public async Task Reset_is_refused_when_the_value_it_returns_to_breaks_a_relation()
    {
        const string offline = "Ingestion:OfflineAfterFailures";
        const string degraded = "Ingestion:DegradedAfterFailures";
        await ClearAsync(offline, degraded);
        try
        {
            using var host = new Host(db);
            await (await Put(host.Owner, new { key = offline, value = "100", expectedVersion = 0, reason = "patient" })).JsonAsync(HttpStatusCode.OK);
            await (await Put(host.Owner, new { key = degraded, value = "50", expectedVersion = 0, reason = "patient too" })).JsonAsync(HttpStatusCode.OK);
            var resets = await AuditCountAsync(db.Db, SettingsService.ResetAction, offline);

            await AssertInvalidAsync(await host.Owner.PostAsJsonAsync(Base + "/settings/reset", new { key = offline, expectedVersion = 1, reason = "back" }), "key");
            Assert.Equal("100", await ScalarAsync<string>(db.Db, "SELECT Value FROM SystemSettings WHERE `Key` = @k", new { k = offline }));
            Assert.Equal(resets, await AuditCountAsync(db.Db, SettingsService.ResetAction, offline));

            // In the other order both resets go through (2 < 100, then 2 < 6).
            await (await host.Owner.PostAsJsonAsync(Base + "/settings/reset", new { key = degraded, expectedVersion = 1, reason = "back" })).JsonAsync(HttpStatusCode.OK);
            var reset = await (await host.Owner.PostAsJsonAsync(Base + "/settings/reset", new { key = offline, expectedVersion = 1, reason = "back" }))
                .JsonAsync(HttpStatusCode.OK);
            Assert.Equal("6", reset.GetProperty("currentValue").GetString());
        }
        finally
        {
            await ClearAsync(offline, degraded);
        }
    }

    // ------------------------------------------------------------------ shrink acceptance

    private static string Hash(char c) => new(c, 64);

    private static Task<HttpResponseMessage> AcceptShrink(HttpClient c, long sourceId, object body) => c.PostJson($"/sources/{sourceId}/accept-shrink", body);

    [MySqlFact]
    public async Task The_owner_accepts_a_suspicious_shrink_and_the_ingestion_store_sees_it()
    {
        var sourceId = await SourceAsync(db.Db);
        var state = new IPAHub.Infrastructure.Persistence.IngestionStateStore(db.Db);
        using var host = new Host(db);

        var accepted = await (await AcceptShrink(host.Owner, sourceId, new { contentHash = " " + Hash('A') + " ", reason = "upstream removed apps" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(Hash('a'), accepted.GetProperty("contentHash").GetString());
        Assert.True(accepted.GetProperty("fetchQueued").GetBoolean());
        Assert.Equal(Hash('a'), await state.GetShrinkAcceptanceAsync(sourceId, CancellationToken.None));
        Assert.Equal(1, await ScalarAsync<long>(db.Db,
            "SELECT COUNT(*) FROM ScheduledJobs WHERE JobType = 'FetchSource' AND EntityId = @sourceId", new { sourceId }));

        // A later document: the acceptance moves to it, and both writes are audited.
        await (await AcceptShrink(host.Owner, sourceId, new { contentHash = Hash('b'), reason = "upstream removed more" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(Hash('b'), await state.GetShrinkAcceptanceAsync(sourceId, CancellationToken.None));
        Assert.Equal(2, await AuditCountAsync(db.Db, ShrinkAcceptanceService.AcceptAction, sourceId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal($"{Hash('a')}|{Hash('b')}", await ScalarAsync<string>(db.Db, """
            SELECT CONCAT_WS('|', JSON_UNQUOTE(JSON_EXTRACT(BeforeJson, '$.contentHash')), JSON_UNQUOTE(JSON_EXTRACT(AfterJson, '$.contentHash')))
            FROM AuditLogs WHERE Action = @action AND TargetId = @id ORDER BY Id DESC LIMIT 1
            """, new { action = ShrinkAcceptanceService.AcceptAction, id = sourceId.ToString(System.Globalization.CultureInfo.InvariantCulture) }));

        // Still an internal row: never on the settings page.
        var page = await (await host.Owner.Get("/settings")).JsonAsync(HttpStatusCode.OK);
        Assert.DoesNotContain(page.GetProperty("settings").EnumerateArray(),
            x => x.GetProperty("key").GetString()!.StartsWith("Ingestion:AcceptShrink", StringComparison.Ordinal));
    }

    [MySqlFact]
    public async Task Accepting_a_shrink_of_a_source_that_is_not_polled_queues_no_fetch()
    {
        var sourceId = await SourceAsync(db.Db, IPAHub.Domain.SourceStatus.Disabled);
        using var host = new Host(db);
        var accepted = await (await AcceptShrink(host.Owner, sourceId, new { contentHash = Hash('c'), reason = "accept before resuming" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.False(accepted.GetProperty("fetchQueued").GetBoolean());
        Assert.Equal(0, await ScalarAsync<long>(db.Db, "SELECT COUNT(*) FROM ScheduledJobs WHERE EntityId = @sourceId AND JobType = 'FetchSource'", new { sourceId }));
    }

    [MySqlFact]
    public async Task Accepting_a_shrink_is_owner_only_and_validated()
    {
        var sourceId = await SourceAsync(db.Db);
        using var host = new Host(db);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await AcceptShrink(host.Operator, sourceId, new { contentHash = Hash('d'), reason = "operator" })).StatusCode);
        await AssertInvalidAsync(await AcceptShrink(host.Owner, sourceId, new { contentHash = "abc", reason = "short hash" }), "contentHash");
        await AssertInvalidAsync(await AcceptShrink(host.Owner, sourceId, new { contentHash = new string('g', 64), reason = "not hex" }), "contentHash");
        await AssertInvalidAsync(await AcceptShrink(host.Owner, sourceId, new { contentHash = Hash('d'), reason = "x" }), "reason");
        await (await AcceptShrink(host.Owner, long.MaxValue - 7, new { contentHash = Hash('d'), reason = "no such source" }))
            .AssertProblemAsync(HttpStatusCode.NotFound);
        Assert.Null(await new IPAHub.Infrastructure.Persistence.IngestionStateStore(db.Db).GetShrinkAcceptanceAsync(sourceId, CancellationToken.None));
    }
    [MySqlFact]
    public Task Database_values_reach_restart_only_consumers_without_start_up_migrations() => RestartOnlyConsumersAsync(migrateOnStart: false);

    /// <summary>Regression: with start-up migrations the recovery alert read IOptions&lt;WorkerOptions&gt; before the database
    /// layer was attached, so the Worker settings stayed at their configuration values for the life of the process.</summary>
    [MySqlFact]
    public Task Database_values_reach_restart_only_consumers_with_start_up_migrations() => RestartOnlyConsumersAsync(migrateOnStart: true);

    private async Task RestartOnlyConsumersAsync(bool migrateOnStart)
    {
        await ClearAsync(Depth, "Worker:Concurrency");
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            await c.ExecuteAsync("""
                INSERT INTO SystemSettings (`Key`, Value, Version, UpdatedAt, UpdatedBy) VALUES
                (@depth, '100', 1, UTC_TIMESTAMP(6), 'test'), ('Worker:Concurrency', '7', 1, UTC_TIMESTAMP(6), 'test')
                """, new { depth = Depth });
        }

        try
        {
            using var inner = new HostFactory(db);
            using var factory = inner.WithWebHostBuilder(b => b.UseSetting("Database:MigrateOnStart", migrateOnStart ? "true" : "false"));
            using var client = Client(factory, "owner-user", "Owner");
            var page = await (await client.Get("/settings")).JsonAsync(HttpStatusCode.OK); // starts the host

            Assert.Equal(100, factory.Services.GetRequiredService<IOptions<IngestionOptions>>().Value.MaxJsonDepth);
            Assert.Equal(7, factory.Services.GetRequiredService<IOptions<WorkerOptions>>().Value.Concurrency);
            Assert.Equal("db", Setting(page, "Worker:Concurrency").GetProperty("source").GetString());
            Assert.False(page.GetProperty("restartPending").GetBoolean()); // the process started with these values
        }
        finally
        {
            await ClearAsync(Depth, "Worker:Concurrency");
        }
    }
}
