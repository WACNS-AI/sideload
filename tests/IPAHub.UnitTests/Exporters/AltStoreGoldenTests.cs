using IPAHub.Application.Publication.Exporters;

namespace IPAHub.UnitTests.Exporters;

/// <summary>Pins the AltStore exporters' output so the shared base used by the other installers cannot change it.</summary>
public class AltStoreGoldenTests
{
    [Fact]
    public void Altstore_matches_golden() => ExportFixtures.AssertGolden("altstore.json", ExportFixtures.Export(new AltStoreExporter()));

    [Fact]
    public void Altstore_full_matches_golden() =>
        ExportFixtures.AssertGolden("altstore-full.json", ExportFixtures.Export(new AltStoreFullExporter()));

    [Fact]
    public void Altstore_raw_bytes_are_stable()
    {
        // Byte-level pin of the exact serialization (property order, compact form, escaping).
        var bytes = ExportFixtures.Export(new AltStoreExporter());
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        Assert.True(AltStoreSha == sha, $"The AltStore serialization changed; new SHA-256: {sha}");
    }

    internal const string AltStoreSha = "e0fefd7acbe76ce67787e18231626515cc2c61be05e9177cf9f07e03f1885c8f";
}
