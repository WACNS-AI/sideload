using System.Text;
using IPAHub.Domain;

namespace IPAHub.Infrastructure.ReadModels;

/// <summary>
/// Turns user search text into a safe MySQL FULLTEXT BOOLEAN MODE expression (spec §12). Only letter/digit/underscore
/// tokens survive, so no boolean operator (+ - &lt; &gt; ( ) ~ * " @) from the user ever reaches the parser; each term
/// becomes a required prefix match ("+term*"). Tokens InnoDB would ignore (shorter than its default minimum token
/// size, or on its default stopword list) are dropped because a required ignored word matches nothing. The text is
/// still passed as a parameter, never spliced into SQL.
/// </summary>
public sealed record SearchTerms(string? BooleanQuery, string? ExactBundleId, IReadOnlyList<string> Terms)
{
    public const int MinQueryLength = 2;
    public const int MaxQueryLength = 200;
    public const int MinTokenLength = 3; // innodb_ft_min_token_size default
    public const int MaxTokenLength = 84; // innodb_ft_max_token_size default
    public const int MaxTerms = 8;

    /// <summary>InnoDB's default full-text stopword list (INFORMATION_SCHEMA.INNODB_FT_DEFAULT_STOPWORD).</summary>
    public static readonly IReadOnlySet<string> Stopwords = new HashSet<string>(StringComparer.Ordinal)
    {
        "a", "about", "an", "are", "as", "at", "be", "by", "com", "de", "en", "for", "from", "how", "i", "in", "is", "it", "la", "of", "on",
        "or", "that", "the", "this", "to", "was", "what", "when", "where", "who", "will", "with", "und", "www",
    };

    public bool IsEmpty => BooleanQuery is null && ExactBundleId is null;

    /// <summary>Parses <paramref name="raw"/>; throws <see cref="QueryValidationException"/> when it is missing, too short,
    /// too long, or has nothing searchable.</summary>
    public static SearchTerms Parse(string? raw, string parameter = "q")
    {
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length < MinQueryLength)
            throw new QueryValidationException(parameter, $"'{parameter}' must be at least {MinQueryLength} characters.");
        if (text.Length > MaxQueryLength)
            throw new QueryValidationException(parameter, $"'{parameter}' must be at most {MaxQueryLength} characters.");

        var bundle = BundleIdentifier.IsValid(text) ? BundleIdentifier.Canonical(text) : null;
        var terms = Tokenize(text);
        var boolean = terms.Count == 0 ? null : string.Join(' ', terms.Select(t => "+" + t + "*"));
        var result = new SearchTerms(boolean, bundle, terms);
        if (result.IsEmpty)
            throw new QueryValidationException(parameter,
                $"'{parameter}' has no searchable words; use words of at least {MinTokenLength} letters or an exact bundle ID.");
        return result;
    }

    public static IReadOnlyList<string> Tokenize(string text)
    {
        var terms = new List<string>();
        var sb = new StringBuilder();
        void Flush()
        {
            if (sb.Length == 0) return;
            var t = sb.ToString();
            sb.Clear();
            if (t.Length < MinTokenLength || Stopwords.Contains(t)) return;
            if (t.Length > MaxTokenLength) t = t[..MaxTokenLength];
            if (!terms.Contains(t, StringComparer.Ordinal) && terms.Count < MaxTerms) terms.Add(t);
        }

        foreach (var ch in text.Normalize(NormalizationForm.FormC))
        {
            if (char.IsLetterOrDigit(ch) || ch == '_') sb.Append(char.ToLowerInvariant(ch));
            else Flush();
        }

        Flush();
        return terms;
    }
}
