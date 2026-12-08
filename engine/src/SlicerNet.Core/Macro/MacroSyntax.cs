using System.Text.RegularExpressions;

namespace SlicerNet.Core.Macro;

// Syntax tree of the template language. Immutable; every node carries the SourcePos of its first token,
// operator nodes additionally the position of the operator token (diagnostic positions).

/// <summary>Base of all expression nodes; <see cref="Pos"/> is the first token of the expression.</summary>
internal abstract record Expr(SourcePos Pos);

internal sealed record IntLit(SourcePos Pos, long Value) : Expr(Pos);

internal sealed record FloatLit(SourcePos Pos, double Value) : Expr(Pos);

internal sealed record StringLit(SourcePos Pos, string Value) : Expr(Pos);

internal sealed record BoolLit(SourcePos Pos, bool Value) : Expr(Pos);

internal sealed record RegexLit(SourcePos Pos, string Pattern, Regex Compiled) : Expr(Pos);

internal sealed record VarRef(SourcePos Pos, string Name) : Expr(Pos);

internal sealed record IndexRef(SourcePos Pos, string Name, Expr Index, SourcePos BracketPos) : Expr(Pos);

internal sealed record CallExpr(SourcePos Pos, string Name, MacroFunction Function, Expr[] Args) : Expr(Pos);

internal enum UnaryOp
{
    Negate,
    Plus,
    Not,
    Tilde,
}

internal sealed record UnaryExpr(SourcePos Pos, UnaryOp Op, Expr Operand) : Expr(Pos);

internal enum BinaryOp
{
    Add,
    Sub,
    Mul,
    Div,
    Mod,
    Eq,
    Ne,
    Lt,
    Gt,
    Le,
    Ge,
}

internal sealed record BinaryExpr(SourcePos Pos, BinaryOp Op, Expr Left, Expr Right, SourcePos OpPos) : Expr(Pos);

internal sealed record LogicalExpr(SourcePos Pos, bool IsAnd, Expr Left, Expr Right, SourcePos OpPos) : Expr(Pos);

internal sealed record MatchExpr(SourcePos Pos, bool Negate, Expr Subject, Expr Pattern, SourcePos OpPos) : Expr(Pos);

internal sealed record TernaryExpr(SourcePos Pos, Expr Condition, Expr Then, Expr Else) : Expr(Pos);

internal sealed record VectorLit(SourcePos Pos, Expr[] Items) : Expr(Pos);

internal abstract record Stmt(SourcePos Pos);

internal sealed record ExprStmt(SourcePos Pos, Expr Value) : Stmt(Pos);

internal sealed record DeclStmt(SourcePos Pos, bool IsGlobal, string Name, Expr Value) : Stmt(Pos);

/// <summary><c>name = v</c> or <c>name[index] = v</c>; <see cref="Pos"/> is the target identifier.</summary>
internal sealed record AssignStmt(SourcePos Pos, string Name, Expr? Index, SourcePos BracketPos, Expr Value) : Stmt(Pos);

/// <summary><c>if … then … {elsif … then …} [else …] endif</c> inside a code block.</summary>
internal sealed record IfStmt(SourcePos Pos, Expr[] Conditions, Stmt[][] Bodies, Stmt[]? ElseBody) : Stmt(Pos);

/// <summary>Base of template-layer items.</summary>
internal abstract record TemplateItem(SourcePos Pos);

/// <summary>Plain text; <see cref="Offset"/> is its start in the template text (for E-OUTPUT positions).</summary>
internal sealed record TextItem(SourcePos Pos, string Text, int Offset) : TemplateItem(Pos);

/// <summary>Legacy placeholder <c>[name]</c> / <c>[name[index]]</c>; <see cref="IndexName"/> is set when subscripted (always an
/// identifier).</summary>
internal sealed record PlaceholderItem(SourcePos Pos, string Name, string? IndexName, SourcePos IndexPos) : TemplateItem(Pos);

/// <summary>A code block <c>{program}</c>.</summary>
internal sealed record BlockItem(SourcePos Pos, Stmt[] Body) : TemplateItem(Pos);

internal sealed record CondItem(SourcePos Pos, Expr[] Conditions, TemplateItem[][] Branches, TemplateItem[]? ElseBranch) : TemplateItem(Pos);
