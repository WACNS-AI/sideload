using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using IPAHub.Application.Ports;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Storage;

public sealed class StorageOptions
{
    public const string Section = "Storage";
    /// <summary>Root for publications and source snapshots. Must be one filesystem so renames are atomic.</summary>
    public string Root { get; set; } = "data";
    /// <summary>Raw source snapshots kept per source (newest first).</summary>
    public int SnapshotsPerSource { get; set; } = 5;
}

/// <summary>
/// Generations on disk (spec §11):
///   {root}/publications/staging/{gen}/…   being written
///   {root}/publications/generations/{gen}/… sealed, immutable
///   {root}/publications/current            text file naming the live generation, replaced atomically by rename
///   {root}/publications/previous           the last switch: the generation it replaced and when (see <see cref="LastSwitch"/>)
/// Every file is written with .gz and .br siblings so the host can serve pre-compressed bytes.
/// </summary>
public sealed partial class FilePublicationStore : IPublicationStore, IGenerationSwitchLog
{
    private readonly string _root;
    private readonly string _staging;
    private readonly string _generations;
    private readonly string _pointer;
    private readonly string _previous;
    private readonly TimeProvider _clock;
    private readonly Lock _lock = new();
    private (DateTime Stamp, string? Generation) _cached;
    private (DateTime Stamp, GenerationSwitch? Switch) _cachedSwitch;

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,120}(/[a-z0-9][a-z0-9._-]{0,120}){0,3}$", RegexOptions.CultureInvariant)]
    internal static partial Regex SafePath();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeGeneration();

    public FilePublicationStore(IOptions<StorageOptions> options, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _root = Path.GetFullPath(Path.Combine(options.Value.Root, "publications"));
        _staging = Path.Combine(_root, "staging");
        _generations = Path.Combine(_root, "generations");
        _pointer = Path.Combine(_root, "current");
        _previous = Path.Combine(_root, "previous");
        Directory.CreateDirectory(_staging);
        Directory.CreateDirectory(_generations);
    }

    public IPublicationStaging Begin(string generation)
    {
        Guard(generation);
        var dir = Path.Combine(_staging, generation);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Directory.CreateDirectory(dir);
        return new Staging(this, generation, dir);
    }

    public string? CurrentGeneration()
    {
        lock (_lock)
        {
            if (!File.Exists(_pointer)) return null;
            var stamp = File.GetLastWriteTimeUtc(_pointer);
            if (stamp == _cached.Stamp && _cached.Generation is not null) return _cached.Generation;
            var gen = File.ReadAllText(_pointer).Trim();
            if (!SafeGeneration().IsMatch(gen) || !Directory.Exists(Path.Combine(_generations, gen))) return null;
            _cached = (stamp, gen);
            return gen;
        }
    }

    public void Activate(string generation)
    {
        Guard(generation);
        if (!Directory.Exists(Path.Combine(_generations, generation)))
            throw new InvalidOperationException($"Generation {generation} does not exist.");
        lock (_lock)
        {
            // Record which generation this switch replaces, before the switch: a reader that sees the new pointer also
            // sees the record. /g/{previous}/ is served only for a short grace window after this moment.
            var replaced = File.Exists(_pointer) ? File.ReadAllText(_pointer).Trim() : null;
            if (replaced is not null && replaced != generation && SafeGeneration().IsMatch(replaced))
                WriteAtomically(_previous, replaced + "\n" + generation + "\n" +
                    _clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            WriteAtomically(_pointer, generation); // rename(2): atomic on the same filesystem
            _cached = default;
            _cachedSwitch = default;
        }
    }

    /// <summary>The most recent switch between two different generations, or null if there has been none. A record
    /// that does not describe the switch to the generation now current is ignored.</summary>
    public GenerationSwitch? LastSwitch()
    {
        var current = CurrentGeneration();
        lock (_lock)
        {
            if (current is null || !File.Exists(_previous)) return null;
            var stamp = File.GetLastWriteTimeUtc(_previous);
            if (stamp != _cachedSwitch.Stamp || _cachedSwitch.Switch is null)
                _cachedSwitch = (stamp, ParseSwitch(File.ReadAllText(_previous)));
            var sw = _cachedSwitch.Switch;
            return sw is not null && sw.Current == current ? sw : null;
        }
    }

    private static GenerationSwitch? ParseSwitch(string text)
    {
        var parts = text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !SafeGeneration().IsMatch(parts[0]) || !SafeGeneration().IsMatch(parts[1])) return null;
        if (!DateTime.TryParse(parts[2], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at))
            return null;
        return new GenerationSwitch(parts[0], parts[1], new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)));
    }

    private static void WriteAtomically(string path, string content)
    {
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }

    public bool Exists(string generation) => SafeGeneration().IsMatch(generation) && Directory.Exists(Path.Combine(_generations, generation));

    public string? ResolveCurrent(string relativePath)
    {
        var gen = CurrentGeneration();
        return gen is null ? null : Resolve(gen, relativePath);
    }

    public string? Resolve(string generation, string relativePath)
    {
        if (!SafePath().IsMatch(relativePath) || relativePath.Contains("..", StringComparison.Ordinal)) return null;
        if (!SafeGeneration().IsMatch(generation)) return null;
        var full = Path.GetFullPath(Path.Combine(_generations, generation, relativePath));
        var baseDir = Path.GetFullPath(Path.Combine(_generations, generation)) + Path.DirectorySeparatorChar;
        return full.StartsWith(baseDir, StringComparison.Ordinal) && File.Exists(full) ? full : null;
    }

    public IReadOnlyList<string> ListGenerations() =>
        Directory.EnumerateDirectories(_generations).Select(Path.GetFileName).Where(n => n is not null).Select(n => n!)
            .OrderByDescending(n => n, StringComparer.Ordinal).ToList();

    public int Prune(int keep)
    {
        var current = CurrentGeneration();
        var removed = 0;
        foreach (var gen in ListGenerations().Skip(Math.Max(1, keep)))
        {
            if (gen == current) continue;
            try
            {
                Directory.Delete(Path.Combine(_generations, gen), recursive: true);
                removed++;
            }
            catch (IOException)
            {
                // A file may be open by a reader; the next prune retries.
            }
        }

        // Abandoned staging directories (crash mid-build) older than an hour.
        foreach (var dir in Directory.EnumerateDirectories(_staging))
            if (Directory.GetCreationTimeUtc(dir) < DateTime.UtcNow.AddHours(-1))
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }

        return removed;
    }

    private static void Guard(string generation)
    {
        if (!SafeGeneration().IsMatch(generation)) throw new ArgumentException("Unsafe generation name.", nameof(generation));
    }

    private sealed class Staging(FilePublicationStore store, string generation, string dir) : IPublicationStaging
    {
        private bool _sealed;
        public string Generation => generation;

        public (long Size, string Sha256) WriteFile(string relativePath, Action<Stream> write)
        {
            if (_sealed) throw new InvalidOperationException("Generation is sealed.");
            if (!SafePath().IsMatch(relativePath) || relativePath.Contains("..", StringComparison.Ordinal))
                throw new ArgumentException($"Unsafe path {relativePath}.", nameof(relativePath));
            var full = Path.Combine(dir, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            using (var fs = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                write(fs);

            using var sha = SHA256.Create();
            long size;
            using (var input = File.OpenRead(full))
            {
                size = input.Length;
                using var gz = new FileStream(full + ".gz", FileMode.CreateNew);
                using var br = new FileStream(full + ".br", FileMode.CreateNew);
                using (var gzs = new GZipStream(gz, CompressionLevel.SmallestSize))
                using (var brs = new BrotliStream(br, CompressionLevel.Optimal))
                {
                    var buffer = new byte[1 << 16];
                    int n;
                    while ((n = input.Read(buffer)) > 0)
                    {
                        sha.TransformBlock(buffer, 0, n, null, 0);
                        gzs.Write(buffer, 0, n);
                        brs.Write(buffer, 0, n);
                    }
                }

                sha.TransformFinalBlock([], 0, 0);
            }

            return (size, Convert.ToHexStringLower(sha.Hash!));
        }

        public void Seal()
        {
            if (_sealed) return;
            var target = Path.Combine(store._generations, generation);
            if (Directory.Exists(target)) throw new InvalidOperationException($"Generation {generation} already exists.");
            Directory.Move(dir, target);
            _sealed = true;
        }

        public void Dispose()
        {
            if (!_sealed && Directory.Exists(dir))
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
