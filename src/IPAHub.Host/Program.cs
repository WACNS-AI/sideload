using IPAHub.Application;
using IPAHub.Host;
using IPAHub.Infrastructure;
using IPAHub.Infrastructure.Persistence;
using Serilog;
using Serilog.Formatting.Compact;

// CLI modes, handled before the web host starts:
//   --healthcheck   probe http://127.0.0.1:8080/health/live, exit 0 if it answers 200 (Docker HEALTHCHECK)
//   --migrate       apply database migrations and exit
if (args.Contains("--healthcheck")) return await HealthProbe.RunAsync();

Log.Logger = new LoggerConfiguration().WriteTo.Console(new CompactJsonFormatter()).CreateBootstrapLogger();
try
{
    var builder = WebApplication.CreateBuilder(args.Where(a => a != "--migrate").ToArray());
    builder.Host.UseSerilog((ctx, services, cfg) => cfg
        .ReadFrom.Configuration(ctx.Configuration)
        .Enrich.FromLogContext()
        .WriteTo.Console(new CompactJsonFormatter()));

    builder.Services.AddIpaHubApplication(builder.Configuration);
    builder.Services.AddIpaHubInfrastructure(builder.Configuration);
    builder.Services.AddIpaHubHost(builder.Configuration, builder.Environment);

    var app = builder.Build();

    if (args.Contains("--migrate"))
    {
        var applied = await app.Services.GetRequiredService<MigrationRunner>().MigrateAsync(CancellationToken.None);
        Log.Information("Applied {Count} migrations", applied);
        return 0;
    }

    if (app.Configuration.GetValue("Database:MigrateOnStart", true))
        await app.Services.GetRequiredService<MigrationRunner>().MigrateAsync(CancellationToken.None);

    await app.Services.RunStartupTasksAsync(CancellationToken.None);

    app.UseIpaHubPipeline();
    await app.RunAsync();
    return 0;
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    Log.Fatal(ex, "IPAHub stopped unexpectedly");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

public partial class Program;
