using System.Text.RegularExpressions;
using Serilog.Context;

namespace IPAHub.Host.Shared;

/// <summary>Accepts a safe inbound X-Correlation-Id or makes one; echoes it and adds it to every log line (spec §12).</summary>
public static partial class CorrelationId
{
    public const string Header = "X-Correlation-Id";

    [GeneratedRegex("^[A-Za-z0-9._-]{8,64}$")]
    private static partial Regex Safe();

    public static IApplicationBuilder UseCorrelationId(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        var inbound = ctx.Request.Headers[Header].ToString();
        var id = Safe().IsMatch(inbound) ? inbound : Guid.NewGuid().ToString("N");
        ctx.TraceIdentifier = id;
        ctx.Response.Headers[Header] = id;
        using (LogContext.PushProperty("CorrelationId", id))
            await next();
    });
}
