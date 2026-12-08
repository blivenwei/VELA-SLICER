using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SlicerNet.Core.Macro;

internal enum RegexCheck
{
    Ok,

    /// <summary>Well-formed in common dialects but outside the subset (back-references, look-around, <c>(?</c>, lazy quantifiers, <c>\b</c>, <c>\p{}</c>, …).</summary>
    OutsideSubset,

    /// <summary>Malformed: unbalanced brackets, quantifier without operand, reversed range, lone surrogate.</summary>
    Invalid,
}

/// <summary>
/// The template regex dialect: validation and translation to a .NET pattern run by <see cref="RegexOptions.NonBacktracking"/> (never
/// <c>RegexOptions.Compiled</c>; no code generation, AOT-safe).
/// <list type="bullet">
/// <item>Whole-string match: wrapped as <c>\A(?:…)\z</c>; <c>^</c> → <c>\A</c>, <c>$</c> → <c>\z</c> (never .NET <c>$</c>, which also
/// matches before a final LF).</item>
/// <item>Code-point matching: every set atom is a <see cref="CodePointSet"/> consuming either one non-surrogate UTF-16 unit or one
/// surrogate pair; subjects have lone surrogates replaced by U+FFFD.</item>
/// <item>Class shorthands are ASCII (<c>\d</c> = [0-9], <c>\w</c> = [A-Za-z0-9_], <c>\s</c> = space TAB LF CR FF VT); complements
/// contain all non-ASCII code points.</item>
/// <item>Escapes: <c>\n</c>, <c>\t</c>, and <c>\</c> + non-alphanumeric ASCII; any other escape is outside the subset. An unescaped
/// <c>]</c> or <c>}</c> outside a class is ordinary.</item>
/// <item>Quantifiers: greedy <c>* + ? {m} {m,} {m,n}</c> with 0 ≤ m ≤ n ≤ 1000.</item>
/// </list>
/// </summary>
internal static class MacroRegex
{
    private const int MaxRepeat = 1000;

    /// <summary>Validates and compiles <paramref name="pattern"/>. A .NET construction failure (e.g. NonBacktracking state limits) is
    /// reported as <see cref="RegexCheck.OutsideSubset"/> with a deterministic message.</summary>
    public static RegexCheck TryCompile(string pattern, out Regex? regex, out string error)
    {
        regex = null;
        var translator = new Translator(pattern);
        RegexCheck check = translator.Run(out string translated, out error);
        if (check != RegexCheck.Ok)
        {
            return check;
        }

        try
        {
            regex = new Regex(@"\A(?:" + translated + @")\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
            return RegexCheck.Ok;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or InvalidOperationException)
        {
            error = "pattern exceeds the limits of the matching engine";
            return RegexCheck.OutsideSubset;
        }
    }

    public static bool IsMatch(Regex regex, string subject) => regex.IsMatch(ReplaceLoneSurrogates(subject));

    private static string ReplaceLoneSurrogates(string s)
    {
        StringBuilder? sb = null;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            bool lone = char.IsHighSurrogate(c)
                ? !(i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                : char.IsLowSurrogate(c) && !(i > 0 && char.IsHighSurrogate(s[i - 1]));
            if (lone)
            {
                sb ??= new StringBuilder(s, 0, i, s.Length);
                sb.Append('�');
            }
            else
            {
                sb?.Append(c);
            }
        }

        return sb?.ToString() ?? s;
    }

    /// <summary>Recursive-descent translator: alternation → sequence → quantified atom.</summary>
    private sealed class Translator
    {
        private readonly string p;
        private int i;
        private RegexCheck status = RegexCheck.Ok;
        private string message = string.Empty;

        public Translator(string pattern) => p = pattern;

        public RegexCheck Run(out string translated, out string error)
        {
            var sb = new StringBuilder();
            try
            {
                ParseAlternation(sb, 0);
                if (i < p.Length)
                {
                    // Only an unmatched ')' can stop the top-level alternation.
                    Fail(RegexCheck.Invalid, "unmatched ')'");
                }
            }
            catch (StopException)
            {
            }

            translated = sb.ToString();
            error = message;
            return status;
        }

        private sealed class StopException : Exception
        {
        }

        private StopException Fail(RegexCheck kind, string why)
        {
            status = kind;
            message = why + " at position " + (i + 1).ToString(CultureInfo.InvariantCulture);
            throw new StopException();
        }

        private void ParseAlternation(StringBuilder sb, int depth)
        {
            if (depth > MacroParser.MaxDepth)
            {
                Fail(RegexCheck.OutsideSubset, "groups nested too deeply");
            }

            ParseSequence(sb, depth);
            while (i < p.Length && p[i] == '|')
            {
                i++;
                sb.Append('|');
                ParseSequence(sb, depth);
            }
        }

        private void ParseSequence(StringBuilder sb, int depth)
        {
            while (i < p.Length && p[i] != '|' && p[i] != ')')
            {
                int atomStart = sb.Length;
                bool quantifiable = ParseAtom(sb, depth);
                ParseQuantifiers(sb, atomStart, quantifiable);
            }
        }

        /// <summary>Emits one atom; returns false for anchors (which cannot be quantified).</summary>
        private bool ParseAtom(StringBuilder sb, int depth)
        {
            char c = p[i];
            switch (c)
            {
                case '(':
                    if (i + 1 < p.Length && p[i + 1] == '?')
                    {
                        i++;
                        Fail(RegexCheck.OutsideSubset, "group constructs '(?' are outside the subset");
                    }

                    i++;
                    sb.Append("(?:");
                    ParseAlternation(sb, depth + 1);
                    if (i >= p.Length || p[i] != ')')
                    {
                        Fail(RegexCheck.Invalid, "missing ')'");
                    }

                    i++;
                    sb.Append(')');
                    return true;
                case '[':
                    EmitSet(sb, ParseClass());
                    return true;
                case '.':
                    i++;
                    EmitSet(sb, CodePointSet.All);
                    return true;
                case '^':
                    i++;
                    sb.Append(@"\A");
                    return false;
                case '$':
                    i++;
                    sb.Append(@"\z");
                    return false;
                case '*':
                case '+':
                case '?':
                    Fail(RegexCheck.Invalid, "quantifier '" + c + "' without operand");
                    return false;
                case '{':
                    Fail(TryReadBraces(out _, out _, out _) ? RegexCheck.Invalid : RegexCheck.OutsideSubset, "'{' without operand");
                    return false;
                case '\\':
                    {
                        CodePointSet? set = ParseEscape(inClass: false, out int literal);
                        EmitSet(sb, set ?? CodePointSet.Single(literal));
                        return true;
                    }

                default:
                    EmitSet(sb, CodePointSet.Single(ReadCodePoint()));
                    return true;
            }
        }

        private void ParseQuantifiers(StringBuilder sb, int atomStart, bool quantifiable)
        {
            bool quantified = false;
            while (i < p.Length)
            {
                char c = p[i];
                string? q = null;
                if (c is '*' or '+' or '?')
                {
                    if (quantified)
                    {
                        Fail(c == '*' ? RegexCheck.Invalid : RegexCheck.OutsideSubset, c == '*' ? "nested quantifier" : "lazy or possessive quantifiers are outside the subset");
                    }

                    i++;
                    q = c.ToString();
                }
                else if (c == '{')
                {
                    int save = i;
                    if (!TryReadBraces(out int m, out int n, out bool open))
                    {
                        i = save;
                        Fail(RegexCheck.OutsideSubset, "'{' that is not a {m}, {m,} or {m,n} quantifier is outside the subset");
                    }

                    if (quantified)
                    {
                        Fail(RegexCheck.Invalid, "nested quantifier");
                    }

                    if (!open && n < m)
                    {
                        Fail(RegexCheck.Invalid, "quantifier {m,n} with n < m");
                    }

                    if (m > MaxRepeat || (!open && n > MaxRepeat))
                    {
                        Fail(RegexCheck.OutsideSubset, "repeat count above 1000 is outside the subset");
                    }

                    q = open
                        ? "{" + m.ToString(CultureInfo.InvariantCulture) + ",}"
                        : "{" + m.ToString(CultureInfo.InvariantCulture) + "," + n.ToString(CultureInfo.InvariantCulture) + "}";
                }
                else
                {
                    return;
                }

                if (!quantifiable)
                {
                    Fail(RegexCheck.Invalid, "quantifier without operand");
                }

                if (quantified)
                {
                    Fail(RegexCheck.Invalid, "nested quantifier");
                }

                sb.Insert(atomStart, "(?:").Append(')').Append(q);
                quantified = true;
            }
        }

        /// <summary>Reads <c>{m}</c>, <c>{m,}</c> or <c>{m,n}</c> at <see cref="i"/> (digits only); advances only on success.</summary>
        private bool TryReadBraces(out int m, out int n, out bool open)
        {
            m = n = 0;
            open = false;
            int j = i + 1;
            if (!ReadInt(ref j, out m))
            {
                return false;
            }

            if (j < p.Length && p[j] == '}')
            {
                n = m;
                i = j + 1;
                return true;
            }

            if (j >= p.Length || p[j] != ',')
            {
                return false;
            }

            j++;
            if (j < p.Length && p[j] == '}')
            {
                open = true;
                i = j + 1;
                return true;
            }

            if (!ReadInt(ref j, out n) || j >= p.Length || p[j] != '}')
            {
                return false;
            }

            i = j + 1;
            return true;
        }

        private bool ReadInt(ref int j, out int value)
        {
            value = 0;
            int start = j;
            while (j < p.Length && char.IsAsciiDigit(p[j]))
            {
                value = Math.Min(value * 10 + (p[j] - '0'), 1_000_000);
                j++;
            }

            return j > start;
        }

        private int ReadCodePoint()
        {
            char c = p[i];
            if (char.IsHighSurrogate(c) && i + 1 < p.Length && char.IsLowSurrogate(p[i + 1]))
            {
                int cp = char.ConvertToUtf32(c, p[i + 1]);
                i += 2;
                return cp;
            }

            if (char.IsSurrogate(c))
            {
                Fail(RegexCheck.Invalid, "lone surrogate in pattern");
            }

            i++;
            return c;
        }

        /// <summary>
        /// Escape at <see cref="i"/> (a backslash). Returns a set for class shorthands, otherwise null with the literal code point.
        /// </summary>
        private CodePointSet? ParseEscape(bool inClass, out int literal)
        {
            literal = 0;
            if (i + 1 >= p.Length)
            {
                i++;
                Fail(RegexCheck.Invalid, "pattern ends with '\\'");
            }

            char e = p[i + 1];
            i += 2;
            switch (e)
            {
                case 'd':
                    return CodePointSet.Digit;
                case 'w':
                    return CodePointSet.Word;
                case 's':
                    return CodePointSet.Space;
                case 'D':
                    return CodePointSet.Digit.Complement();
                case 'W':
                    return CodePointSet.Word.Complement();
                case 'S':
                    return CodePointSet.Space.Complement();
                case 'n':
                    literal = '\n';
                    return null;
                case 't':
                    literal = '\t';
                    return null;
                default:
                    if (e < 0x80 && !char.IsAsciiLetterOrDigit(e))
                    {
                        literal = e;
                        return null;
                    }

                    i -= 1;
                    Fail(RegexCheck.OutsideSubset, "escape '\\" + e + "' is outside the subset" + (inClass ? " (in class)" : string.Empty));
                    return null;
            }
        }

        /// <summary>Character class <c>[…]</c> / <c>[^…]</c> at <see cref="i"/>; returns the matched code-point set.</summary>
        private CodePointSet ParseClass()
        {
            int open = i;
            i++;
            bool negate = false;
            if (i < p.Length && p[i] == '^')
            {
                negate = true;
                i++;
            }

            var set = new CodePointSet();
            bool first = true;
            while (true)
            {
                if (i >= p.Length)
                {
                    i = open;
                    Fail(RegexCheck.Invalid, "missing ']'");
                }

                char c = p[i];
                if (c == ']')
                {
                    if (first)
                    {
                        Fail(RegexCheck.OutsideSubset, "empty class or leading ']' is outside the subset");
                    }

                    i++;
                    break;
                }

                if (c == '[')
                {
                    Fail(RegexCheck.OutsideSubset, "unescaped '[' inside a class is outside the subset");
                }

                first = false;
                int lo;
                if (c == '\\')
                {
                    CodePointSet? shorthand = ParseEscape(inClass: true, out lo);
                    if (shorthand is not null)
                    {
                        set.UnionWith(shorthand);
                        if (i < p.Length && p[i] == '-' && i + 1 < p.Length && p[i + 1] != ']')
                        {
                            Fail(RegexCheck.Invalid, "class shorthand used as a range endpoint");
                        }

                        continue;
                    }
                }
                else
                {
                    lo = ReadCodePoint();
                }

                if (i + 1 < p.Length && p[i] == '-' && p[i + 1] != ']')
                {
                    i++;
                    int hi;
                    if (p[i] == '\\')
                    {
                        if (ParseEscape(inClass: true, out hi) is not null)
                        {
                            Fail(RegexCheck.Invalid, "class shorthand used as a range endpoint");
                        }
                    }
                    else if (p[i] == '[')
                    {
                        Fail(RegexCheck.OutsideSubset, "unescaped '[' inside a class is outside the subset");
                        hi = 0;
                    }
                    else
                    {
                        hi = ReadCodePoint();
                    }

                    if (hi < lo)
                    {
                        Fail(RegexCheck.Invalid, "reversed range in class");
                    }

                    set.AddRange(lo, hi);
                }
                else
                {
                    set.AddRange(lo, lo);
                }
            }

            return negate ? set.Complement() : set;
        }

        private static void EmitSet(StringBuilder sb, CodePointSet set) => sb.Append(set.ToPattern());
    }
}

/// <summary>A set of Unicode scalar values (surrogates excluded) as sorted disjoint inclusive ranges, emitted as a .NET pattern atom
/// that consumes exactly one code point.</summary>
internal sealed class CodePointSet
{
    private const int MaxCodePoint = 0x10FFFF;
    private readonly List<(int Lo, int Hi)> ranges = [];

    public static CodePointSet All => FromRanges((0, MaxCodePoint));

    public static CodePointSet Digit => FromRanges(('0', '9'));

    public static CodePointSet Word => FromRanges(('0', '9'), ('A', 'Z'), ('_', '_'), ('a', 'z'));

    /// <summary>Space, TAB, LF, VT, FF, CR.</summary>
    public static CodePointSet Space => FromRanges(('\t', '\r'), (' ', ' '));

    public static CodePointSet Single(int cp) => FromRanges((cp, cp));

    private static CodePointSet FromRanges(params (int Lo, int Hi)[] list)
    {
        var s = new CodePointSet();
        foreach ((int lo, int hi) in list)
        {
            s.AddRange(lo, hi);
        }

        return s;
    }

    public void AddRange(int lo, int hi)
    {
        // Surrogate code points are not scalar values; they are never matched.
        if (lo <= 0xDFFF && hi >= 0xD800)
        {
            if (lo < 0xD800)
            {
                AddRange(lo, 0xD7FF);
            }

            if (hi > 0xDFFF)
            {
                AddRange(0xE000, hi);
            }

            return;
        }

        var merged = new List<(int Lo, int Hi)>(ranges.Count + 1);
        bool placed = false;
        foreach ((int a, int b) in ranges)
        {
            if (b + 1 < lo)
            {
                merged.Add((a, b));
            }
            else if (hi + 1 < a)
            {
                if (!placed)
                {
                    merged.Add((lo, hi));
                    placed = true;
                }

                merged.Add((a, b));
            }
            else
            {
                lo = Math.Min(lo, a);
                hi = Math.Max(hi, b);
            }
        }

        if (!placed)
        {
            merged.Add((lo, hi));
        }

        ranges.Clear();
        ranges.AddRange(merged);
    }

    public void UnionWith(CodePointSet other)
    {
        foreach ((int lo, int hi) in other.ranges)
        {
            AddRange(lo, hi);
        }
    }

    /// <summary>All scalar values not in this set (includes every non-ASCII code point not listed).</summary>
    public CodePointSet Complement()
    {
        var result = new CodePointSet();
        int next = 0;
        foreach ((int lo, int hi) in ranges)
        {
            if (lo > next)
            {
                result.AddRange(next, lo - 1);
            }

            next = hi + 1;
        }

        if (next <= MaxCodePoint)
        {
            result.AddRange(next, MaxCodePoint);
        }

        return result;
    }

    /// <summary>Pattern atom: a BMP class and/or surrogate-pair alternatives; never matches half a pair.</summary>
    public string ToPattern()
    {
        var bmp = new StringBuilder();
        var alternatives = new List<string>();
        foreach ((int lo, int hi) in ranges)
        {
            if (lo <= 0xFFFF)
            {
                int top = Math.Min(hi, 0xFFFF);
                bmp.Append(Esc(lo));
                if (top > lo)
                {
                    bmp.Append('-').Append(Esc(top));
                }
            }

            if (hi > 0xFFFF)
            {
                AppendSupplementary(Math.Max(lo, 0x10000), hi, alternatives);
            }
        }

        if (bmp.Length > 0)
        {
            alternatives.Insert(0, "[" + bmp + "]");
        }

        if (alternatives.Count == 0)
        {
            return "[^\\u0000-\\uFFFF]"; // empty set: matches nothing
        }

        return alternatives.Count == 1 ? alternatives[0] : "(?:" + string.Join("|", alternatives) + ")";
    }

    private static void AppendSupplementary(int lo, int hi, List<string> output)
    {
        int hiLead = 0xD800 + ((lo - 0x10000) >> 10);
        int hiTrail = 0xDC00 + ((lo - 0x10000) & 0x3FF);
        int loLead = 0xD800 + ((hi - 0x10000) >> 10);
        int loTrail = 0xDC00 + ((hi - 0x10000) & 0x3FF);
        if (hiLead == loLead)
        {
            output.Add(Esc(hiLead) + Cls(hiTrail, loTrail));
            return;
        }

        output.Add(Esc(hiLead) + Cls(hiTrail, 0xDFFF));
        if (loLead - hiLead > 1)
        {
            output.Add(Cls(hiLead + 1, loLead - 1) + Cls(0xDC00, 0xDFFF));
        }

        output.Add(Esc(loLead) + Cls(0xDC00, loTrail));
    }

    private static string Cls(int lo, int hi) => lo == hi ? Esc(lo) : "[" + Esc(lo) + "-" + Esc(hi) + "]";

    private static string Esc(int unit) => "\\u" + unit.ToString("X4", CultureInfo.InvariantCulture);
}
