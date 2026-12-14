using System.Globalization;
using System.Text;

namespace Jolta.Palette;

internal static class PaletteSearch
{
    internal static string Fold(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        string formD = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (char c in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }

    /// <summary>Subsequence match matching apple/Jolta/Palette.swift: prefix > substring > tight subsequence.</summary>
    internal static int? ScoreMatch(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(needle)) return 0;
        if (haystack.StartsWith(needle, StringComparison.Ordinal)) return 1000 - haystack.Length;
        if (haystack.Contains(needle, StringComparison.Ordinal)) return 500 - haystack.Length;

        int score = 0;
        int idx = 0;
        int last = -2;
        foreach (char c in needle)
        {
            int found = haystack.IndexOf(c, idx);
            if (found < 0) return null;
            if (found == last + 1) score += 5;
            last = found;
            idx = found + 1;
        }
        return score - haystack.Length;
    }
}
