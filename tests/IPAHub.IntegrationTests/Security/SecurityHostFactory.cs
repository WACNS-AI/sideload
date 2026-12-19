using System.Net;
using System.Net.Http.Json;
using Dapper;
using IPAHub.Contracts.Admin;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace IPAHub.IntegrationTests.Security;

/// <summary>
/// The real host with the real authentication setup (policy scheme → cookie / API key). Unlike
/// <see cref="HostFactory"/> it does not replace the default scheme with "Test", so cookie sessions, CSRF and API keys
/// behave exactly as in production (except cookies are not forced Secure in the Testing environment).
/// </summary>
public sealed class SecurityHostFactory(MySqlFixture db, IReadOnlyDictionary<string, string>? settings = null, string environment = "Testing")
    : WebApplicationFactory<Program>
{
    public const string OwnerPassword = "Test-Owner-Password-123!";

    public string StorageRoot { get; } = Path.Combine(Path.GetTempPath(), "ipahub-sec-" + Guid.NewGuid().ToString("N")[..8]);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        builder.UseSetting("Database:ConnectionString", db.ConnectionString);
        builder.UseSetting("Database:MigrateOnStart", "false");
        builder.UseSetting("Storage:Root", StorageRoot);
        builder.UseSetting("Worker:Enabled", "false");
        builder.UseSetting("Publication:BaseUrl", "https://hub.test");
        builder.UseSetting("Admin:InitialPassword", OwnerPassword);
        builder.UseSetting("ReadModels:SourceCountsMaxStaleSeconds", "0"); // read-your-writes, as in HostFactory
        foreach (var (k, v) in settings ?? new Dictionary<string, string>()) builder.UseSetting(k, v);
        builder.ConfigureServices(s => s.AddSingleton<IStartupFilter, ClientIpFromHeader>());
    }

    /// <summary>Test-only request header that sets the connection's remote address (TestServer has none), as Kestrel would.</summary>
    public const string ClientIpHeader = "X-Test-Client-IP";

    /// <summary>A client with its own cookie jar whose requests come from <paramref name="clientIp"/>.</summary>
    public HttpClient NewClientFrom(string clientIp)
    {
        var c = NewClient();
        c.DefaultRequestHeaders.Add(ClientIpHeader, clientIp);
        return c;
    }

    private sealed class ClientIpFromHeader : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((HttpContext ctx, RequestDelegate n) =>
            {
                if (ctx.Request.Headers.TryGetValue(ClientIpHeader, out var v) && IPAddress.TryParse(v.ToString(), out var ip))
                    ctx.Connection.RemoteIpAddress = ip;
                return n(ctx);
            });
            next(app);
        };
    }

    /// <summary>A client with its own cookie jar.</summary>
    public HttpClient NewClient(string baseAddress = "http://localhost") =>
        CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true, BaseAddress = new Uri(baseAddress) });

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { Directory.Delete(StorageRoot, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

internal static class AuthClient
{
    public static async Task<HttpResponseMessage> LoginAsync(this HttpClient c, string user, string password, string? code = null) =>
        await c.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(user, password, code));

    /// <summary>Signs in and sets the X-CSRF-Token default header from /auth/me.</summary>
    public static async Task<MeDto> SignInAsync(this HttpClient c, string user, string password, string? code = null)
    {
        var login = await c.LoginAsync(user, password, code);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var me = (await c.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!;
        c.DefaultRequestHeaders.Remove("X-CSRF-Token");
        c.DefaultRequestHeaders.Add("X-CSRF-Token", me.CsrfToken);
        return me;
    }
}

internal static class TestUsers
{
    /// <summary>
    /// Users created through POST /admin/users must change their password at first sign-in, and until they do the admin
    /// API answers 403 password_change_required. Tests that are about something else clear the flag directly so they can
    /// keep using the initial password; PasswordChangeTests exercises the real flow.
    /// </summary>
    public static async Task SkipPasswordChangeAsync(MySqlFixture db, string userName)
    {
        await using var c = await db.Db.OpenAsync(default);
        Assert.Equal(1, await c.ExecuteAsync("UPDATE Users SET MustChangePassword = 0 WHERE UserName = @userName", new { userName }));
    }
}
