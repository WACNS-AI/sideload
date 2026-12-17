using System.Reflection;
using IPAHub.Domain;
using IPAHub.Host.Security;
using IPAHub.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Security;

/// <summary>
/// Regression: a cookie session had no absolute lifetime, so sliding renewal kept a copied cookie alive for as long as
/// it was used. <see cref="SessionCookieEvents"/> now ends a session <see cref="SecurityOptions.MaxSessionHours"/> after
/// sign-in, before (and without) the database re-validation.
/// </summary>
public sealed class SessionLifetimeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly UserRecord User = new()
    {
        Id = 7,
        UserName = "lifetime-user",
        PasswordHash = "x",
        SecurityStamp = "stamp",
        Roles = [Role.Operator],
    };

    private static (SessionCookieEvents Events, CookieValidatePrincipalContext Context) Arrange(
        DateTimeOffset? signedInAt, DateTimeOffset validatedAt, int maxSessionHours = 24)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddAuthentication(SecuritySchemes.Cookie).AddCookie(SecuritySchemes.Cookie);
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };

        var props = new AuthenticationProperties();
        SessionCookieEvents.MarkValidated(props, validatedAt);
        if (signedInAt is { } at) SessionCookieEvents.MarkSignedIn(props, at);
        var ticket = new AuthenticationTicket(SecurityPrincipals.ForUser(User), props, SecuritySchemes.Cookie);
        var context = new CookieValidatePrincipalContext(http,
            new AuthenticationScheme(SecuritySchemes.Cookie, null, typeof(CookieAuthenticationHandler)), new CookieAuthenticationOptions(), ticket);

        var options = Options.Create(new SecurityOptions { RevalidateSeconds = 60, MaxSessionHours = maxSessionHours });
        var events = new SessionCookieEvents(UnusedUserStore.Create(), new FakeTimeProvider(Now), options, NullLogger<SessionCookieEvents>.Instance);
        return (events, context);
    }

    [Fact]
    public async Task A_session_older_than_the_maximum_lifetime_ends_even_between_revalidations()
    {
        var (events, context) = Arrange(signedInAt: Now.AddHours(-24), validatedAt: Now.AddSeconds(-5));
        await events.ValidatePrincipal(context);
        Assert.Null(context.Principal);
        Assert.Contains(context.HttpContext.Response.Headers.SetCookie, c => c?.Contains("expires=Thu, 01 Jan 1970", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task A_session_within_the_maximum_lifetime_is_kept()
    {
        var (events, context) = Arrange(signedInAt: Now.AddHours(-23).AddMinutes(-59), validatedAt: Now.AddSeconds(-5));
        await events.ValidatePrincipal(context);
        Assert.NotNull(context.Principal);
        Assert.False(context.ShouldRenew);
    }

    [Fact]
    public async Task A_session_issued_before_the_limit_existed_starts_counting_now()
    {
        var (events, context) = Arrange(signedInAt: null, validatedAt: Now.AddSeconds(-5));
        await events.ValidatePrincipal(context);
        Assert.NotNull(context.Principal);
        Assert.True(context.ShouldRenew);
        Assert.Equal(Now, DateTimeOffset.Parse(context.Properties.Items[SessionCookieEvents.SignedInAtKey]!, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task A_zero_maximum_disables_the_absolute_lifetime()
    {
        var (events, context) = Arrange(signedInAt: Now.AddDays(-30), validatedAt: Now.AddSeconds(-5), maxSessionHours: 0);
        await events.ValidatePrincipal(context);
        Assert.NotNull(context.Principal);
    }

    [Fact]
    public void Defaults_use_the_product_name_and_a_one_day_session_cap()
    {
        var options = new SecurityOptions();
        Assert.Equal("Sideload by WACNS", options.TotpIssuer);
        Assert.Equal(SecurityOptions.DefaultTotpIssuer, options.TotpIssuer);
        Assert.Equal(24, options.MaxSessionHours);
    }

    /// <summary>The paths under test never reach the database; any store call fails the test.</summary>
    public class UnusedUserStore : DispatchProxy
    {
        public static IUserStore Create() => Create<IUserStore, UnusedUserStore>();

        protected override object Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException($"Unexpected IUserStore.{targetMethod?.Name} call.");
    }
}
