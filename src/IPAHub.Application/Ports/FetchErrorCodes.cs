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
}
