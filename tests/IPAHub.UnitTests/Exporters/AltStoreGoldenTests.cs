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

    internal const string AltStoreSha = "3c55d43fdd23e6e35185d6a6cf2c504ed5657c6d00a4d3462872b731902e11c2";
}
