using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.Infrastructure.Http;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.ReadModels;

public sealed class ReportOptions
{
    public const string Section = "Reports";
    /// <summary>Secret mixed into the daily salt of reporter hashes. When empty a random per-process secret is used, so
    /// hashes only link reports within one day and one process lifetime.</summary>
    public string? Salt { get; set; }
}

/// <summary>
/// Pseudonymous reporter key for abuse handling without storing IPs (spec §14: minimize personal data):
/// SHA-256(ip + daily salt), the daily salt being HMAC-SHA256(secret, UTC date). The same client gets the same hash
/// within one UTC day, and nothing links days or recovers the address.
/// </summary>
public sealed class ReporterHasher
{
    private readonly byte[] _secret;
    private readonly TimeProvider _clock;

    public ReporterHasher(IOptions<ReportOptions> options, TimeProvider clock)
    {
        var configured = options.Value.Salt;
        _secret = string.IsNullOrEmpty(configured) ? RandomNumberGenerator.GetBytes(32) : Encoding.UTF8.GetBytes(configured);
        _clock = clock;
    }

    public string Hash(IPAddress? ip)
    {
        var day = _clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var salt = Convert.ToHexStringLower(HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(day)));
        var addr = ip is null ? "unknown" : (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(addr + "|" + salt)));
    }
}

public enum SubmitOutcome
{
    /// <summary>A new discovery candidate was created and queued for validation.</summary>
    Created,
    /// <summary>The URL was already submitted or discovered; the existing candidate is returned (with the same neutral
    /// state and message as <see cref="Created"/>).</summary>
    ExistingCandidate,
    /// <summary>The URL (or an alias of it) is a source the public directory already lists.</summary>
    ListedSource,
}

public sealed record SubmitResult(SubmitOutcome Outcome, SubmitSourceResponse? Response);

/// <summary>
/// Public write paths: source submissions and reports (spec §12). A submission only ever creates a
/// <c>DiscoveryCandidates</c> row (state Discovered, SubmittedBy "public") and a Discovery job; it never creates a
/// source. No IP address is stored.
/// <para>The answer never reveals what the public API does not already show. Only a source the public directory lists
/// (<see cref="PublishedFilter.Source"/>) is answered as already listed. The URL of a pending, quarantined, blocked or
/// retired source (or an alias of one) is handled like any new URL: it becomes a candidate that discovery marks as a
/// duplicate of the existing source, so a probe cannot tell it from an unknown repository. A URL that was already
/// submitted gets the same neutral state and message as a new one, never the candidate's internal review state
/// (Rejected, Duplicate, Approved would each tell something about the operator's sources).</para>
/// </summary>
public sealed class PublicSubmissions(Db db, IJobQueue jobs, ReporterHasher hasher, TimeProvider clock)
{
    public const int MaxNoteLength = 1000;
    public const int MaxContactLength = 200;
    public const int MinMessageLength = 10;
    public const int MaxMessageLength = 4000;
    public const string SubmittedBy = "public";

    /// <summary>The public state of every accepted submission, new or repeated.</summary>
    public const string ReceivedState = "Received";

    /// <summary>The message of every accepted submission: true whatever happened to an earlier submission of the URL.</summary>
    public const string ReceivedMessage =
        "Thank you. Every submitted repository is validated and reviewed before anything is listed; submitting it again does not change or repeat the review.";

    public static readonly IReadOnlyList<string> ReportKinds = ["abuse", "correction", "takedown", "broken_link", "other"];
    public static readonly IReadOnlyList<string> ReportTargets = ["application", "variant", "version", "source", "download"];

    /// <summary>Validated submission: canonical https URL and its hash.</summary>
    public sealed record ValidSubmission(string CanonicalUrl, string UrlHash, string? Evidence);

    /// <summary>Validates a submission; throws <see cref="QueryValidationException"/> on bad input. Never resolves DNS:
    /// only IP-literal hosts are checked here; the fetcher re-checks every resolved address at connection time.</summary>
    public static ValidSubmission Validate(SubmitSourceRequest? request)
    {
        if (request is null) throw new QueryValidationException("body", "A JSON body is required.");
        if (!request.RightsConfirmed)
            throw new QueryValidationException("rightsConfirmed", "Confirm that the repository may be listed (rightsConfirmed must be true).");
        if (!UrlCanonicalizer.TryCanonicalize(request.Url, out var canonical, allowHttp: false)
            || !Uri.TryCreate(request.Url!.Trim(), UriKind.Absolute, out var uri))
            throw new QueryValidationException("url", "'url' must be an absolute https URL without user information, at most 2048 characters.");
        // A private feed URL would be stored in clear and could be approved as a public source (PrivateFeedUrlGuard).
        if (PrivateFeedUrlGuard.CarriesFeedToken(request.Url) || PrivateFeedUrlGuard.CarriesFeedToken(canonical))
            throw new QueryValidationException("url", "'url' is a private feed address; it cannot be submitted.");

        switch (uri.HostNameType)
        {
            case UriHostNameType.IPv4:
                if (!IPAddress.TryParse(uri.Host, out var ip) || !NetworkGuard.IsPublic(ip))
                    throw new QueryValidationException("url", "'url' points to a non-public address.");
                break;
            case UriHostNameType.IPv6:
                // Uri.Host is the bracketed, normalized literal (a zone id was already refused by the canonicalizer).
                // NetworkGuard judges mapped (::ffff:a.b.c.d) and NAT64 addresses by their embedded IPv4, so loopback,
                // link-local, unique-local and mapped private addresses are all refused here.
                if (!IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip6) || ip6.ScopeId != 0 || !NetworkGuard.IsPublic(ip6))
                    throw new QueryValidationException("url", "'url' points to a non-public address.");
                break;
            case UriHostNameType.Dns:
                if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
                    throw new QueryValidationException("url", "'url' points to a non-public address.");
                break;
            default:
                throw new QueryValidationException("url", "'url' must use a host name.");
        }

        var note = Clean(request.Note, MaxNoteLength, "note", multiline: true);
        var contact = Clean(request.Contact, MaxContactLength, "contact");
        var evidence = new StringBuilder("Public submission; submitter confirmed listing rights.");
        if (note is not null) evidence.Append("\nNote: ").Append(note);
        if (contact is not null) evidence.Append("\nContact: ").Append(contact);
        return new ValidSubmission(canonical, UrlCanonicalizer.Hash(canonical), evidence.ToString());
    }

    /// <summary>
    /// True when the URL (or an alias of it) is a source the public directory lists: the only case answered as already
    /// listed. That is public information, so the API checks it before charging the shared submission ceiling, and every
    /// other URL, new or submitted before, is charged alike (an exhausted ceiling must not tell them apart).
    /// </summary>
    public async Task<bool> IsListedAsync(ValidSubmission s, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await IsListedAsync(c, s, ct);
    }

    private static async Task<bool> IsListedAsync(MySqlConnector.MySqlConnection c, ValidSubmission s, CancellationToken ct) =>
        await c.ExecuteScalarAsync<int>(new CommandDefinition($"""
            SELECT (SELECT COUNT(*) FROM Sources s WHERE s.UrlHash = @h AND {PublishedFilter.Source("s")})
                 + (SELECT COUNT(*) FROM SourceAliases sa JOIN Sources s ON s.Id = sa.SourceId WHERE sa.UrlHash = @h AND {PublishedFilter.Source("s")})
            """, new { h = s.UrlHash }, cancellationToken: ct)) > 0;

    public async Task<SubmitResult> SubmitAsync(ValidSubmission s, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var c = await db.OpenAsync(ct);
        // Checked again here: a source can become listed between IsListedAsync and this call.
        if (await IsListedAsync(c, s, ct)) return new SubmitResult(SubmitOutcome.ListedSource, null);

        // Race-safe against the unique UrlHash: INSERT IGNORE, then read back whichever row won.
        var inserted = await c.ExecuteAsync(new CommandDefinition("""
            INSERT IGNORE INTO DiscoveryCandidates (Url, UrlHash, SubmittedBy, State, Evidence, FirstSeenAt, LastSeenAt)
            VALUES (@Url, @UrlHash, @SubmittedBy, @State, @Evidence, @now, @now)
            """, new
        {
            Url = s.CanonicalUrl,
            s.UrlHash,
            SubmittedBy,
            State = nameof(CandidateState.Discovered),
            s.Evidence,
            now = now.UtcDateTime,
        }, cancellationToken: ct));
        var id = await c.QuerySingleAsync<long>(new CommandDefinition(
            "SELECT Id FROM DiscoveryCandidates WHERE UrlHash = @h", new { h = s.UrlHash }, cancellationToken: ct));
        var response = new SubmitSourceResponse(id, ReceivedState, ReceivedMessage);

        if (inserted == 0)
        {
            await c.ExecuteAsync(new CommandDefinition("UPDATE DiscoveryCandidates SET LastSeenAt = @now WHERE Id = @id",
                new { now = now.UtcDateTime, id }, cancellationToken: ct));
            return new SubmitResult(SubmitOutcome.ExistingCandidate, response);
        }

        await jobs.EnqueueAsync(JobType.Discovery, id, $"candidate:{id}", now, priority: 200, payloadJson: null, ct);
        return new SubmitResult(SubmitOutcome.Created, response);
    }

    /// <summary>Validated report fields.</summary>
    public sealed record ValidReport(string Kind, string TargetType, long? TargetId, string Message, string? Contact);

    public static ValidReport Validate(ReportRequest? request)
    {
        if (request is null) throw new QueryValidationException("body", "A JSON body is required.");
        var kind = QueryParams.OneOf(request.Kind, "kind", ReportKinds) ?? throw new QueryValidationException("kind",
            $"'kind' is required: one of {string.Join(", ", ReportKinds)}.");
        var target = QueryParams.OneOf(request.TargetType, "targetType", ReportTargets) ?? throw new QueryValidationException("targetType",
            $"'targetType' is required: one of {string.Join(", ", ReportTargets)}.");
        if (request.TargetId is <= 0)
            throw new QueryValidationException("targetId", "'targetId', when given, must be the positive id of the reported item.");
        var message = TextNormalizer.Clean(request.Message, MaxMessageLength + 1, multiline: true);
        if (message is null || message.Length < MinMessageLength || message.Length > MaxMessageLength)
            throw new QueryValidationException("message", $"'message' must be {MinMessageLength} to {MaxMessageLength} characters.");
        var contact = Clean(request.Contact, MaxContactLength, "contact");
        return new ValidReport(kind, target, request.TargetId, message, contact);
    }

    public async Task<ReportResponse> ReportAsync(ValidReport r, IPAddress? client, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var id = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO Reports (Kind, TargetType, TargetId, Message, Contact, State, ReporterHash, CreatedAt)
            VALUES (@Kind, @TargetType, @TargetId, @Message, @Contact, 'Open', @ReporterHash, @now);
            SELECT LAST_INSERT_ID();
            """, new
        {
            r.Kind,
            r.TargetType,
            r.TargetId,
            r.Message,
            r.Contact,
            ReporterHash = hasher.Hash(client),
            now = clock.GetUtcNow().UtcDateTime,
        }, cancellationToken: ct));
        return new ReportResponse(id, "Open");
    }

    private static string? Clean(string? value, int max, string name, bool multiline = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.Length > max * 2) throw new QueryValidationException(name, $"'{name}' must be at most {max} characters.");
        var cleaned = TextNormalizer.Clean(value, max + 1, multiline);
        if (cleaned is not null && cleaned.Length > max) throw new QueryValidationException(name, $"'{name}' must be at most {max} characters.");
        return cleaned;
    }
}
