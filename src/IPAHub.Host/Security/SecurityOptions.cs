namespace IPAHub.Host.Security;

/// <summary>Section "Admin": the initial owner account.</summary>
public sealed class AdminBootstrapOptions
{
    public const string Section = "Admin";
    public const string OwnerUserName = "owner";

    /// <summary>Password for the "owner" account created when no Owner exists. Environment: Admin__InitialPassword.
    /// Required (≥ 12 characters) outside Development/Testing whenever no Owner exists. Change it after first sign-in.</summary>
    public string? InitialPassword { get; set; }
}

/// <summary>Section "Security".</summary>
public sealed class SecurityOptions
{
    public const string Section = "Security";

    /// <summary>How often a cookie session is re-checked against Users.SecurityStamp, IsDisabled and roles.</summary>
    public int RevalidateSeconds { get; set; } = 60;

    /// <summary>Minimum time between LastUsedAt writes for one API key.</summary>
    public int ApiKeyTouchSeconds { get; set; } = 300;

    /// <summary>Issuer shown in authenticator apps.</summary>
    public string TotpIssuer { get; set; } = "IPAHub";
}
