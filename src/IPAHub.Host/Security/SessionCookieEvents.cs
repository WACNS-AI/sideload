using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using IPAHub.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;

namespace IPAHub.Host.Security;

/// <summary>
/// Cookie session behaviour: API requests get 401/403 instead of login redirects, and the principal is re-checked
/// against the database at most once per <see cref="SecurityOptions.RevalidateSeconds"/>. A changed security stamp
/// (password change, disable, MFA change) or a disabled/deleted account ends the session; changed roles are applied
/// to the session in place.
/// </summary>
public sealed class SessionCookieEvents(IUserStore users, TimeProvider clock, IOptions<SecurityOptions> options, ILogger<SessionCookieEvents> log)
    : CookieAuthenticationEvents
{
    public const string ValidatedAtKey = ".ipahub.validated";

    public static void MarkValidated(AuthenticationProperties props, DateTimeOffset now) =>
        props.Items[ValidatedAtKey] = now.ToString("O", CultureInfo.InvariantCulture);

    public override Task RedirectToLogin(RedirectContext<CookieAuthenticationOptions> context)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }

    public override Task RedirectToAccessDenied(RedirectContext<CookieAuthenticationOptions> context)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }

    public override Task RedirectToLogout(RedirectContext<CookieAuthenticationOptions> context)
    {
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        return Task.CompletedTask;
    }

    public override Task RedirectToReturnUrl(RedirectContext<CookieAuthenticationOptions> context)
    {
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        return Task.CompletedTask;
    }

    public override async Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        var now = clock.GetUtcNow();
        var interval = TimeSpan.FromSeconds(Math.Max(0, options.Value.RevalidateSeconds));
        if (context.Properties.Items.TryGetValue(ValidatedAtKey, out var raw)
            && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var last)
            && now - last < interval && now >= last)
            return;

        var principal = context.Principal;
        var id = principal is null ? null : SecurityPrincipals.UserId(principal);
        var stamp = principal?.FindFirstValue(SecurityClaims.Stamp) ?? "";
        var user = id is { } uid ? await users.FindByIdAsync(uid, context.HttpContext.RequestAborted) : null;
        if (user is null || user.IsDisabled || !StampEquals(user.SecurityStamp, stamp))
        {
            log.LogInformation("Ended the session of user {UserId}: account changed, disabled or removed", id);
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(SecuritySchemes.Cookie);
            return;
        }

        var current = SecurityPrincipals.Roles(principal!);
        var actual = SecurityPrincipals.RoleNames(user.Roles).Order(StringComparer.Ordinal).ToList();
        if (!current.SequenceEqual(actual, StringComparer.Ordinal) || principal!.HasClaim("amr", "mfa") != user.MfaEnabled)
            context.ReplacePrincipal(SecurityPrincipals.ForUser(user));

        MarkValidated(context.Properties, now);
        context.ShouldRenew = true;
    }

    private static bool StampEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
