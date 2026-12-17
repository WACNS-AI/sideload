namespace IPAHub.Application.Publication.Exporters;

/// <summary>
/// AltStore-format file that keeps every variant, even when several share a bundle ID (repo.full.json). Installers
/// that enforce unique bundle IDs may reject or collapse duplicates; use repo.json for those.
/// </summary>
public sealed class AltStoreFullExporter : AltStoreExporter
{
    public override string Key => "altstore-full";
    public override string AdapterVersion => "altstore-full-export/1";
    protected override bool UniqueBundleIds => false;
}
