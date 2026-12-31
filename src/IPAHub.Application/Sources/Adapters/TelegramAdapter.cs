using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Sources.Adapters;

/// <summary>The document Sideload itself writes for a Telegram channel (ADR 0016).</summary>
public sealed record TelegramDocument(string Name, string? About, string? Website, IReadOnlyList<TelegramDocumentFile> Files);

/// <summary>One app file of the channel, with a download address: the stored copy, or the address the post links to.</summary>
public sealed record TelegramDocumentFile(string BundleId, string Name, string Version, string? Build, string? MinOS, string Url, long? Size,
    string? Sha256, string? IconUrl, string? Text, DateTimeOffset PostedAt);

/// <summary>
/// Reads <see cref="TelegramDocument"/>. Files with the same bundle ID and app name are versions of one entry, newest post
/// first. It never detects its format: an upstream document that looks like it is not ours. The modification type is only ever
/// the administrator's statement in the source's settings.
/// </summary>
public sealed class TelegramAdapter : ISourceAdapter
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public SourceFormat Format => SourceFormat.Telegram;
    public string Version => "telegram/1";
    public int Detect(JsonElement root) => 0;

    public ParsedSource Parse(JsonElement root, ParseLimits limits, AdapterContext? context = null)
    {
        context ??= AdapterContext.Empty;
        TelegramDocument? document = null;
        try
        {
            if (root.ValueKind == JsonValueKind.Object) document = root.Deserialize<TelegramDocument>(Json);
        }
        catch (JsonException)
        {
        }

        if (document?.Files is null) throw new SourceFormatException("Not a Telegram channel document.");
        var entries = document.Files
            .Where(f => BundleIdentifier.IsValid(f.BundleId) && JsonRead.UrlValue(f.Url) is not null)
            .GroupBy(f => (Bundle: BundleIdentifier.Canonical(f.BundleId), f.Name))
            .Take(limits.MaxEntries)
            .Select(g =>
            {
                var files = g.OrderByDescending(f => f.PostedAt).ToList();
                return new ParsedEntry
                {
                    Name = g.Key.Name,
                    BundleId = files[0].BundleId,
                    ExternalEntryId = files[0].BundleId,
                    Developer = context.Developer,
                    IconUrl = files.Select(f => f.IconUrl).FirstOrDefault(i => i is not null),
                    CategoryHint = context.Category,
                    ModificationHint = context.Modification,
                    Versions = files.Take(limits.MaxVersionsPerEntry)
                        .Select(f => new ParsedVersion(f.Version, f.Build, f.PostedAt, f.Url, f.Size, f.MinOS, f.Sha256, f.Text)).ToList(),
                };
            }).ToList();
        return new ParsedSource(Format, Version, new ParsedSourceMeta(document.Name, null, document.About, null, document.Website, "telegram"),
            entries, [], []);
    }
}
