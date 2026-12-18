namespace IPAHub.Application.Publication.Custom;

/// <summary>
/// Applies an <see cref="ExportFilter"/> to listings read one at a time, holding at most <c>Limit + chunkSize</c>
/// listings instead of the whole catalog. Every <paramref name="chunkSize"/> listings it folds what it holds through
/// <see cref="ExportFilter.Apply"/> and keeps only that result. This gives exactly the result of one
/// <see cref="ExportFilter.Apply"/> over all listings because <see cref="ExportFilter.Apply"/> keeps or drops each
/// listing on its own, then takes the first <c>Limit</c> by a total order — so the top <c>Limit</c> of the whole is the
/// top <c>Limit</c> of the kept tops — and applying it again to its own output changes nothing.
/// </summary>
public static class StreamingFilter
{
    public const int DefaultChunkSize = 2_000;

    public static async Task<IReadOnlyList<ExportApp>> ApplyAsync(ExportFilter filter, CatalogSnapshot header, IAsyncEnumerable<ExportApp> listings,
        CancellationToken ct, int chunkSize = DefaultChunkSize)
    {
        if (filter.Limit is not { } limit)
            throw new ArgumentException("Only a filter with a limit can be applied to streamed listings in bounded memory.", nameof(filter));
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, 1);

        var held = new List<ExportApp>(Math.Min(limit + chunkSize, 16_384));
        await foreach (var app in listings.WithCancellation(ct))
        {
            held.Add(app);
            if (held.Count >= limit + chunkSize) held = [.. filter.Apply(header with { Apps = held })];
        }

        return filter.Apply(header with { Apps = held });
    }
}
