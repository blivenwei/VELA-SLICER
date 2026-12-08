using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SlicerNet.Core.Macro;

internal enum TokenKind
{
    End,
    Int,
    Float,
    String,
    Regex,
    Ident,
    KwIf,
    KwElsif,
    KwElse,
    KwEndif,
    KwThen,
    KwAnd,
    KwOr,
    KwNot,
    KwLocal,
    KwGlobal,
    KwTrue,
    KwFalse,
    Plus,
    Minus,
    Star,
    Slash,
    Percent,
    EqEq,
    NotEq,
    Lt,
    Gt,
    Le,
    Ge,
    Match,
    NotMatch,
    AndAnd,
    OrOr,
    Bang,
    Tilde,
    Question,
    Colon,
    Assign,
    LParen,
    RParen,
    LBracket,
    RBracket,
    Comma,
    Semicolon,
}

/// <summary>One code-layer token. <see cref="Offset"/> is its start in the template text.</summary>
internal readonly record struct Token(TokenKind Kind, int Offset, string? Text, long IntValue, double FloatValue);

internal abstract record RawPiece(int Offset);

internal sealed record RawText(int Offset, int End) : RawPiece(Offset);

internal sealed record RawPlaceholder(int Offset, int End, string Name, string? IndexName, int IndexOffset) : RawPiece(Offset);

/// <summary>A code block; <see cref="Tokens"/> ends with an <see cref="TokenKind.End"/> token at the closing <c>}</c>.</summary>
internal sealed record RawBlock(int Offset, Token[] Tokens) : RawPiece(Offset);

/// <summary>Lexer for both layers. Code blocks are delimited by code-layer tokens, skipping the inside of string and regex literals; a
/// <c>{</c> inside code is E-SYNTAX.</summary>
internal sealed class MacroLexer
{
    private static readonly Dictionary<string, TokenKind> Keywords = new(StringComparer.Ordinal)
    {
        ["if"] = TokenKind.KwIf,
        ["elsif"] = TokenKind.KwElsif,
        ["else"] = TokenKind.KwElse,
        ["endif"] = TokenKind.KwEndif,
        ["then"] = TokenKind.KwThen,
        ["and"] = TokenKind.KwAnd,
        ["or"] = TokenKind.KwOr,
        ["not"] = TokenKind.KwNot,
        ["local"] = TokenKind.KwLocal,
        ["global"] = TokenKind.KwGlobal,
        ["true"] = TokenKind.KwTrue,
        ["false"] = TokenKind.KwFalse,
    };

    private readonly string text;
    private readonly SourceMap map;

    public MacroLexer(string text, SourceMap map)
    {
        this.text = text;
        this.map = map;
    }

    public static bool IsReserved(string name) => Keywords.ContainsKey(name);

    public List<RawPiece> SplitTemplate()
    {
        var pieces = new List<RawPiece>();
        int textStart = 0;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '{')
            {
                Flush(pieces, textStart, i);
                var tokens = new List<Token>();
                int end = LexCode(i + 1, tokens, blockOpen: i);
                pieces.Add(new RawBlock(i, tokens.ToArray()));
                i = end;
                textStart = i;
            }
            else if (c == '[')
            {
                Flush(pieces, textStart, i);
                RawPlaceholder ph = ParsePlaceholder(i);
                pieces.Add(ph);
                i = ph.End;
                textStart = i;
            }
            else
            {
                i++;
            }
        }

        Flush(pieces, textStart, text.Length);
        return pieces;
    }

    public Token[] LexCondition()
    {
        var tokens = new List<Token>();
        LexCode(0, tokens, blockOpen: -1);
        return tokens.ToArray();
    }

    private static void Flush(List<RawPiece> pieces, int start, int end)
    {
        if (end > start)
        {
            pieces.Add(new RawText(start, end));
        }
    }

    private static bool IsIdentStart(char c) => char.IsAsciiLetter(c) || c == '_';

    private static bool IsIdentPart(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    /// <summary>Legacy placeholder after a text-level <c>[</c>: every <c>[</c> starts one and anything else is E-SYNTAX; whitespace
    /// inside is skipped; messages follow the original.</summary>
    private RawPlaceholder ParsePlaceholder(int start)
    {
        int j = SkipSpace(start + 1);
        if (j >= text.Length || !IsIdentStart(text[j]))
        {
            throw Error(MacroCodes.Syntax, j, "Expecting a legacy variable expansion format");
        }

        int nameStart = j;
        while (j < text.Length && IsIdentPart(text[j]))
        {
            j++;
        }

        string name = text[nameStart..j];
        if (IsReserved(name))
        {
            throw Error(MacroCodes.Syntax, nameStart, "Expecting a legacy variable expansion format");
        }

        j = SkipSpace(j);
        if (j < text.Length && text[j] == ']')
        {
            return new RawPlaceholder(start, j + 1, name, null, -1);
        }

        if (j >= text.Length || text[j] != '[')
        {
            throw Error(MacroCodes.Syntax, j, "Expecting tag literal-char");
        }

        j = SkipSpace(j + 1);
        int indexStart = j;
        if (j >= text.Length || !IsIdentStart(text[j]))
        {
            // The index must be an identifier (a digit included): identifier > '[' > identifier > ']'.
            throw Error(MacroCodes.Syntax, j, "Expecting an identifier.");
        }

        while (j < text.Length && IsIdentPart(text[j]))
        {
            j++;
        }

        string indexName = text[indexStart..j];
        if (IsReserved(indexName))
        {
            throw Error(MacroCodes.Syntax, indexStart, "Expecting an identifier.");
        }

        for (int k = 0; k < 2; k++)
        {
            j = SkipSpace(j);
            if (j >= text.Length || text[j] != ']')
            {
                throw Error(MacroCodes.Syntax, j, "Expecting tag literal-char");
            }

            j++;
        }

        return new RawPlaceholder(start, j, name, indexName, indexStart);
    }

    /// <summary>The original's space skipper (<c>isspace</c>: space, \t, \n, \v, \f, \r).</summary>
    private int SkipSpace(int j)
    {
        while (j < text.Length && text[j] is ' ' or '\t' or '\n' or '\v' or '\f' or '\r')
        {
            j++;
        }

        return j;
    }

    private MacroError Error(string code, int offset, string message) => new(code, map.PosOf(offset), message);

    /// <summary>
    /// Lexes code tokens from <paramref name="pos"/>. In block mode (<paramref name="blockOpen"/> ≥ 0) stops after the closing <c>}</c>
    /// and returns the index after it; in condition mode stops at the end of the text.
    /// </summary>
    private int LexCode(int pos, List<Token> tokens, int blockOpen)
    {
        bool blockMode = blockOpen >= 0;
        TokenKind previous = TokenKind.End;
        while (true)
        {
            while (pos < text.Length && text[pos] is ' ' or '\t' or '\n' or '\r')
            {
                pos++;
            }

            if (pos >= text.Length)
            {
                if (blockMode)
                {
                    throw Error(MacroCodes.Syntax, blockOpen, "unmatched '{': code block is not closed");
                }

                tokens.Add(new Token(TokenKind.End, pos, null, 0, 0));
                return pos;
            }

            char c = text[pos];
            int start = pos;
            Token token;
            if (c == '}')
            {
                if (!blockMode)
                {
                    throw Error(MacroCodes.Syntax, pos, "unexpected '}'");
                }

                tokens.Add(new Token(TokenKind.End, pos, null, 0, 0));
                return pos + 1;
            }

            if (c == '{')
            {
                throw Error(MacroCodes.Syntax, pos, "'{' is not allowed inside a code block");
            }

            if (char.IsAsciiDigit(c) || (c == '.' && pos + 1 < text.Length && char.IsAsciiDigit(text[pos + 1])))
            {
                token = LexNumber(ref pos);
            }
            else if (IsIdentStart(c))
            {
                while (pos < text.Length && IsIdentPart(text[pos]))
                {
                    pos++;
                }

                string word = text[start..pos];
                token = Keywords.TryGetValue(word, out TokenKind kw)
                    ? new Token(kw, start, word, 0, 0)
                    : new Token(TokenKind.Ident, start, word, 0, 0);
            }
            else if (c == '"')
            {
                token = LexString(ref pos);
            }
            else if (c == '/' && previous is TokenKind.Match or TokenKind.NotMatch or TokenKind.LParen or TokenKind.Comma)
            {
                token = LexRegex(ref pos);
            }
            else
            {
                token = LexOperator(ref pos);
            }

            tokens.Add(token);
            previous = token.Kind;
        }
    }

    private Token LexNumber(ref int pos)
    {
        int start = pos;
        while (pos < text.Length && char.IsAsciiDigit(text[pos]))
        {
            pos++;
        }

        bool isFloat = false;
        if (pos + 1 < text.Length && text[pos] == '.' && char.IsAsciiDigit(text[pos + 1]))
        {
            isFloat = true;
            pos++;
            while (pos < text.Length && char.IsAsciiDigit(text[pos]))
            {
                pos++;
            }
        }

        if (pos < text.Length && (text[pos] == '.' || IsIdentPart(text[pos])))
        {
            throw Error(MacroCodes.Syntax, start, "invalid number literal '" + text[start..(pos + 1)] + "'");
        }

        string literal = text[start..pos];
        if (isFloat)
        {
            double v = double.Parse(literal, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
            if (!double.IsFinite(v))
            {
                throw Error(MacroCodes.Literal, start, "float literal '" + literal + "' overflows to infinity");
            }

            return new Token(TokenKind.Float, start, literal, 0, v);
        }

        long value = 0;
        foreach (char d in literal)
        {
            int digit = d - '0';
            if (value > (long.MaxValue - digit) / 10)
            {
                throw Error(MacroCodes.Literal, start, "integer literal '" + literal + "' exceeds 9223372036854775807");
            }

            value = (value * 10) + digit;
        }

        return new Token(TokenKind.Int, start, literal, value, 0);
    }

    private Token LexString(ref int pos)
    {
        int start = pos;
        pos++;
        var sb = new StringBuilder();
        while (true)
        {
            if (pos >= text.Length)
            {
                throw Error(MacroCodes.Syntax, start, "unterminated string literal");
            }

            char c = text[pos];
            if (c == '"')
            {
                pos++;
                return new Token(TokenKind.String, start, sb.ToString(), 0, 0);
            }

            if (c == '\\')
            {
                if (pos + 1 >= text.Length)
                {
                    throw Error(MacroCodes.Syntax, start, "unterminated string literal");
                }

                char e = text[pos + 1];
                switch (e)
                {
                    case '\\':
                        sb.Append('\\');
                        break;
                    case '"':
                        sb.Append('"');
                        break;
                    case 'n':
                        sb.Append('\n');
                        break;
                    case 't':
                        sb.Append('\t');
                        break;
                    default:
                        throw Error(MacroCodes.Syntax, pos, "invalid escape sequence '\\" + e + "' in string literal");
                }

                pos += 2;
            }
            else
            {
                sb.Append(c);
                pos++;
            }
        }
    }

    private Token LexRegex(ref int pos)
    {
        int start = pos;
        pos++;
        var sb = new StringBuilder();
        while (true)
        {
            if (pos >= text.Length)
            {
                throw Error(MacroCodes.Syntax, start, "unterminated regex literal");
            }

            char c = text[pos];
            if (c == '/')
            {
                pos++;
                return new Token(TokenKind.Regex, start, sb.ToString(), 0, 0);
            }

            if (c == '\\' && pos + 1 < text.Length)
            {
                if (text[pos + 1] == '/')
                {
                    sb.Append('/');
                }
                else
                {
                    sb.Append(c).Append(text[pos + 1]);
                }

                pos += 2;
            }
            else
            {
                sb.Append(c);
                pos++;
            }
        }
    }

    private Token LexOperator(ref int pos)
    {
        int start = pos;
        char c = text[pos];
        char n = pos + 1 < text.Length ? text[pos + 1] : '\0';
        TokenKind kind;
        int length = 2;
        switch (c)
        {
            case '=' when n == '=':
                kind = TokenKind.EqEq;
                break;
            case '=' when n == '~':
                kind = TokenKind.Match;
                break;
            case '!' when n == '=':
                kind = TokenKind.NotEq;
                break;
            case '!' when n == '~':
                kind = TokenKind.NotMatch;
                break;
            case '<' when n == '=':
                kind = TokenKind.Le;
                break;
            case '>' when n == '=':
                kind = TokenKind.Ge;
                break;
            case '&' when n == '&':
                kind = TokenKind.AndAnd;
                break;
            case '|' when n == '|':
                kind = TokenKind.OrOr;
                break;
            default:
                length = 1;
                kind = c switch
                {
                    '+' => TokenKind.Plus,
                    '-' => TokenKind.Minus,
                    '*' => TokenKind.Star,
                    '/' => TokenKind.Slash,
                    '%' => TokenKind.Percent,
                    '<' => TokenKind.Lt,
                    '>' => TokenKind.Gt,
                    '!' => TokenKind.Bang,
                    '~' => TokenKind.Tilde,
                    '?' => TokenKind.Question,
                    ':' => TokenKind.Colon,
                    '=' => TokenKind.Assign,
                    '(' => TokenKind.LParen,
                    ')' => TokenKind.RParen,
                    '[' => TokenKind.LBracket,
                    ']' => TokenKind.RBracket,
                    ',' => TokenKind.Comma,
                    ';' => TokenKind.Semicolon,
                    _ => throw Error(MacroCodes.Syntax, pos, "unexpected character '" + CharText(pos) + "' in code"),
                };
                break;
        }

        pos += length;
        return new Token(kind, start, text.Substring(start, length), 0, 0);
    }

    private string CharText(int pos) =>
        char.IsHighSurrogate(text[pos]) && pos + 1 < text.Length && char.IsLowSurrogate(text[pos + 1])
            ? text.Substring(pos, 2)
            : char.IsControl(text[pos])
                ? "U+" + ((int)text[pos]).ToString("X4", CultureInfo.InvariantCulture)
                : text[pos].ToString();
}
