using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Macro;

public sealed class MacroTemplate
{
    internal MacroTemplate(string name, string text, SourceMap map, TemplateItem[]? items, Expr? condition, bool isCondition)
    {
        Name = name;
        Text = text;
        Map = map;
        Items = items ?? [];
        Condition = condition;
        IsCondition = isCondition;
        References = MacroReferences.Collect(this);
        HasToolChangeCandidate = MacroReferences.HasToolChangeCandidate(this);
    }

    public string Name { get; }

    public string Text { get; }

    internal SourceMap Map { get; }

    /// <summary>Template layer (templates only).</summary>
    internal TemplateItem[] Items { get; }

    internal Expr? Condition { get; }

    internal bool IsCondition { get; }

    internal IReadOnlyList<MacroReference> References { get; }

    /// <summary>P2 fact for change_filament_gcode: some text component or string literal, in any branch, holds a T candidate; false
    /// means the template cannot write <c>T</c> (MACRO_TOOLCHANGE_MISSING_T).</summary>
    internal bool HasToolChangeCandidate { get; }
}

public readonly record struct MacroParseResult(MacroTemplate? Template, MacroDiagnostic? Diagnostic)
{
    public bool IsSuccess => Template is not null;
}

/// <summary>Parser of the template language. Parse-time errors (E-SYNTAX, E-LITERAL, E-REGEX, E-UNKNOWN-FUNC, E-ARG for the argument
/// count) are reported even inside branches that never run.</summary>
public static class MacroParser
{
    /// <summary>Maximum nesting of expressions, statements and text-level conditions (guards the recursion; deeper is E-SYNTAX).</summary>
    internal const int MaxDepth = 256;

    public static MacroParseResult Parse(string templateName, string text)
    {
        ArgumentNullException.ThrowIfNull(templateName);
        ArgumentNullException.ThrowIfNull(text);
        var map = new SourceMap(text);
        try
        {
            List<RawPiece> pieces = new MacroLexer(text, map).SplitTemplate();
            TemplateItem[] items = new TemplateAssembler(text, map, pieces).Assemble();
            return new MacroParseResult(new MacroTemplate(templateName, text, map, items, null, isCondition: false), null);
        }
        catch (MacroError e)
        {
            return new MacroParseResult(null, e.ToDiagnostic(templateName, map));
        }
    }

    internal static MacroParseResult ParseCondition(string name, string text)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(text);
        var map = new SourceMap(text);
        if (text.Length == 0)
        {
            return new MacroParseResult(new MacroTemplate(name, text, map, null, null, isCondition: true), null);
        }

        try
        {
            Token[] tokens = new MacroLexer(text, map).LexCondition();
            var parser = new CodeParser(tokens, map);
            Expr expr = parser.ParseExpr();
            parser.ExpectEnd();
            return new MacroParseResult(new MacroTemplate(name, text, map, null, expr, isCondition: true), null);
        }
        catch (MacroError e)
        {
            return new MacroParseResult(null, e.ToDiagnostic(name, map));
        }
    }

    private sealed class TemplateAssembler
    {
        private readonly string text;
        private readonly SourceMap map;
        private readonly List<RawPiece> pieces;

        public TemplateAssembler(string text, SourceMap map, List<RawPiece> pieces)
        {
            this.text = text;
            this.map = map;
            this.pieces = pieces;
        }

        private enum MarkKind
        {
            None,
            If,
            Elsif,
            Else,
            Endif,
        }

        private sealed class OpenGroup
        {
            public OpenGroup(int offset, Expr condition)
            {
                Offset = offset;
                Conditions.Add(condition);
                Branches.Add([]);
            }

            public int Offset { get; }

            public List<Expr> Conditions { get; } = [];

            public List<List<TemplateItem>> Branches { get; } = [];

            public List<TemplateItem>? ElseBranch { get; set; }

            public List<TemplateItem> Current => ElseBranch ?? Branches[^1];
        }

        public TemplateItem[] Assemble()
        {
            var root = new List<TemplateItem>();
            var stack = new Stack<OpenGroup>();
            foreach (RawPiece piece in pieces)
            {
                List<TemplateItem> target = stack.Count > 0 ? stack.Peek().Current : root;
                switch (piece)
                {
                    case RawText t:
                        target.Add(new TextItem(map.PosOf(t.Offset), text[t.Offset..t.End], t.Offset));
                        break;
                    case RawPlaceholder p:
                        target.Add(new PlaceholderItem(
                            map.PosOf(p.Offset), p.Name, p.IndexName, map.PosOf(Math.Max(p.IndexOffset, p.Offset))));
                        break;
                    case RawBlock b:
                        HandleBlock(b, root, stack);
                        break;
                }
            }

            if (stack.Count > 0)
            {
                throw new MacroError(MacroCodes.Syntax, map.PosOf(stack.Peek().Offset), "missing '{endif}' for this '{if}'");
            }

            return root.ToArray();
        }

        private void HandleBlock(RawBlock block, List<TemplateItem> root, Stack<OpenGroup> stack)
        {
            Token[] tokens = block.Tokens;
            var parser = new CodeParser(tokens, map);
            MarkKind mark = MarkKind.None;
            Expr? condition = null;
            TokenKind first = tokens[0].Kind;
            if (first is TokenKind.KwIf or TokenKind.KwElsif)
            {
                parser.Advance();
                condition = parser.ParseExpr();
                if (parser.AtEnd)
                {
                    mark = first == TokenKind.KwIf ? MarkKind.If : MarkKind.Elsif;
                }
                else
                {
                    parser = new CodeParser(tokens, map);
                }
            }
            else if (first == TokenKind.KwElse && tokens[1].Kind == TokenKind.End)
            {
                mark = MarkKind.Else;
            }
            else if (first == TokenKind.KwEndif && tokens[1].Kind == TokenKind.End)
            {
                mark = MarkKind.Endif;
            }

            SourcePos pos = map.PosOf(block.Offset);
            switch (mark)
            {
                case MarkKind.None:
                    Stmt[] body = parser.ParseProgram();
                    (stack.Count > 0 ? stack.Peek().Current : root).Add(new BlockItem(pos, body));
                    break;
                case MarkKind.If:
                    if (stack.Count >= MaxDepth)
                    {
                        throw new MacroError(MacroCodes.Syntax, pos, "text-level conditions nested too deeply");
                    }

                    stack.Push(new OpenGroup(block.Offset, condition!));
                    break;
                case MarkKind.Elsif:
                    if (stack.Count == 0)
                    {
                        throw new MacroError(MacroCodes.Syntax, pos, "'{elsif}' without a matching '{if}'");
                    }

                    if (stack.Peek().ElseBranch is not null)
                    {
                        throw new MacroError(MacroCodes.Syntax, pos, "'{elsif}' after '{else}'");
                    }

                    stack.Peek().Conditions.Add(condition!);
                    stack.Peek().Branches.Add([]);
                    break;
                case MarkKind.Else:
                    if (stack.Count == 0)
                    {
                        throw new MacroError(MacroCodes.Syntax, pos, "'{else}' without a matching '{if}'");
                    }

                    if (stack.Peek().ElseBranch is not null)
                    {
                        throw new MacroError(MacroCodes.Syntax, pos, "duplicate '{else}'");
                    }

                    stack.Peek().ElseBranch = [];
                    break;
                case MarkKind.Endif:
                    if (stack.Count == 0)
                    {
                        throw new MacroError(MacroCodes.Syntax, pos, "'{endif}' without a matching '{if}'");
                    }

                    OpenGroup g = stack.Pop();
                    var branches = new TemplateItem[g.Branches.Count][];
                    for (int i = 0; i < branches.Length; i++)
                    {
                        branches[i] = g.Branches[i].ToArray();
                    }

                    var item = new CondItem(map.PosOf(g.Offset), g.Conditions.ToArray(), branches, g.ElseBranch?.ToArray());
                    (stack.Count > 0 ? stack.Peek().Current : root).Add(item);
                    break;
            }
        }
    }

    private sealed class CodeParser
    {
        private readonly Token[] tokens;
        private readonly SourceMap map;
        private int index;
        private int depth;

        public CodeParser(Token[] tokens, SourceMap map)
        {
            this.tokens = tokens;
            this.map = map;
        }

        public bool AtEnd => Current.Kind == TokenKind.End;

        private Token Current => tokens[index];

        public void Advance() => index++;

        private SourcePos Pos(Token t) => map.PosOf(t.Offset);

        private MacroError Unexpected(Token t, string expected) =>
            new(MacroCodes.Syntax, Pos(t), t.Kind == TokenKind.End
                ? "unexpected end of code, expected " + expected
                : "unexpected '" + t.Text + "', expected " + expected);

        public void ExpectEnd()
        {
            if (!AtEnd)
            {
                throw Unexpected(Current, "end of expression");
            }
        }

        private Token Expect(TokenKind kind, string what)
        {
            Token t = Current;
            if (t.Kind != kind)
            {
                throw Unexpected(t, what);
            }

            index++;
            return t;
        }

        private void Enter(Token at)
        {
            if (++depth > MaxDepth)
            {
                throw new MacroError(MacroCodes.Syntax, Pos(at), "expression nested too deeply");
            }
        }

        public Stmt[] ParseProgram()
        {
            Stmt[] body = ParseStatements();
            if (!AtEnd)
            {
                throw Unexpected(Current, "';' or end of code block");
            }

            return body;
        }

        private Stmt[] ParseStatements()
        {
            var list = new List<Stmt>();
            while (true)
            {
                while (Current.Kind == TokenKind.Semicolon)
                {
                    index++;
                }

                if (Current.Kind is TokenKind.End or TokenKind.KwElsif or TokenKind.KwElse or TokenKind.KwEndif)
                {
                    return list.ToArray();
                }

                Stmt s = ParseStatement();
                list.Add(s);
                if (s is IfStmt)
                {
                    continue;
                }

                if (Current.Kind == TokenKind.Semicolon)
                {
                    continue;
                }

                if (Current.Kind is TokenKind.End or TokenKind.KwElsif or TokenKind.KwElse or TokenKind.KwEndif)
                {
                    return list.ToArray();
                }

                throw Unexpected(Current, "';' between statements");
            }
        }

        private Stmt ParseStatement()
        {
            Token t = Current;
            switch (t.Kind)
            {
                case TokenKind.KwIf:
                    return ParseIfStmt();
                case TokenKind.KwLocal:
                case TokenKind.KwGlobal:
                    {
                        index++;
                        Token name = Expect(TokenKind.Ident, "a variable name");
                        Expect(TokenKind.Assign, "'='");
                        Expr value = ParseExpr();
                        return new DeclStmt(Pos(t), t.Kind == TokenKind.KwGlobal, name.Text!, value);
                    }

                default:
                    {
                        Expr e = ParseExpr();
                        if (Current.Kind != TokenKind.Assign)
                        {
                            return new ExprStmt(e.Pos, e);
                        }

                        Token assign = Current;
                        index++;
                        Expr value = ParseExpr();
                        return e switch
                        {
                            VarRef v => new AssignStmt(v.Pos, v.Name, null, v.Pos, value),
                            IndexRef r => new AssignStmt(r.Pos, r.Name, r.Index, r.BracketPos, value),
                            _ => throw new MacroError(MacroCodes.Syntax, Pos(assign), "left side of '=' must be a variable or a subscripted variable"),
                        };
                    }
            }
        }

        private IfStmt ParseIfStmt()
        {
            Token start = Current;
            Enter(start);
            var conditions = new List<Expr>();
            var bodies = new List<Stmt[]>();
            Stmt[]? elseBody = null;
            index++;
            conditions.Add(ParseExpr());
            Expect(TokenKind.KwThen, "'then'");
            bodies.Add(ParseStatements());
            while (Current.Kind == TokenKind.KwElsif)
            {
                index++;
                conditions.Add(ParseExpr());
                Expect(TokenKind.KwThen, "'then'");
                bodies.Add(ParseStatements());
            }

            if (Current.Kind == TokenKind.KwElse)
            {
                index++;
                elseBody = ParseStatements();
                if (Current.Kind is TokenKind.KwElse or TokenKind.KwElsif)
                {
                    throw Unexpected(Current, "'endif'");
                }
            }

            Expect(TokenKind.KwEndif, "'endif'");
            depth--;
            return new IfStmt(Pos(start), conditions.ToArray(), bodies.ToArray(), elseBody);
        }

        /// <summary>expr = or_expr , [ "?" , expr , ":" , expr ] (right associative).</summary>
        public Expr ParseExpr()
        {
            Enter(Current);
            Expr condition = ParseOr();
            if (Current.Kind == TokenKind.Question)
            {
                index++;
                Expr then = ParseExpr();
                Expect(TokenKind.Colon, "':'");
                Expr otherwise = ParseExpr();
                condition = new TernaryExpr(condition.Pos, condition, then, otherwise);
            }

            depth--;
            return condition;
        }

        private Expr ParseOr()
        {
            Expr left = ParseAnd();
            while (Current.Kind is TokenKind.KwOr or TokenKind.OrOr)
            {
                Token op = Current;
                index++;
                Expr right = ParseAnd();
                left = new LogicalExpr(left.Pos, false, left, right, Pos(op));
            }

            return left;
        }

        private Expr ParseAnd()
        {
            Expr left = ParseComparison();
            while (Current.Kind is TokenKind.KwAnd or TokenKind.AndAnd)
            {
                Token op = Current;
                index++;
                Expr right = ParseComparison();
                left = new LogicalExpr(left.Pos, true, left, right, Pos(op));
            }

            return left;
        }

        /// <summary>Comparisons and regex matches are non-associative: <c>a &lt; b &lt; c</c> is E-SYNTAX.</summary>
        private Expr ParseComparison()
        {
            Expr left = ParseAdditive();
            Token op = Current;
            Expr result;
            if (op.Kind is TokenKind.Match or TokenKind.NotMatch)
            {
                index++;
                Token patternStart = Current;
                Expr pattern = ParseUnary();
                if (pattern is not RegexLit && pattern is not UnaryExpr { Op: UnaryOp.Tilde })
                {
                    throw new MacroError(MacroCodes.Syntax, Pos(patternStart), "right side of '" + op.Text + "' must be a regex literal or '~' string");
                }

                result = new MatchExpr(left.Pos, op.Kind == TokenKind.NotMatch, left, pattern, Pos(op));
            }
            else if (ComparisonOp(op.Kind) is BinaryOp cmp)
            {
                index++;
                Expr right = ParseAdditive();
                result = new BinaryExpr(left.Pos, cmp, left, right, Pos(op));
            }
            else
            {
                return left;
            }

            if (ComparisonOp(Current.Kind) is not null || Current.Kind is TokenKind.Match or TokenKind.NotMatch)
            {
                throw new MacroError(MacroCodes.Syntax, Pos(Current), "comparison operators are not associative; use parentheses");
            }

            return result;
        }

        private static BinaryOp? ComparisonOp(TokenKind kind) => kind switch
        {
            TokenKind.EqEq => BinaryOp.Eq,
            TokenKind.NotEq => BinaryOp.Ne,
            TokenKind.Lt => BinaryOp.Lt,
            TokenKind.Gt => BinaryOp.Gt,
            TokenKind.Le => BinaryOp.Le,
            TokenKind.Ge => BinaryOp.Ge,
            _ => null,
        };

        private Expr ParseAdditive()
        {
            Expr left = ParseMultiplicative();
            while (Current.Kind is TokenKind.Plus or TokenKind.Minus)
            {
                Token op = Current;
                index++;
                Expr right = ParseMultiplicative();
                left = new BinaryExpr(left.Pos, op.Kind == TokenKind.Plus ? BinaryOp.Add : BinaryOp.Sub, left, right, Pos(op));
            }

            return left;
        }

        private Expr ParseMultiplicative()
        {
            Expr left = ParseUnary();
            while (Current.Kind is TokenKind.Star or TokenKind.Slash or TokenKind.Percent)
            {
                Token op = Current;
                index++;
                Expr right = ParseUnary();
                BinaryOp bop = op.Kind switch
                {
                    TokenKind.Star => BinaryOp.Mul,
                    TokenKind.Slash => BinaryOp.Div,
                    _ => BinaryOp.Mod,
                };
                left = new BinaryExpr(left.Pos, bop, left, right, Pos(op));
            }

            return left;
        }

        private Expr ParseUnary()
        {
            Token t = Current;
            UnaryOp? op = t.Kind switch
            {
                TokenKind.Minus => UnaryOp.Negate,
                TokenKind.Plus => UnaryOp.Plus,
                TokenKind.Bang or TokenKind.KwNot => UnaryOp.Not,
                TokenKind.Tilde => UnaryOp.Tilde,
                _ => null,
            };
            if (op is null)
            {
                return ParsePrimary();
            }

            Enter(t);
            index++;
            Expr operand = ParseUnary();
            depth--;
            return new UnaryExpr(Pos(t), op.Value, operand);
        }

        private Expr ParsePrimary()
        {
            Token t = Current;
            SourcePos pos = Pos(t);
            switch (t.Kind)
            {
                case TokenKind.Int:
                    index++;
                    return new IntLit(pos, t.IntValue);
                case TokenKind.Float:
                    index++;
                    return new FloatLit(pos, t.FloatValue);
                case TokenKind.String:
                    index++;
                    return new StringLit(pos, t.Text!);
                case TokenKind.KwTrue:
                case TokenKind.KwFalse:
                    index++;
                    return new BoolLit(pos, t.Kind == TokenKind.KwTrue);
                case TokenKind.Regex:
                    {
                        index++;
                        RegexCheck check = MacroRegex.TryCompile(t.Text!, out System.Text.RegularExpressions.Regex? regex, out string error);
                        if (check != RegexCheck.Ok)
                        {
                            throw check == RegexCheck.OutsideSubset
                                ? new MacroError(MacroCodes.Regex, pos, "regex /" + t.Text + "/ is outside the supported dialect: " + error, MacroFailureKind.RegexOutsideSubset)
                                : new MacroError(MacroCodes.Regex, pos, "invalid regex /" + t.Text + "/: " + error);
                        }

                        return new RegexLit(pos, t.Text!, regex!);
                    }

                case TokenKind.Ident:
                    index++;
                    if (Current.Kind == TokenKind.LParen)
                    {
                        return ParseCall(t, pos);
                    }

                    if (Current.Kind == TokenKind.LBracket)
                    {
                        SourcePos bracket = Pos(Current);
                        index++;
                        Expr sub = ParseExpr();
                        Expect(TokenKind.RBracket, "']'");
                        return new IndexRef(pos, t.Text!, sub, bracket);
                    }

                    return new VarRef(pos, t.Text!);
                case TokenKind.LParen:
                    {
                        index++;
                        Expr first = ParseExpr();
                        if (Current.Kind != TokenKind.Comma)
                        {
                            Expect(TokenKind.RParen, "')'");
                            return first;
                        }

                        var items = new List<Expr> { first };
                        while (Current.Kind == TokenKind.Comma)
                        {
                            index++;
                            items.Add(ParseExpr());
                        }

                        Expect(TokenKind.RParen, "')'");
                        return new VectorLit(pos, items.ToArray());
                    }

                default:
                    throw Unexpected(t, "an expression");
            }
        }

        private CallExpr ParseCall(Token name, SourcePos pos)
        {
            index++; // (
            var args = new List<Expr>();
            if (Current.Kind != TokenKind.RParen)
            {
                args.Add(ParseExpr());
                while (Current.Kind == TokenKind.Comma)
                {
                    index++;
                    args.Add(ParseExpr());
                }
            }

            Expect(TokenKind.RParen, "')'");
            if (!MacroFunctions.TryGet(name.Text!, out MacroFunction? fn))
            {
                throw new MacroError(MacroCodes.UnknownFunc, pos, "unknown function '" + name.Text + "'");
            }

            if (args.Count < fn!.MinArgs || args.Count > fn.MaxArgs)
            {
                throw new MacroError(MacroCodes.Arg, pos, "function '" + fn.Name + "' expects " + fn.ArityText + ", got " + args.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            return new CallExpr(pos, name.Text!, fn, args.ToArray());
        }
    }
}
