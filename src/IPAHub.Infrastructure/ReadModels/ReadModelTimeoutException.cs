namespace IPAHub.Infrastructure.ReadModels;

/// <summary>A public read stopped at the database time limit (<see cref="CatalogQueries.MaxExecutionMilliseconds"/>): its
/// filters made MySQL walk too much of the catalog. The API answers 503 with Retry-After; nothing partial is returned.</summary>
public sealed class ReadModelTimeoutException(Exception inner)
    : Exception("The query exceeded the time limit of the public read models.", inner);
