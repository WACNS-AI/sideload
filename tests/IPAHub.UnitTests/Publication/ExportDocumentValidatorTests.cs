using System.Text;
using System.Text.Json;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Exporters;
using IPAHub.UnitTests.Exporters;

namespace IPAHub.UnitTests.Publication;

/// <summary>Spec §11 "validate before switch": the streaming check of each written file.</summary>
public sealed class ExportDocumentValidatorTests
{
    private static void Check(string json, ExportDocumentShape? shape, int expected, int chunk = int.MaxValue)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var v = new ExportDocumentValidator(shape);
        for (var i = 0; i < bytes.Length; i += chunk) v.Append(bytes.AsSpan(i, Math.Min(chunk, bytes.Length - i)));
        v.Complete(expected, "repo.test.json");
    }

    private const string Valid = """{"name":"S","identifier":"com.x","sourceURL":"https://x/repo.json","apps":[{"a":[1,{"b":[]}]},{"c":"]"}],"news":[]}""";

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1)]
    [InlineData(7)]
    public void A_document_of_the_right_shape_and_count_passes_in_any_chunking(int chunk) =>
        Check(Valid, ExportDocumentShape.SourceWithApps, 2, chunk);

    [Theory]
    [InlineData("""{"name":"S","identifier":"com.x","sourceURL":"u","apps":[{}""", "not well-formed")]
    [InlineData("""{"name":"S","identifier":"com.x","sourceURL":"u","apps":[]} {}""", "not well-formed")]
    [InlineData("", "not well-formed")]
    [InlineData("""[{"name":"S"}]""", "not a JSON object")]
    [InlineData("""{"name":"S","sourceURL":"u","apps":[]}""", "no top-level \"identifier\"")]
    [InlineData("""{"name":"S","identifier":5,"sourceURL":"u","apps":[]}""", "\"identifier\" is Number")]
    [InlineData("""{"name":"S","identifier":"i","sourceURL":"u","apps":["x"]}""", "expected an object")]
    [InlineData("""{"name":"S","identifier":"i","sourceURL":"u","apps":[{},{},{}]}""", "holds 3 listings but the publication recorded 2")]
    public void A_broken_document_is_rejected_with_the_file_name(string json, string message)
    {
        foreach (var chunk in new[] { int.MaxValue, 3 })
        {
            var ex = Assert.Throws<InvalidDataException>(() => Check(json, ExportDocumentShape.SourceWithApps, 2, chunk));
            Assert.Contains("repo.test.json", ex.Message, StringComparison.Ordinal);
            Assert.Contains(message, ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_token_larger_than_the_buffer_is_read_whole()
    {
        var big = new string('x', 300_000);
        Check($$"""{"name":"{{big}}","identifier":"i","sourceURL":"u","apps":[{"d":"{{big}}"}]}""", ExportDocumentShape.SourceWithApps, 1, 50_000);
    }

    [Fact]
    public void A_large_single_write_is_consumed_in_slices_and_never_copied_whole()
    {
        // About 4 MB of small listings handed over in one span, the way a writer that never flushed would.
        var json = new StringBuilder("""{"name":"S","identifier":"i","sourceURL":"u","apps":[""");
        const int listings = 40_000;
        for (var i = 0; i < listings; i++) json.Append(i == 0 ? "" : ",").Append("{\"name\":\"App\",\"description\":\"").Append('x', 80).Append("\"}");
        json.Append("]}");
        var bytes = Encoding.UTF8.GetBytes(json.ToString());
        Assert.True(bytes.Length > 4_000_000);

        var v = new ExportDocumentValidator(ExportDocumentShape.SourceWithApps);
        v.Append(bytes);
        Assert.True(v.BufferCapacity <= 4 * ExportDocumentValidator.SliceSize, $"buffer grew to {v.BufferCapacity} bytes");
        v.Complete(listings, "repo.big.json");

        // Through the pass-through stream as well.
        var through = new ExportDocumentValidator(ExportDocumentShape.SourceWithApps);
        using (var s = new ValidatingStream(Stream.Null, through)) s.Write(bytes);
        Assert.True(through.BufferCapacity <= 4 * ExportDocumentValidator.SliceSize);
        through.Complete(listings, "repo.big.json");
    }

    [Fact]
    public void Without_a_shape_only_well_formedness_is_checked()
    {
        Check("""[1,2,3]""", null, 99);
        Assert.Throws<InvalidDataException>(() => Check("""[1,2""", null, 0));
    }

    [Fact]
    public void Scarlet_sections_are_optional_and_all_count()
    {
        var shape = new ScarletExporter().Shape;
        Check("""{"META":{"repoName":"S"},"Games":[{},{}],"Other":[{}]}""", shape, 3);
        Check("""{"META":{"repoName":"S"}}""", shape, 0);
        Assert.Throws<InvalidDataException>(() => Check("""{"Games":[{}]}""", shape, 1));
    }

    [Fact]
    public void Every_real_exporter_passes_its_own_shape()
    {
        var snapshot = ExportFixtures.Snapshot();
        var apps = ExportFixtures.Ordered(snapshot);
        ICatalogExporter[] exporters =
        [
            new AltStoreExporter(), new AltStoreFullExporter(), new SideStoreExporter(), new FeatherExporter(), new KSignExporter(),
            new LiveContainerExporter(), new ESignExporter(), new ScarletExporter(),
        ];
        foreach (var exporter in exporters)
        {
            var validator = new ExportDocumentValidator(((IShapedCatalogExporter)exporter).Shape);
            using var sink = new MemoryStream();
            int written;
            using (var output = new ValidatingStream(sink, validator))
                written = exporter is ICountingCatalogExporter c ? c.WriteCounted(output, apps, ExportFixtures.Identity, snapshot) : WriteAll(exporter, output);
            validator.Complete(written, exporter.Key);
            using var doc = JsonDocument.Parse(sink.ToArray()); // the pass-through wrote the same bytes
            Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        }

        int WriteAll(ICatalogExporter e, Stream s)
        {
            e.Write(s, apps, ExportFixtures.Identity, snapshot);
            return apps.Count;
        }
    }
}
