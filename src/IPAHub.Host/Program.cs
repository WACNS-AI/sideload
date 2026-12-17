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

// Logging never touches the process-wide Serilog Log.Logger: each host owns its logger (AddSerilog with
// preserveStaticLogger), and start-up failures go to a local console logger. Several hosts can therefore run in one
// process (WebApplicationFactory in the integration tests) without freezing or closing each other's logger.
await using var startupLog = new LoggerConfiguration().WriteTo.Console(new CompactJsonFormatter()).CreateLogger();
try
{
    var builder = WebApplication.CreateBuilder(args.Where(a => a != "--migrate").ToArray());
    builder.Services.AddSerilog((services, cfg) => cfg
            .ReadFrom.Configuration(services.GetRequiredService<IConfiguration>())
            .Enrich.FromLogContext()
            .WriteTo.Console(new CompactJsonFormatter()),
        preserveStaticLogger: true);

    builder.Services.AddIpaHubApplication(builder.Configuration);
    builder.Services.AddIpaHubInfrastructure(builder.Configuration);
    builder.Services.AddIpaHubHost(builder.Configuration, builder.Environment);

    var app = builder.Build();

    if (args.Contains("--migrate"))
    {
        var applied = await app.Services.GetRequiredService<MigrationRunner>().MigrateAsync(CancellationToken.None);
        app.Logger.LogInformation("Applied {Count} migrations", applied);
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
    startupLog.Fatal(ex, "IPAHub stopped unexpectedly");
    return 1;
}

public partial class Program;
