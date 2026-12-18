namespace IPAHub.Application.Publication.Exporters;

/// <summary>
/// AltStore-format document that keeps every variant, even when several share a bundle ID (repo.full.json). It is not
/// an AltStore source in practice: AltStore Classic/PAL refuses a whole source that lists one bundle ID twice
/// (FetchSourceOperation, <c>duplicateBundleID</c>), and the catalog keeps distinct mods of one app as separate listings
/// (spec §8, e.g. YouTube and YouTube (uYou+)), so AltStore rejects this file whenever the catalog holds two variants of
/// one bundle ID, which a real catalog does. SideStore keeps the first listing of each bundle ID and drops the rest.
/// AltStore and SideStore users should add repo.json (or repo.sidestore.json); clients that tolerate duplicate bundle
/// IDs (LiveContainer, Feather, KSign) have their own files, which also keep every variant. This file serves readers
/// that want every listing in the AltStore v2 shape (aggregators, scripts), and follows the AltStore field rules
/// (<see cref="AltStoreExporter.RequireVersionDates"/>, <see cref="AltStoreExporter.RequireIcon"/>).
/// </summary>
public sealed class AltStoreFullExporter : AltStoreExporter
{
    public override string Key => "altstore-full";
    public override string AdapterVersion => "altstore-full-export/1";
    protected override bool UniqueBundleIds => false;
}
