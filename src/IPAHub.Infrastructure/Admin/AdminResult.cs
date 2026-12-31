namespace IPAHub.Infrastructure.Admin;

/// <summary>Who performs an admin action. Taken from the authenticated principal by the host.</summary>
public sealed record AdminActor(string Name, long? UserId, string? CorrelationId);

public enum AdminStatus
{
    Ok,
    Invalid,
    NotFound,
    Conflict,
    Forbidden,
}

/// <summary>Outcome of an admin use case. The host maps it to 200/400/404/409 problem details (spec §12).</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000:Do not declare static members on generic types",
    Justification = "Typed factories (AdminResult<T>.NotFound(...)) read naturally at call sites.")]
public sealed record AdminResult<T>(AdminStatus Status, T? Value, string? Error)
{
    public bool IsOk => Status == AdminStatus.Ok;

    public static AdminResult<T> Ok(T value) => new(AdminStatus.Ok, value, null);
    public static AdminResult<T> Invalid(string error) => new(AdminStatus.Invalid, default, error);
    public static AdminResult<T> NotFound(string error) => new(AdminStatus.NotFound, default, error);
    public static AdminResult<T> Conflict(string error) => new(AdminStatus.Conflict, default, error);

    /// <summary>Carries a failure over to another result type.</summary>
    public AdminResult<TOther> As<TOther>() => new(Status, default, Error);
}

/// <summary>Thrown inside a transaction to roll it back and report a non-OK outcome.</summary>
internal sealed class AdminRejection(AdminStatus status, string message) : Exception(message)
{
    public AdminStatus Status { get; } = status;

    public static AdminRejection NotFound(string message) => new(AdminStatus.NotFound, message);
    public static AdminRejection Conflict(string message) => new(AdminStatus.Conflict, message);
    public static AdminRejection Invalid(string message) => new(AdminStatus.Invalid, message);

    public AdminResult<T> ToResult<T>() => new(Status, default, Message);
}
