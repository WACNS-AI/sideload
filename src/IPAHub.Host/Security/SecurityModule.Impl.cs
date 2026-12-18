using IPAHub.Host.Security;
using IPAHub.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;

namespace IPAHub.Host.Modules;

/// <summary>
/// Security module (spec §12, §14): users/roles, cookie sessions with security-stamp re-validation, TOTP MFA, API keys,
/// CSRF for cookie-authenticated mutations, the owner bootstrap and security headers.
/// The default scheme is a policy scheme: requests with an IPAHub API key header use "ApiKey", all others the cookie.
/// </summary>
public static partial class SecurityModule
{
    static partial void AddCore(IServiceCollection services, IConfiguration config, IWebHostEnvironment env)
    {
        var relaxed = env.IsDevelopment() || env.IsEnvironment("Testing");
        services.AddOptions<AdminBootstrapOptions>().Bind(config.GetSection(AdminBootstrapOptions.Section));
        services.AddOptions<SecurityOptions>().Bind(config.GetSection(SecurityOptions.Section));

        // Data Protection protects the auth cookie, antiforgery tokens and TOTP secrets; keys must survive restarts.
        var storageRoot = config["Storage:Root"] is { Length: > 0 } root ? root : "data";
        services.AddDataProtection()
            .SetApplicationName("IPAHub")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.GetFullPath(Path.Combine(storageRoot, "keys"))));

        services.AddIpaHubIdentity();
        services.AddSingleton<IStartupTask, OwnerBootstrap>();
        services.AddSingleton<ApiKeyUsageTracker>();
        services.AddScoped<SessionCookieEvents>();
        services.AddTransient<IStartupFilter, SecurityHeadersStartupFilter>();

        var secure = relaxed ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        services.AddAuthentication(SecuritySchemes.Default)
            .AddPolicyScheme(SecuritySchemes.Default, SecuritySchemes.Default, o =>
                o.ForwardDefaultSelector = ctx => ApiKeyAuthenticationHandler.HasKey(ctx.Request) ? SecuritySchemes.ApiKey : SecuritySchemes.Cookie)
            .AddCookie(SecuritySchemes.Cookie, o =>
            {
                o.Cookie.Name = relaxed ? "ipahub" : "__Host-ipahub";
                o.Cookie.HttpOnly = true;
                o.Cookie.SecurePolicy = secure;
                // Lax, not Strict: with Strict, opening the admin panel from a link in another app or site (a chat message, an
                // email, GitHub) arrives without the cookie and shows the sign-in form. Lax still withholds the cookie from
                // cross-site POSTs, and every state-changing request also needs the X-CSRF-Token header (antiforgery).
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.Path = "/";
                o.ExpireTimeSpan = TimeSpan.FromHours(8);
                o.SlidingExpiration = true;
                o.EventsType = typeof(SessionCookieEvents);
            })
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(SecuritySchemes.ApiKey, _ => { });

        services.AddAntiforgery(o =>
        {
            o.HeaderName = CsrfProtection.HeaderName;
            o.FormFieldName = "__csrf";
            o.Cookie.Name = relaxed ? "ipahub-csrf" : "__Host-ipahub-csrf";
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = secure;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.Path = "/";
            o.SuppressXFrameOptionsHeader = true; // SecurityHeaders sets X-Frame-Options: DENY on every response.
        });
    }

    static partial void UseCore(WebApplication app)
    {
        // Security headers are the outermost middleware (SecurityHeadersStartupFilter) so they also cover static files
        // served by modules that run before this one.
        app.UseAuthentication();
        // Before authorization, so a session that must change its password gets the same 403 code on every blocked route.
        app.UseIpaHubPasswordChangeGate();
        app.UseAuthorization();
        app.UseIpaHubCsrf();

        // This module has no Map hook in HostModules; its endpoints are registered here (endpoint routing resolves them
        // the same way regardless of where they are added).
        app.MapAuthEndpoints();
        app.MapIdentityAdminEndpoints();
    }
}
