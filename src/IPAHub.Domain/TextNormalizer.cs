using System.Text;

namespace IPAHub.Domain;

/// <summary>Unicode and whitespace normalization for display fields (spec §8). Originals are stored separately.</summary>
public static class TextNormalizer
{
    /// <summary>NFC, control characters removed (except newlines when <paramref name="multiline"/>), runs of
    /// whitespace collapsed, trimmed and cut to <paramref name="maxLength"/> on a text-element boundary.</summary>
    public static string? Clean(string? value, int maxLength, bool multiline = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var s = value.Normalize(NormalizationForm.FormC);
        var sb = new StringBuilder(Math.Min(s.Length, maxLength + 16));
        var pendingSpace = false;
        var pendingNewlines = 0;
        foreach (var ch in s)
        {
            if (ch == '\n' && multiline)
            {
                pendingNewlines = Math.Min(pendingNewlines + 1, 2);
                pendingSpace = false;
                continue;
            }

            if (char.IsWhiteSpace(ch) || ch == '​' || ch == '﻿')
            {
                pendingSpace = true;
                continue;
            }

            if (char.IsControl(ch) || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format
                && ch is not '‍' and not '‌')
                continue;

            if (sb.Length > 0)
            {
                if (pendingNewlines > 0) sb.Append('\n', pendingNewlines);
                else if (pendingSpace) sb.Append(' ');
            }

            pendingSpace = false;
            pendingNewlines = 0;
            sb.Append(ch);
            if (sb.Length >= maxLength + 8) break;
        }

        if (sb.Length == 0) return null;
        var result = sb.ToString();
        return result.Length <= maxLength ? result : Truncate(result, maxLength);
    }

    private static string Truncate(string s, int maxLength)
    {
        var info = new System.Globalization.StringInfo(s);
        var take = 0;
        var len = 0;
        for (var i = 0; i < info.LengthInTextElements; i++)
        {
            var el = info.SubstringByTextElements(i, 1);
            if (len + el.Length > maxLength - 1) break;
            len += el.Length;
            take++;
        }

        return info.SubstringByTextElements(0, take).TrimEnd() + "…";
    }

    /// <summary>Lower-case key for fuzzy name comparison: letters and digits only.</summary>
    public static string NameKey(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var s = value.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }
}
