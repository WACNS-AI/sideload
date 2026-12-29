namespace IPAHub.Contracts.Admin;

// GitHub API tokens (/api/v1/admin/github-tokens). The token is write-only: stored encrypted, and never returned, logged
// or audited. Reading needs admin.read; every change is Owner only.

public static class GitHubTokenLimits
{
    public const int NameMax = 100;
    public const int TokenMax = 255;
    public const int MaxTokens = 10;
    /// <summary>A classic (ghp_) or fine-grained (github_pat_) personal access token.</summary>
    public const string Pattern = "^(ghp_|github_pat_)[A-Za-z0-9_]{20,240}$";
}

/// <summary>A stored token. <c>Hint</c> is its last four characters. <c>Readable</c> is false when it can no longer be
/// decrypted: it is then not used and has to be added again.</summary>
public sealed record GitHubTokenDto(long Id, string Name, string Hint, bool Readable, bool CheckOk, string CheckMessage, DateTimeOffset CheckedAt,
    DateTimeOffset CreatedAt, ProxyUsageDto Usage);

/// <summary>POST /github-tokens (Owner) → 201. The token is checked with GitHub first.</summary>
public sealed record AddGitHubTokenRequest(string Name, string Token, string Reason)
{
    /// <summary>Never prints the token.</summary>
    public override string ToString() => $"AddGitHubTokenRequest {{ Name = {Name} }}";
}
