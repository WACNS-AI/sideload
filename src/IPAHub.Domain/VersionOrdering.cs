using System.Globalization;

namespace IPAHub.Domain;

/// <summary>
/// Best-effort ordering of raw version strings (spec §7: parsed ordering never replaces the stored raw value).
/// Splits into numeric and text runs: "1.10.2b3" → [1, 10, 2, "b", 3]. Numeric runs compare numerically, text runs
/// ordinally ignoring case; a release ("1.2") sorts after its pre-releases ("1.2-beta", "1.2b1"); trailing zero
/// components are ignored ("1.2" == "1.2.0").
/// </summary>
public sealed class VersionOrdering : IComparer<string?>
{
    public static readonly VersionOrdering Instance = new();

    private static readonly string[] PreReleaseMarkers = ["alpha", "beta", "rc", "pre", "preview", "dev", "a", "b"];

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (string.IsNullOrWhiteSpace(x)) return string.IsNullOrWhiteSpace(y) ? 0 : -1;
        if (string.IsNullOrWhiteSpace(y)) return 1;

        var a = Tokenize(x);
        var b = Tokenize(y);
        TrimTrailingZeros(a);
        TrimTrailingZeros(b);

        var n = Math.Max(a.Count, b.Count);
        for (var i = 0; i < n; i++)
        {
            var ta = i < a.Count ? a[i] : (Token?)null;
            var tb = i < b.Count ? b[i] : (Token?)null;
            if (ta is null || tb is null)
            {
                // One version is a prefix of the other. If the longer one continues with a pre-release marker it is
                // older ("1.2-beta" < "1.2"); otherwise it is newer ("1.2.1" > "1.2").
                var rest = (ta ?? tb)!.Value;
                var longerIsPre = !rest.IsNumber && IsPreRelease(rest.Text);
                var sign = ta is null ? -1 : 1;
                return longerIsPre ? -sign : sign;
            }

            var c = CompareToken(ta.Value, tb.Value);
            if (c != 0) return c;
        }

        return 0;
    }

    public static string? Max(IEnumerable<string?> versions) =>
        versions.Where(v => !string.IsNullOrWhiteSpace(v)).OrderBy(v => v, Instance).LastOrDefault();

    private static bool IsPreRelease(string text) =>
        PreReleaseMarkers.Any(m => text.StartsWith(m, StringComparison.OrdinalIgnoreCase));

    private static int CompareToken(Token a, Token b)
    {
        if (a.IsNumber && b.IsNumber) return a.Number.CompareTo(b.Number);
        if (a.IsNumber != b.IsNumber)
        {
            // number vs text at the same position: "1.2.1" vs "1.2.beta" → the number (a release path) is newer.
            var textToken = a.IsNumber ? b : a;
            var numberWins = IsPreRelease(textToken.Text) ? 1 : -1;
            return a.IsNumber ? numberWins : -numberWins;
        }

        return string.Compare(a.Text, b.Text, StringComparison.OrdinalIgnoreCase);
    }

    private static void TrimTrailingZeros(List<Token> tokens)
    {
        while (tokens.Count > 1 && tokens[^1] is { IsNumber: true, Number: 0 }) tokens.RemoveAt(tokens.Count - 1);
    }

    private static List<Token> Tokenize(string s)
    {
        var tokens = new List<Token>();
        var span = s.AsSpan().Trim();
        if (span.Length > 0 && (span[0] == 'v' || span[0] == 'V') && span.Length > 1 && char.IsDigit(span[1]))
            span = span[1..];

        var i = 0;
        while (i < span.Length && tokens.Count < 32)
        {
            if (char.IsDigit(span[i]))
            {
                var start = i;
                while (i < span.Length && char.IsDigit(span[i])) i++;
                var digits = span[start..i];
                if (digits.Length > 18) digits = digits[..18];
                // Digits of any script: "١.٢" is 1.2. long.Parse would refuse them.
                var number = 0L;
                foreach (var d in digits) number = number * 10 + CharUnicodeInfo.GetDecimalDigitValue(d);
                tokens.Add(new Token(true, number, string.Empty));
            }
            else if (char.IsLetter(span[i]))
            {
                var start = i;
                while (i < span.Length && char.IsLetter(span[i])) i++;
                tokens.Add(new Token(false, 0, span[start..i].ToString()));
            }
            else
            {
                i++; // separators: . - _ + space etc.
            }
        }

        return tokens;
    }

    private readonly record struct Token(bool IsNumber, long Number, string Text);
}
