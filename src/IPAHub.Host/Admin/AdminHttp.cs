using System.Globalization;
using System.Security.Claims;
using IPAHub.Infrastructure.Admin;

namespace IPAHub.Host.Admin;

/// <summary>HTTP plumbing for admin endpoints: the acting user and the mapping of use-case outcomes to RFC 9457
/// problem details (spec §12: 400 invalid, 404 absent, 409 conflict).</summary>
internal static class AdminHttp
{
    public static AdminActor Actor(HttpContext ctx)
    {
        var user = ctx.User;
        var name = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) name = "unknown";
        long? id = long.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v > 0
            ? v
            : null;
        return new AdminActor(name, id, ctx.TraceIdentifier);
    }

    public static IResult ToHttp<T>(AdminResult<T> result, Func<T, IResult>? ok = null) => result.Status switch
    {
        AdminStatus.Ok => ok is null ? Results.Ok(result.Value) : ok(result.Value!),
        AdminStatus.Invalid => Problem(StatusCodes.Status400BadRequest, "Invalid request", result.Error),
        AdminStatus.NotFound => Problem(StatusCodes.Status404NotFound, "Not found", result.Error),
        AdminStatus.Conflict => Problem(StatusCodes.Status409Conflict, "Conflict", result.Error),
        _ => Problem(StatusCodes.Status500InternalServerError, "Unexpected outcome", null),
    };

    /// <summary>202 Accepted with a body describing the queued job.</summary>
    public static IResult Accepted<T>(T value) => Results.Json(value, statusCode: StatusCodes.Status202Accepted);

    private static IResult Problem(int status, string title, string? detail) => Results.Problem(statusCode: status, title: title, detail: detail);
}
