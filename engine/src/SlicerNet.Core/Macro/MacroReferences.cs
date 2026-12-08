using System.Collections.Generic;

namespace SlicerNet.Core.Macro;

internal enum MacroReferenceKind
{
    /// <summary>A name read in a code block or condition.</summary>
    Variable,

    /// <summary>The name of a legacy placeholder.</summary>
    Placeholder,

    /// <summary>A function call (name checked at parse time).</summary>
    Function,

    /// <summary>The name of a <c>local</c>/<c>global</c> declaration.</summary>
    Declaration,

    /// <summary>The target of an assignment.</summary>
    Assignment,
}

/// <summary>One static reference (input of the P2 scan): kind, name, position, whether it is subscripted, and whether a bare name
/// appears where a scalar is required.</summary>
internal sealed record MacroReference(MacroReferenceKind Kind, string Name, SourcePos Pos, bool Subscripted, bool BareInScalarPosition);

/// <summary>Collects <see cref="MacroReference"/>s over ALL branches of a template, executed or not, in source order.</summary>
internal static class MacroReferences
{
    public static IReadOnlyList<MacroReference> Collect(MacroTemplate template)
    {
        var list = new List<MacroReference>();
        if (template.Condition is not null)
        {
            Expr(template.Condition, scalar: true, list);
        }

        Items(template.Items, list);
        return list;
    }

    private static void Items(TemplateItem[] items, List<MacroReference> list)
    {
        foreach (TemplateItem item in items)
        {
            switch (item)
            {
                case PlaceholderItem p:
                    bool subscripted = p.IndexName is not null;
                    list.Add(new MacroReference(MacroReferenceKind.Placeholder, p.Name, p.Pos, subscripted, !subscripted));
                    if (p.IndexName is not null)
                    {
                        list.Add(new MacroReference(MacroReferenceKind.Variable, p.IndexName, p.IndexPos, false, true));
                    }

                    break;
                case BlockItem b:
                    Stmts(b.Body, list);
                    break;
                case CondItem c:
                    for (int i = 0; i < c.Conditions.Length; i++)
                    {
                        Expr(c.Conditions[i], scalar: true, list);
                        Items(c.Branches[i], list);
                    }

                    if (c.ElseBranch is not null)
                    {
                        Items(c.ElseBranch, list);
                    }

                    break;
            }
        }
    }

    private static void Stmts(Stmt[] body, List<MacroReference> list)
    {
        foreach (Stmt s in body)
        {
            switch (s)
            {
                case ExprStmt e:
                    Expr(e.Value, scalar: true, list);
                    break;
                case DeclStmt d:
                    list.Add(new MacroReference(MacroReferenceKind.Declaration, d.Name, d.Pos, false, false));
                    Expr(d.Value, scalar: false, list);
                    break;
                case AssignStmt a:
                    list.Add(new MacroReference(MacroReferenceKind.Assignment, a.Name, a.Pos, a.Index is not null, false));
                    if (a.Index is not null)
                    {
                        Expr(a.Index, scalar: true, list);
                    }

                    Expr(a.Value, scalar: a.Index is not null, list);
                    break;
                case IfStmt f:
                    for (int i = 0; i < f.Conditions.Length; i++)
                    {
                        Expr(f.Conditions[i], scalar: true, list);
                        Stmts(f.Bodies[i], list);
                    }

                    if (f.ElseBody is not null)
                    {
                        Stmts(f.ElseBody, list);
                    }

                    break;
            }
        }
    }

    private static void Expr(Expr e, bool scalar, List<MacroReference> list)
    {
        switch (e)
        {
            case VarRef v:
                list.Add(new MacroReference(MacroReferenceKind.Variable, v.Name, v.Pos, false, scalar));
                break;
            case IndexRef r:
                list.Add(new MacroReference(MacroReferenceKind.Variable, r.Name, r.Pos, true, false));
                Expr(r.Index, scalar: true, list);
                break;
            case CallExpr c:
                list.Add(new MacroReference(MacroReferenceKind.Function, c.Name, c.Pos, false, false));
                for (int i = 0; i < c.Args.Length; i++)
                {
                    bool argScalar = c.Function.Id switch
                    {
                        MacroFunctionId.Size or MacroFunctionId.Empty or MacroFunctionId.IsNil => false,
                        MacroFunctionId.InterpolateTable => i == 0,
                        _ => true,
                    };
                    Expr(c.Args[i], argScalar, list);
                }

                break;
            case UnaryExpr u:
                Expr(u.Operand, scalar: true, list);
                break;
            case BinaryExpr b:
                Expr(b.Left, scalar: true, list);
                Expr(b.Right, scalar: true, list);
                break;
            case LogicalExpr l:
                Expr(l.Left, scalar: true, list);
                Expr(l.Right, scalar: true, list);
                break;
            case MatchExpr m:
                Expr(m.Subject, scalar: true, list);
                Expr(m.Pattern, scalar: true, list);
                break;
            case TernaryExpr t:
                Expr(t.Condition, scalar: true, list);
                Expr(t.Then, scalar, list);
                Expr(t.Else, scalar, list);
                break;
            case VectorLit vl:
                foreach (Expr item in vl.Items)
                {
                    Expr(item, scalar: true, list);
                }

                break;
        }
    }

    public static bool HasToolChangeCandidate(MacroTemplate template)
    {
        var segments = new List<string>();
        if (template.Condition is not null)
        {
            Strings(template.Condition, segments);
        }

        Segments(template.Items, segments);
        foreach (string segment in segments)
        {
            if (IsCandidateSegment(segment))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A <c>T</c>/<c>t</c> preceded (from the segment start or the previous LF) only by spaces and TABs, and followed by a decimal digit or
    /// being the last character of the segment.
    /// </summary>
    internal static bool IsCandidateSegment(string segment)
    {
        bool lineStart = true;
        for (int i = 0; i < segment.Length; i++)
        {
            char c = segment[i];
            if (c == '\n')
            {
                lineStart = true;
            }
            else if (c is ' ' or '\t')
            {
                // still only blanks since the line start
            }
            else
            {
                if (lineStart && c is 'T' or 't' && (i == segment.Length - 1 || char.IsAsciiDigit(segment[i + 1])))
                {
                    return true;
                }

                lineStart = false;
            }
        }

        return false;
    }

    private static void Segments(TemplateItem[] items, List<string> segments)
    {
        foreach (TemplateItem item in items)
        {
            switch (item)
            {
                case TextItem t:
                    segments.Add(t.Text);
                    break;
                case BlockItem b:
                    StmtStrings(b.Body, segments);
                    break;
                case CondItem c:
                    for (int i = 0; i < c.Conditions.Length; i++)
                    {
                        Strings(c.Conditions[i], segments);
                        Segments(c.Branches[i], segments);
                    }

                    if (c.ElseBranch is not null)
                    {
                        Segments(c.ElseBranch, segments);
                    }

                    break;
            }
        }
    }

    private static void StmtStrings(Stmt[] body, List<string> segments)
    {
        foreach (Stmt s in body)
        {
            switch (s)
            {
                case ExprStmt e:
                    Strings(e.Value, segments);
                    break;
                case DeclStmt d:
                    Strings(d.Value, segments);
                    break;
                case AssignStmt a:
                    if (a.Index is not null)
                    {
                        Strings(a.Index, segments);
                    }

                    Strings(a.Value, segments);
                    break;
                case IfStmt f:
                    for (int i = 0; i < f.Conditions.Length; i++)
                    {
                        Strings(f.Conditions[i], segments);
                        StmtStrings(f.Bodies[i], segments);
                    }

                    if (f.ElseBody is not null)
                    {
                        StmtStrings(f.ElseBody, segments);
                    }

                    break;
            }
        }
    }

    private static void Strings(Expr e, List<string> segments)
    {
        switch (e)
        {
            case StringLit s:
                segments.Add(s.Value);
                break;
            case IndexRef r:
                Strings(r.Index, segments);
                break;
            case CallExpr c:
                foreach (Expr a in c.Args)
                {
                    Strings(a, segments);
                }

                break;
            case UnaryExpr u:
                Strings(u.Operand, segments);
                break;
            case BinaryExpr b:
                Strings(b.Left, segments);
                Strings(b.Right, segments);
                break;
            case LogicalExpr l:
                Strings(l.Left, segments);
                Strings(l.Right, segments);
                break;
            case MatchExpr m:
                Strings(m.Subject, segments);
                Strings(m.Pattern, segments);
                break;
            case TernaryExpr t:
                Strings(t.Condition, segments);
                Strings(t.Then, segments);
                Strings(t.Else, segments);
                break;
            case VectorLit v:
                foreach (Expr item in v.Items)
                {
                    Strings(item, segments);
                }

                break;
        }
    }
}
