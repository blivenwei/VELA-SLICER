using System.Globalization;
using System.Text;

namespace Vela.Desktop;

/// <summary>The matching of the parameter search, after fts_fuzzy_match (Forrest Smith, public domain): the letters of the pattern in
/// their order anywhere in the text. The score favours letters in a row, the start of a word and the start of a part between colons, and
/// takes one point off per letter that did not match.</summary>
internal static class FuzzyMatcher
{
    private const int DepthLimit = 10, MatchLimit = 255;
    private const int SequentialBonus = 15, SeparatorBonus = 10, FirstLetterBonus = 15, LeadingLetterPenalty = -1, MaxLeadingLetterPenalty = -15;

    /// <summary>Whether <paramref name="pattern"/> is found in <paramref name="text"/>, with the best score and the places of the matched
    /// letters.</summary>
    internal static bool Match(string pattern, string text, out int score, out IReadOnlyList<int> matches)
    {
        var found = Match(pattern, 0, text, 0, [], 0, out score, out var places);
        matches = places;
        return found;
    }

    private static bool Match(string pattern, int p, string text, int t, List<int> before, int depth, out int score, out List<int> places)
    {
        score = 0; places = [];
        if (++depth >= DepthLimit || p >= pattern.Length || t >= text.Length) return false;
        List<int>? best = null;
        var bestScore = 0;
        var matches = new List<int>(before);
        for (; p < pattern.Length && t < text.Length; t++)
        {
            var taken = Taken(pattern, p, text[t]);
            if (taken == 0) continue;
            if (matches.Count + taken > MatchLimit) return false;
            // The same pattern without this letter of the text.
            if (Match(pattern, p, text, t + 1, matches, depth, out var otherScore, out var other) && (best is null || otherScore > bestScore))
                (best, bestScore) = (other, otherScore);
            matches.Add(t);
            p += taken;
        }
        var matched = p >= pattern.Length;
        if (matched) score = Score(text, matches);
        if (best is not null && (!matched || bestScore > score)) (places, score) = (best, bestScore);
        else if (matched) places = matches;
        else return false;
        return true;
    }

    private static int Score(string text, List<int> matches)
    {
        // The part between colons the first match is in.
        var first = matches[0];
        var start = first;
        for (var i = first; i >= 0 && text[i] != ':'; i--) if (text[i] is not (' ' or '\t')) start = i;
        var score = 100 + (first == start ? FirstLetterBonus : Math.Max((first - start) * LeadingLetterPenalty, MaxLeadingLetterPenalty));
        score -= text.Length - start - matches.Count;
        var sequential = SequentialBonus;
        for (var i = 0; i < matches.Count; i++)
        {
            var at = matches[i];
            if (at == 0) continue;
            if (i > 0 && at == matches[i - 1] + 1) { score += sequential; sequential = Math.Min(5 * SequentialBonus, sequential + sequential / 3); }
            else sequential = SequentialBonus;
            if (text[at - 1] is '_' or ' ') score += SeparatorBonus;
        }
        return score;
    }

    /// <summary>How many letters of the pattern the letter of the text stands for: one, or those of its form without accents.</summary>
    private static int Taken(string pattern, int p, char c)
    {
        if (char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(c)) return 1;
        var plain = Plain(c);
        return plain.Length != 0 && string.Compare(pattern, p, plain, 0, plain.Length, StringComparison.OrdinalIgnoreCase) == 0 ? plain.Length : 0;
    }

    private static string Plain(char c)
    {
        // Latin letters with accents and full-width letters have a plain form; the scripts between them have none.
        if (c < 0x80 || c is >= '\u2E80' and < '\uFF00' || char.IsSurrogate(c)) return "";
        switch (c)
        {
            case 'ß': return "ss";
            case 'Æ' or 'æ': return "ae";
            case 'Œ' or 'œ': return "oe";
            case 'Ø' or 'ø': return "o";
            case 'Ł' or 'ł': return "l";
            case 'Đ' or 'đ': return "d";
            case 'ı': return "i";
        }
        var plain = string.Concat(c.ToString().Normalize(NormalizationForm.FormKD).Where(x => CharUnicodeInfo.GetUnicodeCategory(x) != UnicodeCategory.NonSpacingMark));
        return plain.All(char.IsAscii) ? plain : "";
    }
}
