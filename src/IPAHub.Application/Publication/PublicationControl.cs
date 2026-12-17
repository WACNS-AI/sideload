using IPAHub.Application.Ports;

namespace IPAHub.Application.Publication;

/// <summary>
/// A rollback pin (spec §11 rollback, §15 "bad export" runbook): while it is set and still names the current
/// publication, neither the scheduler nor the publisher replaces that generation. It is set by a rollback and removed by
/// an operator (unpin), or automatically when a takedown, exclusion or source revocation recorded after the pinned
/// generation was built makes it ineligible ("Emergency takedown overrides rollback eligibility").
/// </summary>
public sealed record PublicationPin(long PublicationId, DateTimeOffset PinnedAt, string? PinnedBy);

/// <summary>
/// Cross-instance coordination of publication: a lock that serializes building and activating a generation with a
/// rollback, the persisted rollback pin, and the moderation check that decides whether an earlier generation may still
/// be served. Implemented over MySQL (GET_LOCK, SystemSettings, ModerationActions, Sources).
/// </summary>
public interface IPublicationControl
{
    /// <summary>Takes the publication lock, waiting at most <paramref name="wait"/>. Returns null when another
    /// publication or rollback still holds it. Dispose the result to release the lock.</summary>
    Task<IAsyncDisposable?> TryLockAsync(TimeSpan wait, CancellationToken ct);

    /// <summary>The current pin, or null when publication is not pinned.</summary>
    Task<PublicationPin?> GetPinAsync(CancellationToken ct);

    /// <summary>Sets (or replaces) the pin.</summary>
    Task SetPinAsync(PublicationPin pin, CancellationToken ct);

    /// <summary>Removes the pin only while it still names <paramref name="publicationId"/>, so a pin set concurrently by
    /// another rollback is never removed by mistake. Returns whether a pin was removed.</summary>
    Task<bool> ClearPinAsync(long publicationId, CancellationToken ct);

    /// <summary>Why <paramref name="publication"/> may no longer be served: an unreversed takedown or exclusion recorded
    /// after it was built, or a source it was built with that is no longer publishable. Null when it may be served.</summary>
    Task<string?> RevokedSinceAsync(PublicationRecord publication, CancellationToken ct);
}

/// <summary>What the scheduler should do about publication on this tick.</summary>
public enum PublishGate
{
    /// <summary>Not pinned: publish when the catalog has been dirty long enough.</summary>
    Open,

    /// <summary>Pinned to the current generation by a rollback: do not publish.</summary>
    Held,

    /// <summary>Publish now: the live generation is missing on disk, or a pin was released because a takedown,
    /// exclusion or source revocation made the pinned generation ineligible.</summary>
    PublishNow,
}
