namespace IPAHub.Application.Ports;

/// <summary>Fetch error codes with a meaning callers act on (the rest are descriptive: timeout, dns, tls, http_4xx, …).
/// <see cref="FetchResponse.Body"/> from the real fetcher never starts with a UTF-8 byte-order mark, and a rate-limited
/// 403 is never <see cref="FetchResponse.Permanent"/>.</summary>
public static class FetchErrorCodes
{
    /// <summary>No free local fetch slot in time; the upstream was never contacted, so it says nothing about the source.</summary>
    public const string LocalQueueTimeout = "local_queue_timeout";
    /// <summary>The upstream asked us to slow down (403 with Retry-After or an exhausted rate-limit quota). Transient.</summary>
    public const string RateLimited = "rate_limited";
    /// <summary>The response body broke off mid-stream (length mismatch, truncated chunked body, reset). Transient.</summary>
    public const string BodyRead = "body_read";
    /// <summary>Every connection for the host (tokens, proxies and direct) is resting; the upstream was not contacted.</summary>
    public const string ExitsResting = "exits_resting";
    /// <summary>The outbound proxies or tokens that were tried failed before the upstream answered.</summary>
    public const string ProxyError = "proxy_error";

    /// <summary>The Telegram channel has not been read yet (no account signed in, or it was added a moment ago).</summary>
    public const string TelegramNotScanned = "telegram_not_scanned";

    /// <summary>True for failures on our side of the upstream: they never count against the source's health.</summary>
    public static bool IsLocal(string? code) => code is LocalQueueTimeout or ExitsResting or ProxyError or TelegramNotScanned;
}
