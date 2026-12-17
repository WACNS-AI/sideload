using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IPAHub.Application.Normalization;
using IPAHub.Application.Sources;
using IPAHub.Domain;

namespace IPAHub.UnitTests.Adapters;

/// <summary>
/// Deterministic, seeded mutation fuzzing of every fixture through every adapter (directly and via detection), with and
/// without an adapter context, and on through the normalizer. Only <see cref="SourceFormatException"/> (unusable root)
/// and <see cref="JsonException"/> (unparseable text) may escape.
/// </summary>
public class FuzzTests
{
    private const string LoneValue = "__LONE_SURROGATE_VALUE__";
    private const string LoneKey = "__LONE_SURROGATE_KEY__";

    private static readonly (string Folder, string File)[] Fixtures =
        [("altstore", "basic.json"), ("esign", "basic.json"), ("scarlet", "basic.json"), ("github", "releases.json")];

    private static readonly ListingNormalizer Normalizer = new(new Classifier());

    public static TheoryData<int> Seeds => new() { 1, 7, 42, 1337, 2026 };

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Structural_mutations_never_throw_unexpected_exceptions(int seed)
    {
        var rng = new Random(seed);
        foreach (var (folder, file) in Fixtures)
        {
            var original = AdapterFixtures.Text(folder, file);
            for (var i = 0; i < 150; i++)
            {
                var node = JsonNode.Parse(original)!;
                var mutations = rng.Next(1, 8);
                for (var m = 0; m < mutations; m++) node = Mutate(node, rng, 0);
                var text = node.ToJsonString()
                    .Replace($"\"{LoneValue}\"", "\"\\ud800x\"", StringComparison.Ordinal)
                    .Replace($"\"{LoneKey}\"", "\"\\udc00k\"", StringComparison.Ordinal);
                RunAll(text, $"{folder}/{file} seed {seed} iteration {i}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Text_mutations_never_throw_unexpected_exceptions(int seed)
    {
        var rng = new Random(seed);
        foreach (var (folder, file) in Fixtures)
        {
            var original = AdapterFixtures.Text(folder, file);
            for (var i = 0; i < 150; i++)
            {
                var sb = new StringBuilder(original);
                var edits = rng.Next(1, 6);
                for (var e = 0; e < edits && sb.Length > 1; e++)
                {
                    var pos = rng.Next(sb.Length);
                    switch (rng.Next(4))
                    {
                        case 0: sb.Remove(pos, 1); break;
                        case 1: sb.Insert(pos, "{}[],:\"\\0-e9"[rng.Next(12)]); break;
                        case 2: sb[pos] = (char)rng.Next(32, 127); break;
                        default: sb.Length = pos; break;
                    }
                }

                RunAll(sb.ToString(), $"{folder}/{file} text seed {seed} iteration {i}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Invalid_utf8_bytes_never_throw_unexpected_exceptions(int seed)
    {
        // Ingestion parses raw bytes, so invalid UTF-8 can reach JsonDocument (it rejects most at parse time).
        var rng = new Random(seed);
        foreach (var (folder, file) in Fixtures)
        {
            var original = Encoding.UTF8.GetBytes(AdapterFixtures.Text(folder, file));
            for (var i = 0; i < 150; i++)
            {
                var bytes = (byte[])original.Clone();
                var edits = rng.Next(1, 4);
                for (var e = 0; e < edits; e++)
                {
                    // Prefer positions inside string tokens: just after a quote.
                    var pos = rng.Next(bytes.Length);
                    var quote = Array.IndexOf(bytes, (byte)'"', pos);
                    if (quote >= 0 && quote + 1 < bytes.Length) pos = quote + 1;
                    bytes[pos] = (byte)(rng.Next(4) switch { 0 => 0xFF, 1 => 0xC0, 2 => 0xED, _ => rng.Next(0x80, 0x100) });
                }

                RunAllBytes(bytes, $"{folder}/{file} utf8 seed {seed} iteration {i}");
            }
        }
    }

    [Theory]
    [InlineData("""{"apps":[{"name":"\ud800","bundleIdentifier":"org.example.a","version":"\udfff","downloadURL":"https://x.example.org/\ud800.ipa"}]}""")]
    [InlineData("""{"apps":[{"\ud800":1,"name":"A","bundleIdentifier":"org.example.a","version":"1","down":"https://x.example.org/a.ipa","versionDate":99999999999999999}]}""")]
    [InlineData("""{"apps":[{"name":"A","bundleIdentifier":"org.example.a","version":"1","down":"https://x.example.org/a.ipa","versionDate":-99999999999999999,"size":-1e308}]}""")]
    [InlineData("""{"META":{"repoName":"\udc00"},"\ud800":[{"name":"A","bundleID":"org.example.a","version":"1","down":"https://x.example.org/a.ipa"}]}""")]
    [InlineData("""[{"tag_name":"\ud800","assets":[{"name":"\ud800.ipa","browser_download_url":"https://x.example.org/a.ipa","digest":"sha256:\ud800"}],"published_at":1e400}]""")]
    [InlineData("""{"apps":[{"name":"A","bundleIdentifier":"org.example.a","versions":[{"version":"1","downloadURL":"https://x.example.org/a.ipa","date":"2026-01-01T00:00:00+99:00"}]}]}""")]
    public void Known_edge_seeds(string json) => RunAll(json, json);

    private static readonly JsonDocumentOptions IngestionOptions =
        new() { MaxDepth = 64, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    private static void RunAll(string text, string label) => RunAllBytes(Encoding.UTF8.GetBytes(text), label);

    private static void RunAllBytes(byte[] bytes, string label)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(bytes, IngestionOptions);
        }
        catch (JsonException)
        {
            return;
        }

        using (doc)
        {
            var registry = AdapterFixtures.Registry();
            foreach (var adapter in AdapterFixtures.All())
            {
                var score = Guard(() => adapter.Detect(doc.RootElement), label);
                Assert.InRange(score, 0, 100);
                foreach (var ctx in new[] { null, AdapterFixtures.GitHubContext })
                {
                    var parsed = Guard(() => adapter.Parse(doc.RootElement, ParseLimits.Default, ctx), label);
                    if (parsed is not null) Check(parsed, label);
                }
            }

            foreach (var format in Enum.GetValues<SourceFormat>())
            {
                var parsed = Guard(() => registry.Parse(format, doc.RootElement, ParseLimits.Default, AdapterFixtures.GitHubContext), label);
                if (parsed is not null) Check(parsed, label);
            }
        }
    }

    private static void Check(ParsedSource parsed, string label)
    {
        foreach (var e in parsed.Entries)
        {
            Assert.True(BundleIdentifier.IsValid(e.BundleId), label);
            Assert.False(string.IsNullOrWhiteSpace(e.Name), label);
            Assert.NotEmpty(e.Versions);
            foreach (var v in e.Versions)
            {
                Assert.True(v.SizeBytes is null or > 0, label);
                Assert.True(v.DownloadUrl is null || v.DownloadUrl.StartsWith("https://", StringComparison.Ordinal), label);
            }

            Assert.True(e.IconUrl is null || e.IconUrl.StartsWith("https://", StringComparison.Ordinal), label);
            Assert.All(e.Screenshots, s => Assert.StartsWith("https://", s));
            if (e.RawJson is not null) JsonDocument.Parse(e.RawJson).Dispose();
        }

        Assert.All(parsed.LinkedSources, s => Assert.StartsWith("https://", s));
        // Adapter output must be safe for the next stage too.
        Normalizer.Normalize(parsed.Entries);
    }

    /// <summary>Runs <paramref name="f"/>; SourceFormatException means "unusable root" (allowed) and yields default.</summary>
    private static T? Guard<T>(Func<T> f, string label)
    {
        try
        {
            return f();
        }
        catch (SourceFormatException)
        {
            return default;
        }
        catch (Exception ex)
        {
            Assert.Fail($"{ex.GetType().Name} on {label}: {ex}");
            return default;
        }
    }

    private static JsonNode? RandomValue(Random rng, int depth)
    {
        switch (rng.Next(16))
        {
            case 0: return null;
            case 1: return JsonValue.Create(rng.Next(2) == 0);
            case 2: return JsonValue.Create(-rng.NextInt64(1, long.MaxValue));
            case 3: return JsonValue.Create(rng.NextInt64());
            case 4: return JsonValue.Create(rng.NextDouble() * 1e300);
            case 5: return JsonValue.Create(new string('x', rng.Next(10_000, 40_000)));
            case 6: return JsonValue.Create("javascript:alert(1)");
            case 7: return JsonValue.Create("https://user:pw@evil.example.org/a.ipa");
            case 8: return JsonValue.Create("http://plain.example.org/a.ipa");
            case 9: return JsonValue.Create(LoneValue);
            case 10: return JsonValue.Create("2026-13-45T99:99:99Z");
            case 11: return JsonValue.Create("\u0000\u202e\u200b<script>");
            case 12 when depth < 20: return new JsonArray(RandomValue(rng, depth + 1), RandomValue(rng, depth + 1));
            case 13 when depth < 20: return new JsonObject { [LoneKey] = RandomValue(rng, depth + 1), ["versions"] = RandomValue(rng, depth + 1) };
            case 14: return JsonValue.Create("not.a valid bundle");
            default: return JsonValue.Create(rng.Next(-5, 5));
        }
    }

    /// <summary>Applies one random mutation somewhere in the tree. Returns the (possibly replaced) root.</summary>
    private static JsonNode Mutate(JsonNode node, Random rng, int depth)
    {
        switch (node)
        {
            case JsonObject obj when obj.Count > 0 && depth < 12 && rng.Next(3) != 0:
            {
                var key = obj.ElementAt(rng.Next(obj.Count)).Key;
                var child = obj[key];
                switch (rng.Next(5))
                {
                    case 0: obj.Remove(key); break;
                    case 1: obj[key] = RandomValue(rng, depth); break;
                    case 2: obj[key + "_dup"] = child?.DeepClone(); break;
                    default:
                        if (child is null) obj[key] = RandomValue(rng, depth);
                        else Mutate(child, rng, depth + 1); // nested calls mutate in place
                        break;
                }

                return obj;
            }
            case JsonArray arr when arr.Count > 0 && depth < 12 && rng.Next(3) != 0:
            {
                var i = rng.Next(arr.Count);
                var child = arr[i];
                switch (rng.Next(5))
                {
                    case 0: arr.RemoveAt(i); break;
                    case 1: arr[i] = RandomValue(rng, depth); break;
                    case 2: arr.Add(child?.DeepClone()); break; // duplicate entry (duplicate bundle IDs)
                    default:
                        if (child is null) arr[i] = RandomValue(rng, depth);
                        else Mutate(child, rng, depth + 1);
                        break;
                }

                return arr;
            }
            default:
                return depth == 0 && rng.Next(10) == 0 ? RandomValue(rng, 0) ?? new JsonObject() : node;
        }
    }
}
