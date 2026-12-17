namespace IPAHub.Infrastructure.ReadModels;

/// <summary>Invalid client input to a public query (bad filter, limit, cursor or body). The API answers 400 with
/// problem details; <see cref="Parameter"/> names the offending input.</summary>
public sealed class QueryValidationException(string parameter, string message) : Exception(message)
{
    public string Parameter { get; } = parameter;
}
