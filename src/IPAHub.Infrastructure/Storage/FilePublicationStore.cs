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
    /// <summary>Upper bound on the bytes all sealed publication generations take together (files and their .gz/.br
    /// siblings). <see cref="FilePublicationStore.Prune"/> deletes the oldest generations beyond it, never the current
    /// one. 0 or less: no size bound. Default 2 GiB.</summary>
    public long MaxPublicationBytes { get; set; } = DefaultMaxPublicationBytes;
    /// <summary>Rollback points <see cref="FilePublicationStore.Prune"/> keeps besides the newest generations (within the
    /// size bound): every generation built in the last <see cref="RecentRollbackWindow"/>, and the first generation of
    /// each UTC hour for this many hours, so a rollback can reach the last good generation past a burst of republishes.
    /// 0: neither.</summary>
    public int RollbackAnchorHours { get; set; } = 24;

    public const long DefaultMaxPublicationBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>With <see cref="RollbackAnchorHours"/> above 0, every generation built this recently is kept (within the
    /// size bound): a bad export noticed within this window can be rolled back to the generation just before it.</summary>
    public static readonly TimeSpan RecentRollbackWindow = TimeSpan.FromHours(1);

    /// <summary>A staging directory older than this is a build that crashed; <see cref="FilePublicationStore.Prune"/>
    /// removes it.</summary>
    public static readonly TimeSpan AbandonedStagingAge = TimeSpan.FromHours(1);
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
    private readonly long _maxBytes;
    private readonly int _anchorHours;
    private readonly Lock _lock = new();
    private (DateTime Stamp, string? Generation) _cached;
    private (DateTime Stamp, GenerationSwitch? Switch) _cachedSwitch;

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,120}(/[a-z0-9][a-z0-9._-]{0,120}){0,3}$", RegexOptions.CultureInvariant)]
    internal static partial Regex SafePath();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeGeneration();

    /// <summary>Name of the file in a staging directory that records when the build started (UTC, round-trip format), so
    /// an abandoned build is recognised by the store's clock on every filesystem. It starts with a dot, which
    /// <see cref="SafePath"/> never allows, so it cannot clash with a published file; <see cref="IPublicationStaging.Seal"/>
    /// removes it before the generation is sealed.</summary>
    internal const string StagingStartedFile = ".started";

    /// <summary>The store over <see cref="StorageOptions.Root"/>.</summary>
    public FilePublicationStore(IOptions<StorageOptions> options, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _maxBytes = options.Value.MaxPublicationBytes;
        _anchorHours = Math.Max(0, options.Value.RollbackAnchorHours);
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
        File.WriteAllText(Path.Combine(dir, StagingStartedFile), _clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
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

    /// <summary>
    /// Deletes generations nobody needs any more and returns how many were deleted. Kept:
    /// <list type="bullet">
    /// <item>the current generation: never deleted, not even over the size bound;</item>
    /// <item>the newest <paramref name="keep"/> (at least 1), the generation the last switch replaced (served for a grace
    /// window and the nearest rollback target), and, with <see cref="StorageOptions.RollbackAnchorHours"/> above 0, every
    /// generation built in the last <see cref="StorageOptions.RecentRollbackWindow"/> and the first generation of each of
    /// the last <see cref="StorageOptions.RollbackAnchorHours"/> UTC hours (rollback points that survive a burst of
    /// republishes);</item>
    /// </list>
    /// then, while all generations together exceed <see cref="StorageOptions.MaxPublicationBytes"/>, the oldest of the
    /// kept ones other than the current (the replaced generation last), so the size bound may delete generations among
    /// the newest <paramref name="keep"/>.
    /// The rollback pin needs no lookup here: the only caller (PublicationService) prunes after a publication, under the
    /// publication lock, and a publication only proceeds once the pin is released or already holds nothing but the
    /// current generation; a rollback pins the generation it makes current under the same lock.
    /// Staging directories abandoned for over <see cref="StorageOptions.AbandonedStagingAge"/> (a crash mid-build) are
    /// removed too.
    /// </summary>
    public int Prune(int keep)
    {
        var removed = PruneGenerations(keep);

        var cutoff = _clock.GetUtcNow().UtcDateTime - StorageOptions.AbandonedStagingAge;
        foreach (var dir in Directory.EnumerateDirectories(_staging))
            if (StagingStarted(dir) < cutoff)
                try { Directory.Delete(dir, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        return removed;
    }

    /// <summary>When the build in a staging directory started: the time <see cref="Begin"/> recorded in it, else (a
    /// directory without a readable record) its last write time.</summary>
    internal static DateTime StagingStarted(string dir)
    {
        try
        {
            var marker = Path.Combine(dir, StagingStartedFile);
            if (File.Exists(marker) && DateTime.TryParse(File.ReadAllText(marker).Trim(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at))
                return DateTime.SpecifyKind(at, DateTimeKind.Utc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable: fall back to the directory's own time.
        }

        return Directory.GetLastWriteTimeUtc(dir);
    }

    private int PruneGenerations(int keep)
    {
        var all = ListGenerations(); // newest first
        var current = CurrentGeneration();
        var previous = LastSwitch()?.Previous;

        var kept = new HashSet<string>(StringComparer.Ordinal);
        if (current is not null) kept.Add(current);
        foreach (var gen in all.Take(Math.Max(1, keep))) kept.Add(gen);
        if (previous is not null) kept.Add(previous);
        foreach (var gen in RollbackPoints(all)) kept.Add(gen);

        var removed = 0;
        var remaining = new List<string>(all.Count);
        foreach (var gen in all)
        {
            if (kept.Contains(gen)) remaining.Add(gen);
            else if (TryDeleteGeneration(gen)) removed++;
            else remaining.Add(gen);
        }

        if (_maxBytes <= 0) return removed;
        var sizes = remaining.ToDictionary(g => g, GenerationBytes, StringComparer.Ordinal);
        var total = sizes.Values.Sum();
        // Oldest first; the generation the last switch replaced is still served for its grace window, so it goes last.
        foreach (var gen in remaining.Where(g => g != current)
                     .OrderBy(g => g == previous ? 1 : 0).ThenBy(g => g, StringComparer.Ordinal))
        {
            if (total <= _maxBytes) break;
            if (!TryDeleteGeneration(gen)) continue;
            total -= sizes[gen];
            removed++;
        }

        return removed;
    }

    /// <summary>Rollback points (none when <see cref="StorageOptions.RollbackAnchorHours"/> is 0): every generation built
    /// in the last <see cref="StorageOptions.RecentRollbackWindow"/>, and the hourly anchors.</summary>
    private IEnumerable<string> RollbackPoints(IReadOnlyList<string> generations)
    {
        if (_anchorHours == 0) return [];
        var recentSince = _clock.GetUtcNow().UtcDateTime - StorageOptions.RecentRollbackWindow;
        return generations.Where(g => GenerationTime(g) >= recentSince).Concat(RollbackAnchors(generations));
    }

    /// <summary>The first (oldest) generation of each of the last <see cref="StorageOptions.RollbackAnchorHours"/> UTC
    /// hours, the current hour included. A generation's hour comes from its name (yyyyMMddTHHmmss-…), else from its
    /// directory's last write time.</summary>
    private IEnumerable<string> RollbackAnchors(IReadOnlyList<string> generations)
    {
        if (_anchorHours == 0) yield break;
        var now = _clock.GetUtcNow().UtcDateTime;
        var thisHour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
        var oldestAnchor = thisHour.AddHours(-(_anchorHours - 1));
        var seen = new HashSet<DateTime>();
        foreach (var gen in generations.Select(g => (Name: g, At: GenerationTime(g)))
                     .Where(g => g.At >= oldestAnchor).OrderBy(g => g.At).ThenBy(g => g.Name, StringComparer.Ordinal))
        {
            var hour = new DateTime(gen.At.Year, gen.At.Month, gen.At.Day, gen.At.Hour, 0, 0, DateTimeKind.Utc);
            if (seen.Add(hour)) yield return gen.Name;
        }
    }

    /// <summary>When a generation was built: the timestamp its name starts with (PublicationService names generations
    /// yyyyMMddTHHmmss-r{revision}-{random}), else its directory's last write time.</summary>
    internal DateTime GenerationTime(string generation)
    {
        if (generation.Length >= 15 && DateTime.TryParseExact(generation[..15], "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at))
            return DateTime.SpecifyKind(at, DateTimeKind.Utc);
        return Directory.GetLastWriteTimeUtc(Path.Combine(_generations, generation));
    }

    /// <summary>Bytes a sealed generation takes on disk: every file in it, the .gz and .br siblings included.</summary>
    internal long GenerationBytes(string generation)
    {
        var dir = Path.Combine(_generations, generation);
        try
        {
            return new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private bool TryDeleteGeneration(string generation)
    {
        try
        {
            Directory.Delete(Path.Combine(_generations, generation), recursive: true);
            return true;
        }
        catch (IOException)
        {
            // A file may be open by a reader; the next prune retries.
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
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
            File.Delete(Path.Combine(dir, StagingStartedFile)); // build bookkeeping, not part of the generation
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
