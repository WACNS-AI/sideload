using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Application.Sources.Adapters;
using IPAHub.Domain;
using IPAHub.Infrastructure.Icons;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Telegram;

/// <summary>Builds a channel's document from the database: the files that were read and can be downloaded, either from
/// Sideload (<see cref="TelegramDownloads"/>) or from the address the post links to.</summary>
public sealed partial class TelegramDocuments(TelegramStore store, AppIconFiles icons, IOptions<PublicationOptions> publication) : ITelegramDocuments
{
    [GeneratedRegex(@"(https?://)?(www\.)?(t|telegram)\.me/(\+|joinchat/)\S+|tg://join\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Invitations();

    public async Task<FetchResponse> GetAsync(SourceRecord source, CancellationToken ct)
    {
        var channel = (await store.ChannelsAsync(ct)).FirstOrDefault(c => c.SourceId == source.Id);
        if (channel?.ErrorCode is { } code && TelegramSyncService.PermanentErrors.Contains(code))
            return new FetchResponse { Status = FetchStatus.Failed, ErrorCode = code, ErrorMessage = channel.ErrorMessage, Permanent = true };
        if (channel?.ScannedAt is null)
            return new FetchResponse
            {
                Status = FetchStatus.Failed, ErrorCode = FetchErrorCodes.TelegramNotScanned,
                ErrorMessage = channel?.ErrorMessage ?? "The channel has not been read yet. Check the Telegram page.",
            };

        // What is public about a private channel is its name and its files, not how to get in.
        var isPrivate = TelegramChannelUrl.TryParsePrivate(source.CanonicalUrl, out _, out _);
        var site = publication.Value.BaseUrl.TrimEnd('/');
        var files = (await store.FilesAsync(source.Id, ct))
            .Where(f => f.RemovedAt is null && f.ReadState == TelegramReadStates.Read)
            .Select(f => (File: f, Url: f.LinkUrl ?? (f.InTelegram || f.InCloud ? $"{site}/files/{f.FileKey}" : null)))
            .Where(x => x.Url is not null)
            .Select(x => new TelegramDocumentFile(x.File.BundleId!, x.File.AppName!, x.File.Version!, x.File.Build, x.File.MinOS, x.Url!, x.File.SizeBytes,
                null, x.File.IconHash is { } icon && icons.Find(icon) is not null ? $"{site}/icons/{icon}.png" : null,
                isPrivate && x.File.PostText is { } text ? Invitations().Replace(text, "") : x.File.PostText, new DateTimeOffset(DateTime.SpecifyKind(x.File.PostedAt, DateTimeKind.Utc))))
            .ToList();
        var body = JsonSerializer.SerializeToUtf8Bytes(new TelegramDocument(channel.Title ?? source.Name, isPrivate ? null : channel.About,
            isPrivate ? null : source.CanonicalUrl, files), TelegramAdapter.Json);
        return new FetchResponse { Status = FetchStatus.Ok, Body = body, ContentHash = Convert.ToHexStringLower(SHA256.HashData(body)), BytesRead = body.Length };
    }
}
