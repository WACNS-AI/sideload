using Xunit.Abstractions;
using Xunit.Sdk;

namespace IPAHub.EndToEnd.Infrastructure;

/// <summary>
/// The site under test. Every test in this project is skipped unless SIDELOAD_E2E_BASE_URL is set (for example
/// https://sideload.wacns.com or http://localhost:5080), so a normal <c>dotnet test</c> run is unchanged.
/// </summary>
public static class LiveSite
{
    public const string BaseUrlVariable = "SIDELOAD_E2E_BASE_URL";
    public const string SkipReason = BaseUrlVariable + " is not set.";

    /// <summary>The base URL without a trailing slash, or null when end-to-end tests are not configured.</summary>
    public static Uri? BaseUrl { get; } = Parse(Environment.GetEnvironmentVariable(BaseUrlVariable));

    public static bool Configured => BaseUrl is not null;

    /// <summary>Scheme and authority without a trailing slash, as <c>window.location.origin</c> reports it.</summary>
    public static string Origin => (BaseUrl ?? throw new InvalidOperationException(SkipReason)).GetLeftPart(UriPartial.Authority);

    /// <summary>Feather and KSign only get an add link for an https feed (contract 4.2), so a plain-http test site has none.</summary>
    public static bool IsHttps => BaseUrl?.Scheme == Uri.UriSchemeHttps;

    public static Uri Url(string path) => new(BaseUrl ?? throw new InvalidOperationException(SkipReason), path);

    public static bool IsSameOrigin(string url) =>
        BaseUrl is not null && Uri.TryCreate(url, UriKind.Absolute, out var u)
        && Uri.Compare(u, BaseUrl, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    private static Uri? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(value.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new InvalidOperationException($"{BaseUrlVariable} must be an absolute http(s) URL, got '{value}'.");
        return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
    }
}

/// <summary>A fact that runs only against a configured live site. Inside the test, <see cref="LiveSkip.Because"/>
/// reports it as skipped (with the reason) when the live data cannot answer its question.</summary>
[XunitTestCaseDiscoverer("IPAHub.EndToEnd.Infrastructure.LiveFactDiscoverer", "IPAHub.EndToEnd")]
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (!LiveSite.Configured) Skip = LiveSite.SkipReason;
    }
}

/// <summary>A theory that runs only against a configured live site.</summary>
public sealed class LiveTheoryAttribute : TheoryAttribute
{
    public LiveTheoryAttribute()
    {
        if (!LiveSite.Configured) Skip = LiveSite.SkipReason;
    }
}

/// <summary>
/// Skips the running <see cref="LiveFactAttribute"/> test with a reason, for a precondition only the live data can
/// answer (for example "no app is listed by two sources"). Use as <c>throw LiveSkip.Because("…")</c>.
/// </summary>
public static class LiveSkip
{
    public static Exception Because(string reason) => new LiveSkipException(reason);
}

/// <summary>Thrown by <see cref="LiveSkip.Because"/>; <see cref="LiveTestCase"/> reports it as a skipped test.</summary>
public sealed class LiveSkipException(string reason) : Exception(reason);

/// <summary>xUnit 2 has no run-time skip, so <see cref="LiveFactAttribute"/> tests run as <see cref="LiveTestCase"/>.</summary>
public sealed class LiveFactDiscoverer(IMessageSink diagnosticMessageSink) : IXunitTestCaseDiscoverer
{
    public IEnumerable<IXunitTestCase> Discover(ITestFrameworkDiscoveryOptions discoveryOptions, ITestMethod testMethod, IAttributeInfo factAttribute) =>
        [new LiveTestCase(diagnosticMessageSink, discoveryOptions.MethodDisplayOrDefault(), discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod)];
}

/// <summary>A fact whose failure with a <see cref="LiveSkipException"/> is reported as "skipped" with that reason.</summary>
public sealed class LiveTestCase : XunitTestCase
{
    [Obsolete("Called by the de-serializer; should only be called by deriving classes for de-serialization purposes")]
    public LiveTestCase()
    {
    }

    public LiveTestCase(IMessageSink diagnosticMessageSink, TestMethodDisplay defaultMethodDisplay, TestMethodDisplayOptions defaultMethodDisplayOptions,
        ITestMethod testMethod)
        : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod)
    {
    }

    public override async Task<RunSummary> RunAsync(IMessageSink diagnosticMessageSink, IMessageBus messageBus, object[] constructorArguments,
        ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource)
    {
        using var bus = new SkipBus(messageBus);
        var summary = await base.RunAsync(diagnosticMessageSink, bus, constructorArguments, aggregator, cancellationTokenSource);
        summary.Failed -= bus.Skipped;
        summary.Skipped += bus.Skipped;
        return summary;
    }

    private sealed class SkipBus(IMessageBus inner) : IMessageBus
    {
        public int Skipped { get; private set; }

        public bool QueueMessage(IMessageSinkMessage message)
        {
            if (message is ITestFailed failed && failed.ExceptionTypes.FirstOrDefault() == typeof(LiveSkipException).FullName)
            {
                Skipped++;
                return inner.QueueMessage(new TestSkipped(failed.Test, failed.Messages.FirstOrDefault() ?? "Skipped by the test."));
            }
            return inner.QueueMessage(message);
        }

        // The inner bus belongs to the runner.
        public void Dispose()
        {
        }
    }
}
