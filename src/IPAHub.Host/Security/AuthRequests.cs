namespace IPAHub.Host.Security;

/// <summary>POST /api/v1/auth/mfa/setup: the current password re-authenticates the session before a new secret is
/// issued (a failure counts toward the sign-in lockout).</summary>
public sealed record MfaSetupRequest(string Password);

/// <summary>POST /api/v1/auth/mfa/enable → 204: the current password plus a code from the secret issued by setup.
/// Supersedes the code-only <c>IPAHub.Contracts.Admin.MfaEnableRequest</c>.</summary>
public sealed record MfaEnableWithPasswordRequest(string Password, string Code);

/// <summary>GET /api/v1/auth/me: <c>IPAHub.Contracts.Admin.MeDto</c> plus <paramref name="Scopes"/>, the scopes of an
/// API key (empty for signed-in users, whose access comes from <paramref name="Roles"/>).</summary>
public sealed record MeResponse(long Id, string UserName, IReadOnlyList<string> Roles, bool MfaEnabled, string CsrfToken, IReadOnlyList<string> Scopes);
