using System.Globalization;

namespace Vela.Localization;

/// <summary>Bounded interpreter for GNU gettext plural expressions; no runtime code generation.</summary>
public sealed class PluralRule
{
    private readonly Func<long, long> expression;
    private readonly int count;
    private PluralRule(Func<long, long> expression, int count) { this.expression = expression; this.count = count; }

    public static PluralRule Parse(string expression, int pluralCount)
    {
        if (pluralCount is < 1 or > 16 || expression.Length > 4096)
            throw new InvalidDataException("Invalid gettext plural rule.");
        return new(new Parser(expression).Parse(), pluralCount);
    }

    public int Evaluate(long n)
    {
        long value = expression(Math.Max(0, n));
        return value >= 0 && value < count ? (int)value : 0;
    }

    private sealed class Parser(string text)
    {
        private int position, depth, nodes;
        private void Space() { while (position < text.Length && char.IsWhiteSpace(text[position])) position++; }
        private bool Take(string token)
        {
            Space();
            if (!text.AsSpan(position).StartsWith(token, StringComparison.Ordinal)) return false;
            // A single operator must not consume the start of a longer operator.
            if (token is "<" or ">" or "!" && position + 1 < text.Length && text[position + 1] == '=') return false;
            position += token.Length; return true;
        }
        private InvalidDataException Error() => new("Invalid gettext plural expression at " + position.ToString(CultureInfo.InvariantCulture) + ".");
        private Func<long, long> Node(Func<long, long> value)
        { if (++nodes > 1024) throw Error(); return value; }

        public Func<long, long> Parse()
        {
            var result = Conditional(); Space();
            if (position != text.Length) throw Error();
            return result;
        }
        private Func<long, long> Conditional()
        {
            if (++depth > 64) throw Error();
            try
            {
                var condition = Or();
                if (!Take("?")) return condition;
                var yes = Conditional();
                if (!Take(":")) throw Error();
                var no = Conditional();
                return Node(n => condition(n) != 0 ? yes(n) : no(n));
            }
            finally { depth--; }
        }
        private Func<long, long> Or()
        {
            var value = And();
            while (Take("||")) { var left = value; var right = And(); value = Node(n => left(n) != 0 || right(n) != 0 ? 1 : 0); }
            return value;
        }
        private Func<long, long> And()
        {
            var value = Equality();
            while (Take("&&")) { var left = value; var right = Equality(); value = Node(n => left(n) != 0 && right(n) != 0 ? 1 : 0); }
            return value;
        }
        private Func<long, long> Equality()
        {
            var value = Relation();
            while (true)
            {
                bool equal = Take("==");
                if (!equal && !Take("!=")) return value;
                var left = value; var right = Relation();
                value = Node(n => (left(n) == right(n)) == equal ? 1 : 0);
            }
        }
        private Func<long, long> Relation()
        {
            var value = Add();
            while (true)
            {
                string? op = Take("<=") ? "<=" : Take(">=") ? ">=" : Take("<") ? "<" : Take(">") ? ">" : null;
                if (op is null) return value;
                var left = value; var right = Add();
                value = Node(n => op switch { "<=" => left(n) <= right(n) ? 1 : 0, ">=" => left(n) >= right(n) ? 1 : 0,
                    "<" => left(n) < right(n) ? 1 : 0, _ => left(n) > right(n) ? 1 : 0 });
            }
        }
        private Func<long, long> Add()
        {
            var value = Multiply();
            while (true)
            {
                bool plus = Take("+");
                if (!plus && !Take("-")) return value;
                var left = value; var right = Multiply();
                value = Node(n => plus ? unchecked(left(n) + right(n)) : unchecked(left(n) - right(n)));
            }
        }
        private Func<long, long> Multiply()
        {
            var value = Unary();
            while (true)
            {
                string? op = Take("*") ? "*" : Take("/") ? "/" : Take("%") ? "%" : null;
                if (op is null) return value;
                var left = value; var right = Unary();
                value = Node(n =>
                {
                    long a = left(n), b = right(n);
                    if (op == "*") return unchecked(a * b);
                    if (b == 0 || a == long.MinValue && b == -1) return 0;
                    return op == "/" ? a / b : a % b;
                });
            }
        }
        private Func<long, long> Unary()
        {
            if (++depth > 64) throw Error();
            try
            {
                if (Take("!")) { var x = Unary(); return Node(n => x(n) == 0 ? 1 : 0); }
                if (Take("-")) { var x = Unary(); return Node(n => unchecked(-x(n))); }
                if (Take("+")) return Unary();
                if (Take("(")) { var x = Conditional(); if (!Take(")")) throw Error(); return x; }
                if (Take("n")) return Node(n => n);
                Space(); int start = position;
                while (position < text.Length && char.IsAsciiDigit(text[position])) position++;
                if (start == position || !long.TryParse(text.AsSpan(start, position - start), NumberStyles.None, CultureInfo.InvariantCulture, out long number))
                    throw Error();
                return Node(_ => number);
            }
            finally { depth--; }
        }
    }
}
