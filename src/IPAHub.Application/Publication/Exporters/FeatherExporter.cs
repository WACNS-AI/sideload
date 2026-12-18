namespace IPAHub.Application.Publication.Exporters;

/// <summary>
/// Feather (khcrysalis/Feather), which decodes sources with its AltSourceKit (ASRepository.swift): AltStore v2 with
/// tolerant optional fields, but a required app <c>iconURL</c> (a missing icon fails the whole source). Apps without
/// an icon get the repository icon, or the generic placeholder icon when none is configured. <c>size</c> and the
/// version <c>date</c> are optional there, so unknown sizes and release dates are omitted.
/// AltSourceKit keys apps by bundle ID plus download URL and does not reject duplicate bundle IDs, so every variant is
/// kept. See docs/compatibility.md. Not tested on devices.
/// </summary>
public sealed class FeatherExporter : AltStoreExporter
{
    public override string Key => "feather";
    public override string AdapterVersion => "feather-export/1";
    protected override bool UniqueBundleIds => false;
    protected override bool RequireIcon => true;
    protected override bool UnknownSizeAsZero => false;
    protected override bool RequireVersionDates => false;
}
