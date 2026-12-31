namespace IPAHub.Application.Ports;

/// <summary>The document of a Telegram source, built from the posts its sync has stored (ADR 0016). Contacts nobody.</summary>
public interface ITelegramDocuments
{
    Task<FetchResponse> GetAsync(SourceRecord source, CancellationToken ct);
}
