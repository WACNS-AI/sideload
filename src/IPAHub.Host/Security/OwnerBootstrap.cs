using IPAHub.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace IPAHub.Host.Security;

/// <summary>
/// Start-up task: when no user holds the Owner role, creates (or re-arms) the account "owner" with
/// Admin:InitialPassword. Outside Development/Testing a missing or short (&lt; 12 characters) password stops start-up.
/// Idempotent: once an Owner exists it does nothing. Logs that it happened, never the password.
/// The account is not marked "must change password" (unlike users an owner creates or resets): whoever set
/// Admin:InitialPassword already holds it. It should still be changed under Your account after the first sign-in.
/// </summary>
public sealed class OwnerBootstrap(
    IUserStore users,
    PasswordService passwords,
    IOptions<AdminBootstrapOptions> options,
    IHostEnvironment env,
    TimeProvider clock,
    ILogger<OwnerBootstrap> log) : IStartupTask
{
    public async Task RunAsync(CancellationToken ct)
    {
        if (await users.AnyOwnerAsync(ct)) return;

        var password = options.Value.InitialPassword;
        var relaxed = env.IsDevelopment() || env.IsEnvironment("Testing");
        if (string.IsNullOrEmpty(password))
        {
            if (relaxed)
            {
                log.LogWarning("No Owner account exists and Admin:InitialPassword is not set; skipping owner bootstrap");
                return;
            }

            throw new InvalidOperationException(
                "No Owner account exists. Set Admin:InitialPassword (at least 12 characters) to create the initial 'owner' account.");
        }

        if (!relaxed && PasswordService.Validate(password) is { } problem)
            throw new InvalidOperationException("Admin:InitialPassword is not acceptable: " + problem);

        var created = await users.BootstrapOwnerAsync(AdminBootstrapOptions.OwnerUserName, passwords.Hash(password), clock.GetUtcNow(), ct);
        if (created)
            log.LogWarning("Created the initial Owner account '{UserName}' from Admin:InitialPassword; change its password and enable MFA",
                AdminBootstrapOptions.OwnerUserName);
    }
}
