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
/// (password change, disable, MFA change or reset, sign-out) or a disabled/deleted account ends the session; changed
/// roles and a changed must-change-password flag are applied to the session in place. A session also ends <see cref="SecurityOptions.MaxSessionHours"/> after
/// sign-in however actively it is used, so a copied cookie cannot be kept alive forever by sliding renewal.
/// </summary>
public sealed class SessionCookieEvents(IUserStore users, TimeProvider clock, IOptions<SecurityOptions> options, ILogger<SessionCookieEvents> log)
    : CookieAuthenticationEvents
{
    public const string ValidatedAtKey = ".ipahub.validated";
    public const string SignedInAtKey = ".ipahub.signedin";

    public static void MarkValidated(AuthenticationProperties props, DateTimeOffset now) =>
        props.Items[ValidatedAtKey] = Format(now);

    /// <summary>Starts the absolute lifetime of a new session.</summary>
    public static void MarkSignedIn(AuthenticationProperties props, DateTimeOffset now) =>
        props.Items[SignedInAtKey] = Format(now);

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
        var principal = context.Principal;
        var id = principal is null ? null : SecurityPrincipals.UserId(principal);

        // Absolute lifetime first: it needs no database and must hold even between re-validations.
        var signedIn = Read(context.Properties, SignedInAtKey);
        var maxAge = options.Value.MaxSessionHours > 0 ? TimeSpan.FromHours(options.Value.MaxSessionHours) : (TimeSpan?)null;
        if (signedIn is { } start && maxAge is { } max && now - start >= max)
        {
            log.LogInformation("Ended the session of user {UserId}: it reached its maximum lifetime", id);
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(SecuritySchemes.Cookie);
            return;
        }

        if (signedIn is null)
        {
            // Sessions issued before the absolute lifetime existed: start counting now.
            MarkSignedIn(context.Properties, now);
            context.ShouldRenew = true;
        }

        var interval = TimeSpan.FromSeconds(Math.Max(0, options.Value.RevalidateSeconds));
        if (Read(context.Properties, ValidatedAtKey) is { } last && now - last < interval && now >= last)
            return;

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
        if (!current.SequenceEqual(actual, StringComparer.Ordinal) || principal!.HasClaim("amr", "mfa") != user.MfaEnabled
            || SecurityPrincipals.MustChangePassword(principal) != user.MustChangePassword)
            context.ReplacePrincipal(SecurityPrincipals.ForUser(user));

        MarkValidated(context.Properties, now);
        context.ShouldRenew = true;
    }

    private static string Format(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset? Read(AuthenticationProperties props, string key) =>
        props.Items.TryGetValue(key, out var raw)
        && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value)
            ? value
            : null;

    private static bool StampEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
