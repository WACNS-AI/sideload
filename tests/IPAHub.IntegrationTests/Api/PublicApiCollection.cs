namespace IPAHub.IntegrationTests.Api;

/// <summary>
/// The API tests boot the real host many times. Host start-up in Program.cs is not safe to run concurrently (Serilog's
/// bootstrap logger is a process-wide static frozen during start-up; a host failed with "The entry point exited without
/// ever building an IHost" when two classes booted hosts at the same moment). This collection never runs in parallel
/// with other test classes.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PublicApiCollection
{
    public const string Name = "Public API (serial host)";
}
