using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Sources;

/// <summary>Picks an adapter by declared format, or by detection when the source's format is Unknown.</summary>
public sealed class AdapterRegistry(IEnumerable<ISourceAdapter> adapters)
{
    /// <summary>Detection never picks an adapter scoring below this.</summary>
    public const int MinConfidence = 50;

    // Registration order is not stable across modules, so ties are broken by a fixed format order: the most specific
    // and most common schema first.
    private static readonly SourceFormat[] TieBreakOrder =
        [SourceFormat.AltStore, SourceFormat.ESign, SourceFormat.Scarlet, SourceFormat.GitHubReleases, SourceFormat.GitLabReleases, SourceFormat.Telegram];

    private readonly ISourceAdapter[] _adapters = adapters
        .GroupBy(a => a.Format)
        .Select(g => g.First())
        .OrderBy(a => Rank(a.Format))
        .ThenBy(a => a.Format.ToString(), StringComparer.Ordinal)
        .ToArray();

    public IReadOnlyList<ISourceAdapter> All => _adapters;

    public ISourceAdapter? For(SourceFormat format) => _adapters.FirstOrDefault(a => a.Format == format);

    /// <summary>The adapter with the highest detection score of at least <see cref="MinConfidence"/>, or null. Equal
    /// scores go to the earlier format in the fixed tie-break order.</summary>
    public ISourceAdapter? Detect(JsonElement root) => Scores(root).FirstOrDefault(s => s.Score >= MinConfidence).Adapter;

    /// <summary>Every adapter's detection score, best first (tie-break order applied). An adapter that throws while
    /// detecting scores 0.</summary>
    public IReadOnlyList<(ISourceAdapter Adapter, int Score)> Scores(JsonElement root) =>
        _adapters
            .Select((a, i) => (Adapter: a, Score: SafeDetect(a, root), Order: i))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Order)
            .Select(x => (x.Adapter, x.Score))
            .ToList();

    /// <summary>Parses with the declared adapter, falling back to detection when the format is Unknown.</summary>
    public ParsedSource Parse(SourceFormat declared, JsonElement root, ParseLimits limits, AdapterContext? context = null)
    {
        ISourceAdapter? adapter;
        if (declared == SourceFormat.Unknown)
        {
            adapter = Detect(root);
            if (adapter is null) throw new SourceFormatException("No adapter recognises this document.");
        }
        else
        {
            adapter = For(declared);
            if (adapter is null) throw new SourceFormatException($"No adapter is registered for the {declared} format.");
        }

        return adapter.Parse(root, limits, context);
    }

    private static int Rank(SourceFormat f)
    {
        var i = Array.IndexOf(TieBreakOrder, f);
        return i < 0 ? TieBreakOrder.Length : i;
    }

    private static int SafeDetect(ISourceAdapter a, JsonElement root)
    {
        try
        {
            return Math.Clamp(a.Detect(root), 0, 100);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or OverflowException)
        {
            return 0;
        }
    }
}
