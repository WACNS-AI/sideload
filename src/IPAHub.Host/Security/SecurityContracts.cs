namespace IPAHub.Host.Security;

// Auth DTOs that IPAHub.Contracts does not define (owned by the security module).

/// <summary>GET /api/v1/auth/csrf.</summary>
public sealed record CsrfTokenDto(string Token);

/// <summary>POST /api/v1/auth/mfa/setup: shown once; the secret is not retrievable afterwards.</summary>
public sealed record MfaSetupDto(string Secret, string OtpAuthUri);

/// <summary>POST /api/v1/auth/mfa/enable.</summary>
public sealed record MfaEnableRequest(string Code);

/// <summary>POST /api/v1/auth/mfa/disable: requires the password and a current code.</summary>
public sealed record MfaDisableRequest(string Password, string Code);
