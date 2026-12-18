using System.Text.Json;

namespace IPAHub.Application.Publication.Exporters;

/// <summary>
/// KSign (Nyasami/Ksign) is built on Feather and decodes sources with the same AltSourceKit (ASRepository.swift),
/// which reads the AltStore <c>versions[]</c> shape and the ESign-style flat app fields (<c>version</c>,
/// <c>versionDate</c>, <c>versionDescription</c>, <c>downloadURL</c>, <c>size</c>). This export writes both, so the
/// latest build is described in ESign style and the history in AltStore style. Unlike Feather, KSign's decoder treats
/// <c>iconURL</c> as optional, and AltSourceKit decodes dates optionally, so an unknown icon or release date is
/// omitted. Duplicate bundle IDs are not rejected, so every variant is kept. Unknown sizes are omitted. See docs/compatibility.md. Not tested on devices.
/// </summary>
public sealed class KSignExporter : AltStoreExporter
{
    public override string Key => "ksign";
    public override string AdapterVersion => "ksign-export/2";
    protected override bool UniqueBundleIds => false;
    protected override bool UnknownSizeAsZero => false;
    protected override bool RequireVersionDates => false;
    protected override bool RequireIcon => false;

    protected override void WriteLatestExtras(Utf8JsonWriter w, ExportVersion latest)
    {
        if (latest.Changelog is not null) w.WriteString("versionDescription", latest.Changelog);
    }
}
