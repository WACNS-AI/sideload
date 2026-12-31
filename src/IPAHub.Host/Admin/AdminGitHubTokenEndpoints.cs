using IPAHub.Contracts.Admin;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.Admin;

namespace IPAHub.Host.Admin;

/// <summary>GitHub token routes under /api/v1/admin/github-tokens. Reading needs admin.read; every change needs admin.owner.</summary>
internal static class AdminGitHubTokenEndpoints
{
    public const string Tokens = "/github-tokens";

    internal static void MapGitHubTokens(RouteGroupBuilder g)
    {
        g.MapGet(Tokens, async (AdminGitHubTokenService svc, CancellationToken ct) => Results.Ok(await svc.ListAsync(ct)))
            .Doc<IReadOnlyList<GitHubTokenDto>>("List stored GitHub tokens by name and last characters. The tokens are never returned.");

        var owner = g.MapGroup(Tokens).RequireAuthorization(Policies.Owner);
        owner.MapPost("", async (AddGitHubTokenRequest body, AdminGitHubTokenService svc, HttpContext ctx, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.AddAsync(body, AdminHttp.Actor(ctx), ct), t => Results.Json(t, statusCode: StatusCodes.Status201Created)))
            .Doc<GitHubTokenDto>("Store a GitHub token without scopes, after checking it with GitHub.", StatusCodes.Status201Created, [400, 409]);
        owner.MapPost("/{id:long}/check", async (long id, ReasonRequest body, AdminGitHubTokenService svc, HttpContext ctx, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.CheckAsync(id, body?.Reason, AdminHttp.Actor(ctx), ct)))
            .Doc<GitHubTokenDto>("Check a stored token with GitHub again.", problems: [400, 404, 409]);
        owner.MapDelete("/{id:long}", async (long id, string? reason, AdminGitHubTokenService svc, HttpContext ctx, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.RemoveAsync(id, reason, AdminHttp.Actor(ctx), ct), _ => Results.NoContent()))
            .DocNoContent("Remove a stored token.", 400, 404);
    }
}
