using System.Globalization;
using System.Text.RegularExpressions;
using IPAHub.Application.Ports;
using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Http.Proxies;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.Infrastructure.Admin;

/// <summary>The GitHub tokens managed from the admin API. A token is stored only after GitHub accepted it and it proved to
/// be without private access. Every change is audited in its own transaction, without the token.</summary>
public sealed partial class AdminGitHubTokenService(Db db, GitHubTokenStore store, OutboundExits exits, IGitHubTokenChecker checker, IAuditLog audit,
    TimeProvider clock)
{
    public const string TargetType = "GitHubToken";

    [GeneratedRegex(GitHubTokenLimits.Pattern)]
    private static partial Regex Shape();

    public async Task<IReadOnlyList<GitHubTokenDto>> ListAsync(CancellationToken ct) => (await store.ListAsync(ct)).Select(ToDto).ToList();

    public async Task<AdminResult<GitHubTokenDto>> AddAsync(AddGitHubTokenRequest req, AdminActor actor, CancellationToken ct)
    {
        if (req is null) return AdminResult<GitHubTokenDto>.Invalid("A request body is required.");
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<GitHubTokenDto>.Invalid(reasonError);
        var name = req.Name?.Trim() ?? "";
        if (name.Length is 0 or > GitHubTokenLimits.NameMax || name.Any(char.IsControl))
            return AdminResult<GitHubTokenDto>.Invalid($"name must be 1 to {GitHubTokenLimits.NameMax} characters.");
        var token = req.Token?.Trim() ?? "";
        if (!Shape().IsMatch(token)) return AdminResult<GitHubTokenDto>.Invalid("token must be a GitHub personal access token (it starts with ghp_ or github_pat_).");
        if (name.Contains(token, StringComparison.Ordinal) || req.Reason.Contains(token, StringComparison.Ordinal))
            return AdminResult<GitHubTokenDto>.Invalid("Do not put the token into the name or the reason.");

        var check = await checker.CheckAsync(token, ct);
        if (!check.Ok) return AdminResult<GitHubTokenDto>.Invalid(check.Message + ".");
        try
        {
            var id = await db.InTransactionAsync(async (c, tx) =>
            {
                var rows = await store.ListAsync(c, tx, ct);
                if (rows.Any(r => r.Token == token)) throw AdminRejection.Conflict("This token is already stored.");
                if (rows.Count >= GitHubTokenLimits.MaxTokens) throw AdminRejection.Conflict($"At most {GitHubTokenLimits.MaxTokens} tokens can be stored.");
                var now = clock.GetUtcNow();
                var newId = await store.InsertAsync(c, tx, name, token, check, now, ct);
                await audit.AuditAsync(c, tx, actor, "github-token.add", TargetType, Text(newId), req.Reason, null, new { Name = name }, now);
                return newId;
            }, ct);
            store.Changed();
            return await GetAsync(id, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<GitHubTokenDto>();
        }
    }

    /// <summary>Checks a stored token again and keeps the result. A token that fails stays stored, but is not used.</summary>
    public async Task<AdminResult<GitHubTokenDto>> CheckAsync(long id, string? reason, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(reason) is { } reasonError) return AdminResult<GitHubTokenDto>.Invalid(reasonError);
        var row = (await store.ListAsync(ct)).FirstOrDefault(r => r.Id == id);
        if (row is null) return Missing(id);
        if (row.Token is null) return AdminResult<GitHubTokenDto>.Conflict("The stored token can no longer be read. Remove it and add it again.");
        var check = await checker.CheckAsync(row.Token, ct);
        await db.InTransactionAsync(async (c, tx) =>
        {
            await GitHubTokenStore.SaveCheckAsync(c, tx, id, check, ct);
            await audit.AuditAsync(c, tx, actor, "github-token.check", TargetType, Text(id), reason!, null, new { row.Name, check.Ok }, check.At);
            return 0;
        }, ct);
        store.Changed();
        return await GetAsync(id, ct);
    }

    public async Task<AdminResult<bool>> RemoveAsync(long id, string? reason, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(reason) is { } reasonError) return AdminResult<bool>.Invalid(reasonError);
        var removed = await db.InTransactionAsync(async (c, tx) =>
        {
            var row = (await store.ListAsync(c, tx, ct)).FirstOrDefault(r => r.Id == id);
            if (row is null) return false;
            await GitHubTokenStore.DeleteAsync(c, tx, id, ct);
            await audit.AuditAsync(c, tx, actor, "github-token.remove", TargetType, Text(id), reason!, new { row.Name }, null, clock.GetUtcNow());
            return true;
        }, ct);
        if (!removed) return Missing(id).As<bool>();
        store.Changed();
        return AdminResult<bool>.Ok(true);
    }

    private async Task<AdminResult<GitHubTokenDto>> GetAsync(long id, CancellationToken ct) =>
        (await store.ListAsync(ct)).FirstOrDefault(r => r.Id == id) is { } row ? AdminResult<GitHubTokenDto>.Ok(ToDto(row)) : Missing(id);

    private static AdminResult<GitHubTokenDto> Missing(long id) => AdminResult<GitHubTokenDto>.NotFound($"GitHub token {id} does not exist.");

    private GitHubTokenDto ToDto(StoredGitHubToken t)
    {
        var s = exits.Status(OutboundExits.TokenKeyOf(t.Id));
        return new GitHubTokenDto(t.Id, t.Name, t.Hint, t.Token is not null, t.Check.Ok, t.Check.Message, t.Check.At, t.CreatedAt,
            new ProxyUsageDto(s.RestingUntil, s.Calls, s.Problems, s.LastProblem));
    }

    private static string Text(long id) => id.ToString(CultureInfo.InvariantCulture);
}
