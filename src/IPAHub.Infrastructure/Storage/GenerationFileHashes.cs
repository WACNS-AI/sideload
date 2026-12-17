using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using IPAHub.Application.Ports;
using Microsoft.Extensions.Logging;

namespace IPAHub.Infrastructure.Storage;

/// <summary>
/// SHA-256 of the uncompressed bytes of a published file, for content-based ETags: a file that is byte-identical in two
/// generations has the same hash, so a conditional GET still gets 304 after a new publication. Hashes come from the
/// generation's manifest.json (written at seal time); a file the manifest does not list (manifest.json itself) is hashed
/// once. Generations are immutable, so results are cached; the cache holds a few generations only.
/// </summary>
public sealed class GenerationFileHashes(IPublicationStore store, ILogger<GenerationFileHashes> log)
{
    private const int MaxGenerations = 4;
    private const int MaxHashedFiles = 64;

    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> _manifests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _hashed = new(StringComparer.Ordinal);

    /// <summary>Lower-case hex SHA-256 of <paramref name="file"/> in <paramref name="generation"/>, whose full path is
    /// <paramref name="fullPath"/> (from <see cref="IPublicationStore.Resolve"/>).</summary>
    public string Sha256(string generation, string file, string fullPath)
    {
        if (Manifest(generation).TryGetValue(file, out var sha)) return sha;
        if (_hashed.TryGetValue(fullPath, out sha)) return sha;
        using (var input = File.OpenRead(fullPath)) sha = Convert.ToHexStringLower(SHA256.HashData(input));
        if (_hashed.Count >= MaxHashedFiles) _hashed.Clear();
        _hashed[fullPath] = sha;
        return sha;
    }

    private IReadOnlyDictionary<string, string> Manifest(string generation)
    {
        if (_manifests.TryGetValue(generation, out var map)) return map;
        map = Load(generation);
        if (_manifests.Count >= MaxGenerations) _manifests.Clear();
        _manifests[generation] = map;
        return map;
    }

    private Dictionary<string, string> Load(string generation)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var path = store.Resolve(generation, "manifest.json");
        if (path is null) return map;
        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
                foreach (var f in files.EnumerateArray())
                    if (f.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String &&
                        f.TryGetProperty("sha256", out var s) && s.ValueKind == JsonValueKind.String &&
                        s.GetString() is { Length: 64 } hex && hex.All(Uri.IsHexDigit))
                        map[p.GetString()!] = hex.ToLowerInvariant();
        }
        catch (JsonException ex)
        {
            // Unreadable manifest: every file is hashed from its bytes instead.
            log.LogWarning(ex, "manifest.json of generation {Generation} is not valid JSON; hashing files directly", generation);
            map.Clear();
        }

        return map;
    }
}
