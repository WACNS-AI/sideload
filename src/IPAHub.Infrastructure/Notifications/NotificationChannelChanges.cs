namespace IPAHub.Infrastructure.Notifications;

/// <summary>
/// Change counter for notification channels. Every admin change bumps it after its commit; the database outage alerter
/// compares it with the value of its last refresh and reloads its cached channel list on the next probe while the
/// database is reachable, instead of waiting for the periodic refresh. Other processes still pick changes up through
/// that periodic refresh. <see cref="Shared"/> is the process-wide instance; tests may use their own.
/// </summary>
public sealed class NotificationChannelChanges
{
    public static NotificationChannelChanges Shared { get; } = new();

    private long _version;

    public long Version => Interlocked.Read(ref _version);

    public void Bump() => Interlocked.Increment(ref _version);
}
