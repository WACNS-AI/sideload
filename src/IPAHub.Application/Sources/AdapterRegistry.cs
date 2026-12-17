using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Sources;

/// <summary>Picks an adapter by declared format, or by detection when the source's format is Unknown.</summary>
public sealed class AdapterRegistry(IEnumerable<ISourceAdapter> adapters)
{
    private readonly ISourceAdapter[] _adapters = adapters.ToArray();

    public IReadOnlyList<ISourceAdapter> All => _adapters;

    public ISourceAdapter? For(SourceFormat format) => _adapters.FirstOrDefault(a => a.Format == format);

    /// <summary>The adapter with the highest detection score of at least 50, or null.</summary>
    public ISourceAdapter? Detect(JsonElement root)
    {
        ISourceAdapter? best = null;
        var bestScore = 49;
        foreach (var a in _adapters)
        {
            var s = a.Detect(root);
            if (s > bestScore)
            {
                best = a;
                bestScore = s;
            }
        }

        return best;
    }

    /// <summary>Parses with the declared adapter, falling back to detection when the format is Unknown.</summary>
    public ParsedSource Parse(SourceFormat declared, JsonElement root, ParseLimits limits)
    {
        var adapter = declared == SourceFormat.Unknown ? Detect(root) : For(declared);
        if (adapter is null) throw new SourceFormatException("No adapter recognises this document.");
        return adapter.Parse(root, limits);
    }
}
