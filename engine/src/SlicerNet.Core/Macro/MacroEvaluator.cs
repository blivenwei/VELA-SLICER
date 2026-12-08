using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SlicerNet.Core.Macro;

/// <summary>
/// Writable-variable record of one successful evaluation (input of the read-back). For a vector, <see cref="AssignedElements"/> marks
/// every element assigned at least once;
/// <see cref="ElementLastPos"/> gives the first token of the last statement that assigned each element (the E-STATE position).
/// </summary>
internal sealed record MacroAssignment(
    string Name,
    MacroValue Value,
    IReadOnlyList<bool>? AssignedElements,
    bool WholeAssigned,
    IReadOnlyList<SourcePos> ElementLastPos);

/// <summary>
/// Evaluation result. <see cref="PendingGlobals"/> holds the <c>global</c> definitions and assignments of a successful evaluation;
/// they are NOT yet in
/// <see cref="MacroJobState"/>: the caller commits them with <see cref="MacroEvaluator.CommitGlobals"/> only after the read-back
/// succeeded (an error, E-STATE included, commits nothing).
/// </summary>
internal sealed record MacroEvaluation(string? Text, IReadOnlyList<MacroAssignment> Assignments, CommandScan? Scan, MacroDiagnostic? Diagnostic)
{
    public bool IsSuccess => Diagnostic is null;

    public IReadOnlyList<KeyValuePair<string, MacroValue>> PendingGlobals { get; init; } = [];

    /// <summary>规范化之前的展开文本为空或以换行结尾（<see cref="MacroResult.RawEndsWithBreak"/>）。</summary>
    public bool RawEndsWithBreak { get; init; }
}

/// <summary>Tree-walking evaluator: the first error only, raised internally as <see cref="MacroError"/> and returned as a diagnostic.</summary>
public static class MacroEvaluator
{
    private static bool PointAvailable(InsertionPoint p) => p is InsertionPoint.MachineStart or InsertionPoint.MachineEnd
        or InsertionPoint.BeforeLayerChange or InsertionPoint.LayerChange or InsertionPoint.FilamentStart or InsertionPoint.FilamentEnd
        or InsertionPoint.ChangeFilament or InsertionPoint.TimeLapse or InsertionPoint.FileStart or InsertionPoint.ChangeExtrusionRole
        or InsertionPoint.MachinePause or InsertionPoint.TemplateCustom // 逐层自定义 G-code
        or InsertionPoint.PrintingByObject;

    /// <summary>
    /// Evaluates a template for the writer: binds configuration, injection, state and job, evaluates, runs the tool-change check, then
    /// reads the writable state back (E-STATE).
    /// Template errors come back as a diagnostic, never as an exception. Writer programming errors throw <see
    /// cref="ArgumentException"/> / <see cref="InvalidOperationException"/> (exit 70).
    /// </summary>
    public static MacroOutcome Evaluate(MacroTemplate template, MacroCall call, MacroConfigScope config, MacroJobState job)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(job);
        if (!PointAvailable(call.Point))
        {
            return new MacroOutcome(null, NotAvailable(template.Name));
        }

        CheckCall(call, config);
        var scope = new MacroCallScope(config, call, job);
        MacroEvaluation e = EvaluateCore(template, scope, job, call.Point);
        if (e.Diagnostic is { } d)
        {
            return new MacroOutcome(null, d);
        }

        MacroStateOut state;
        try
        {
            state = MacroReadBack.Read(e.Assignments, call.State, call.Point == InsertionPoint.ChangeFilament);
        }
        catch (MacroError err)
        {
            return new MacroOutcome(null, err.ToDiagnostic(template.Name, template.Map)); // E-STATE: nothing committed
        }

        CommitGlobals(job, e);
        return new MacroOutcome(new MacroResult(e.Text!, state, e.Scan!) { RawEndsWithBreak = e.RawEndsWithBreak }, null);
    }

    /// <summary>Writes the pending <c>global</c> values into <paramref name="job"/>. Call it once, after the read-back succeeded.</summary>
    internal static void CommitGlobals(MacroJobState job, MacroEvaluation evaluation)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(evaluation);
        if (!evaluation.IsSuccess)
        {
            throw new InvalidOperationException("a failed evaluation has no globals to commit");
        }

        foreach (KeyValuePair<string, MacroValue> kv in evaluation.PendingGlobals)
        {
            job.Globals[kv.Key] = kv.Value;
        }
    }

    private static void CheckCall(MacroCall call, MacroConfigScope config)
    {
        int n = config.FilamentCount;
        if (!config.TemplateMode)
        {
            throw new ArgumentException("templates need MacroConfigScope.ForTemplates", nameof(config));
        }

        if (call.Injection.Point != call.Point)
        {
            throw new ArgumentException("the injection was built for " + call.Injection.Point.ToString() + ", the call is " + call.Point.ToString(), nameof(call));
        }

        if (call.CurrentFilament < 0 || call.CurrentFilament >= n)
        {
            throw new ArgumentException("CurrentFilament is not a logical filament of this job", nameof(call));
        }

        if (call.State.ERetractedNm.Count != n)
        {
            throw new ArgumentException("the E state vectors need N elements", nameof(call));
        }

        foreach (string name in new[] { "initial_extruder", "previous_extruder", "next_extruder", "filament_extruder_id" })
        {
            if (call.Injection.TryGet(name, out MacroValue v) && (v.IntValue < 0 || v.IntValue >= n))
            {
                throw new ArgumentException("'" + name + "' is not a logical filament of this job", nameof(call));
            }
        }

        if (call.Injection.TryGet("is_extruder_used", out MacroValue used) && used.Length != n)
        {
            throw new ArgumentException("'is_extruder_used' needs N elements", nameof(call));
        }

        if (call.Point == InsertionPoint.ChangeFilament && call.Injection.TryGet("previous_extruder", out MacroValue previous)
            && previous.IntValue != call.CurrentFilament)
        {
            throw new ArgumentException("in change_filament_gcode CurrentFilament must equal previous_extruder (table 3-3)", nameof(call));
        }
    }

    internal static MacroDiagnostic NotAvailable(string templateName) =>
        new(MacroCodes.NotAvailable, templateName, 1, 1, "template evaluation is not available in this build (ADR-020 phase 2)", string.Empty)
        {
            Kind = MacroFailureKind.Unsupported,
        };

    /// <summary>Evaluates <paramref name="template"/> in <paramref name="scope"/>. Global variables are NOT committed (see <see
    /// cref="MacroEvaluation.PendingGlobals"/>); the occurrence counter of the template name advances on every call.</summary>
    /// <param name="point">Insertion point; when null it is inferred from the template name (only <c>change_filament_gcode</c> matters).</param>
    /// <param name="toolchangeCheck">TEST-ONLY switch for the MAC-S29/S30 fixtures; production callers never pass it.</param>
    internal static MacroEvaluation EvaluateCore(MacroTemplate template, IMacroScope scope, MacroJobState job, InsertionPoint? point = null, bool toolchangeCheck = true)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(job);
        if (template.IsCondition)
        {
            throw new ArgumentException("a condition must be evaluated with MacroCondition", nameof(template));
        }

        ulong k = job.NextOccurrence(template.Name);
        var run = new Run(template, scope, job, conditionMode: false, job.RandomSeed, k);
        try
        {
            run.ExecuteItems(template.Items);
            string raw = run.Output.ToString();
            string text = TemplateOutput.Normalize(raw);
            bool changeFilament = point is { } p ? p == InsertionPoint.ChangeFilament : template.Name == "change_filament_gcode";
            if (toolchangeCheck && run.CheckToolChange(raw, text, changeFilament) is { } toolError)
            {
                return new MacroEvaluation(null, [], null, toolError);
            }

            return new MacroEvaluation(text, run.Assignments(), CommandScan.Of(text), null)
            {
                PendingGlobals = run.PendingGlobals(),
                RawEndsWithBreak = raw.Length == 0 || raw[^1] is '\n' or '\r',
            };
        }
        catch (MacroError e)
        {
            return new MacroEvaluation(null, [], null, e.ToDiagnostic(template.Name, template.Map));
        }
    }

    internal static (bool Value, MacroDiagnostic? Diagnostic) EvaluateCondition(MacroTemplate condition, IMacroScope scope, ulong randomSeed)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(scope);
        if (!condition.IsCondition)
        {
            throw new ArgumentException("not a condition", nameof(condition));
        }

        if (condition.Condition is null)
        {
            return (true, null); // empty string = no condition
        }

        var run = new Run(condition, scope, job: null, conditionMode: true, randomSeed, 0);
        try
        {
            return (run.Condition(condition.Condition, condition.Condition.Pos), null);
        }
        catch (MacroError e)
        {
            return (false, e.ToDiagnostic(condition.Name, condition.Map));
        }
    }

    /// <summary>State of one evaluation.</summary>
    private sealed class Run
    {
        private const string CurrentExtruder = "current_extruder";
        private const string CurrentHead = "current_head";

        private readonly MacroTemplate template;
        private readonly IMacroScope scope;
        private readonly MacroJobState? job;
        private readonly bool conditionMode;
        private readonly ulong seed;
        private readonly ulong occurrence;
        private readonly Dictionary<string, MacroValue> locals = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, MacroValue> pendingGlobals = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, Write> writes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CompiledPattern> localPatterns = new(StringComparer.Ordinal);
        private readonly List<Fragment> fragments = [];
        private ulong randomCalls;
        private int depth;

        /// <summary>Where a piece of the raw output came from: a code block/placeholder position, or plain text at an offset.</summary>
        private readonly record struct Fragment(int RawStart, SourcePos? Pos, int TextOffset);

        public Run(MacroTemplate template, IMacroScope scope, MacroJobState? job, bool conditionMode, ulong seed, ulong occurrence)
        {
            this.template = template;
            this.scope = scope;
            this.job = job;
            this.conditionMode = conditionMode;
            this.seed = seed;
            this.occurrence = occurrence;
        }

        public StringBuilder Output { get; } = new();

        private sealed class Write
        {
            public Write(MacroValue value, MacroSubscriptClass cls)
            {
                Value = value;
                Class = cls;
                int n = value.Kind == MacroValueKind.Vector ? value.Length : 1;
                Assigned = new bool[n];
                LastPos = new SourcePos[n];
            }

            public MacroValue Value { get; set; }

            public MacroSubscriptClass Class { get; }

            public bool[] Assigned { get; set; }

            public SourcePos[] LastPos { get; set; }

            public bool Whole { get; set; }
        }

        // ---- results ----

        private SourcePos SourceOf(int rawOffset)
        {
            int lo = 0;
            int hi = fragments.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (fragments[mid].RawStart <= rawOffset)
                {
                    lo = mid;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            Fragment f = fragments[lo];
            return f.Pos ?? template.Map.PosOf(f.TextOffset + (rawOffset - f.RawStart));
        }

        private int? IntVariable(string name) =>
            scope.TryLookup(name, out MacroBinding b) && b.Availability == MacroAvailability.Available && b.Value.Kind == MacroValueKind.Int
                ? (int)Math.Clamp(b.Value.IntValue, int.MinValue, int.MaxValue)
                : null;

        /// <summary>
        /// Tool-change check, after the E-OUTPUT checks and before read-back. In change_filament_gcode a non-empty text needs at least
        /// one qualifying line for <c>next_extruder</c>
        /// and every T-class word must be one; elsewhere every T-class word must qualify for <c>current_extruder</c>. Position: the
        /// first non-qualifying word, or line 1 column 1.
        /// </summary>
        public MacroDiagnostic? CheckToolChange(string raw, string normalized, bool changeFilament)
        {
            if (normalized.Length == 0)
            {
                return null; // empty: the writer writes T{n}, without a warning, as the original does
            }

            int? current = scope.CurrentFilament;
            int? previous = changeFilament ? IntVariable("previous_extruder") : null;
            int? next = changeFilament ? IntVariable("next_extruder") : null;
            int? target = changeFilament ? next : current;
            string targetName = changeFilament ? "next_extruder" : "current_extruder";
            CommandScan rawScan = CommandScan.Of(raw);
            foreach (ToolLine line in rawScan.ToolLines)
            {
                if (target is int m && line.IsQualifyingFor(m))
                {
                    continue;
                }

                string word = raw.Substring(line.Offset, 1 + line.NumberText.Length);
                return ToolDiagnostic(SourceOf(line.Offset), string.Create(CultureInfo.InvariantCulture,
                    $"'{word}' is not a qualifying tool change to {targetName} {Describe(target)}"), previous, next, current);
            }

            // 换料模板展开后一个 T 类命令词都没有：不报错，写出器照原版在模板之后补写 T{next_extruder}。写了别的号、T02、带 A0 的照旧报错。
            return null;
        }

        private static string Describe(int? n) => n?.ToString(CultureInfo.InvariantCulture) ?? "(not available)";

        private MacroDiagnostic ToolDiagnostic(SourcePos pos, string message, int? previous, int? next, int? current) =>
            new MacroError(MacroCodes.Toolchange, pos, message, MacroFailureKind.Toolchange).ToDiagnostic(template.Name, template.Map) with
            {
                PreviousExtruder = previous,
                NextExtruder = next,
                CurrentExtruder = current,
            };

        public KeyValuePair<string, MacroValue>[] PendingGlobals() => [.. pendingGlobals];

        public List<MacroAssignment> Assignments()
        {
            var list = new List<MacroAssignment>(writes.Count);
            foreach (KeyValuePair<string, Write> kv in writes)
            {
                Write w = kv.Value;
                bool vector = w.Value.Kind == MacroValueKind.Vector;
                list.Add(new MacroAssignment(kv.Key, w.Value, vector ? w.Assigned : null, w.Whole, w.LastPos));
            }

            return list;
        }

        // ---- template layer ----

        public void ExecuteItems(TemplateItem[] items)
        {
            foreach (TemplateItem item in items)
            {
                switch (item)
                {
                    case TextItem t:
                        AppendText(t);
                        break;
                    case PlaceholderItem p:
                        Placeholder(p);
                        break;
                    case BlockItem b:
                        ExecuteStatements(b.Body, b.Pos);
                        break;
                    case CondItem c:
                        {
                            bool done = false;
                            for (int i = 0; i < c.Conditions.Length && !done; i++)
                            {
                                if (Condition(c.Conditions[i], c.Conditions[i].Pos))
                                {
                                    Enter(c.Pos);
                                    ExecuteItems(c.Branches[i]);
                                    depth--;
                                    done = true;
                                }
                            }

                            if (!done && c.ElseBranch is not null)
                            {
                                Enter(c.Pos);
                                ExecuteItems(c.ElseBranch);
                                depth--;
                            }

                            break;
                        }
                }
            }
        }

        private void Enter(SourcePos pos)
        {
            if (++depth > MacroParser.MaxDepth)
            {
                throw new MacroError(MacroCodes.Syntax, pos, "nesting too deep");
            }
        }

        private void AppendText(TextItem t)
        {
            int bad = TemplateOutput.FindForbidden(t.Text);
            if (bad >= 0)
            {
                throw new MacroError(MacroCodes.Output, template.Map.PosOf(t.Offset + bad), TemplateOutput.Describe(t.Text, bad));
            }

            fragments.Add(new Fragment(Output.Length, null, t.Offset));
            Output.Append(t.Text);
        }

        private void AppendFragment(string s, SourcePos pos)
        {
            int bad = TemplateOutput.FindForbidden(s);
            if (bad >= 0)
            {
                throw new MacroError(MacroCodes.Output, pos, TemplateOutput.Describe(s, bad));
            }

            fragments.Add(new Fragment(Output.Length, pos, 0));
            Output.Append(s);
        }

        private void Placeholder(PlaceholderItem p)
        {
            if (p.IndexName is null && !Resolves(p.Name) && LegacyIndexed(p))
            {
                return;
            }

            // An undefined name is E-UNKNOWN-VAR as in code (the original fails with "Variable does not exist").
            Read(p.Name, p.Pos, out MacroValue value, out MacroSubscriptClass cls);

            MacroValue scalar;
            if (p.IndexName is null)
            {
                scalar = Scalarize(p.Name, value, cls, p.Pos);
            }
            else
            {
                MacroValue iv = ReadScalarVariable(p.IndexName, p.IndexPos);
                long index = RequireIndex(iv, p.Pos);
                scalar = Element(p.Name, value, index, p.Pos, p.Pos);
            }

            string text = scalar.PlaceholderText ?? MacroOps.PlaceholderText(RejectNil(scalar, p.Pos), p.Pos);
            AppendFragment(text, p.Pos);
        }

        /// <summary>Whether <paramref name="name"/> resolves to a variable here (the original's <c>resolve_symbol</c> is not null).</summary>
        private bool Resolves(string name)
        {
            if (locals.ContainsKey(name) || TryGlobal(name, out _) || writes.ContainsKey(name))
            {
                return true;
            }

            if (!conditionMode && scope.CurrentFilament is int && name is CurrentExtruder or CurrentHead)
            {
                return true;
            }

            return scope.TryLookup(name, out MacroBinding b) && b.Availability != MacroAvailability.NotAtThisPoint;
        }

        /// <summary>
        /// 旧式占位符 <c>[名称_N]</c> 的向量下标写法（照 OrcaSlicer legacy_variable_expansion）：整名找不到时取最后一个 <c>_</c> 之前为变量名；找得到时按向量取第 N 个元素
        /// （N 按 strtol 读；空串读为 0；越界取第 0 个），标量报 E-TYPE，空向量报 E-INDEX，nil 元素报 E-TYPE。前缀也找不到时返回 false，由调用方报 E-UNKNOWN-VAR。
        /// </summary>
        private bool LegacyIndexed(PlaceholderItem p)
        {
            int cut = p.Name.LastIndexOf('_');
            if (cut < 0 || !Resolves(p.Name[..cut]))
            {
                return false;
            }

            string baseName = p.Name[..cut];
            Read(baseName, p.Pos, out MacroValue value, out MacroSubscriptClass _);
            if (value.Kind != MacroValueKind.Vector)
            {
                throw new MacroError(MacroCodes.Type, p.Pos, "Trying to index a scalar variable");
            }

            string digits = p.Name[(cut + 1)..];
            long index = 0;
            foreach (char c in digits)
            {
                if (c is < '0' or > '9')
                {
                    throw new MacroError(MacroCodes.Type, p.Pos, "Invalid vector index");
                }

                index = Math.Min((index * 10) + (c - '0'), int.MaxValue);   // strtol 溢出取上限；越界随后取第 0 个
            }

            if (value.Length == 0)
            {
                throw new MacroError(MacroCodes.Index, p.Pos, "Indexing an empty vector variable");
            }

            MacroValue e = value.Elements[index < value.Length ? (int)index : 0];
            if (e.Kind == MacroValueKind.Nil)
            {
                throw new MacroError(MacroCodes.Type, p.Pos, "Trying to reference an undefined (nil) element of vector of optional values");
            }

            if (e.Kind == MacroValueKind.Unknown)
            {
                throw new MacroError(MacroCodes.UnknownPos, p.Pos, "'" + baseName + "' is unknown");
            }

            AppendFragment(e.PlaceholderText ?? MacroOps.PlaceholderText(e, p.Pos), p.Pos);
            return true;
        }

        // ---- statements ----

        private void ExecuteStatements(Stmt[] body, SourcePos blockPos)
        {
            foreach (Stmt s in body)
            {
                switch (s)
                {
                    case ExprStmt e:
                        {
                            MacroValue v = Scalar(e.Value);
                            AppendFragment(MacroOps.ToText(RejectNil(v, e.Value.Pos), e.Value.Pos), blockPos);
                            break;
                        }

                    case DeclStmt d:
                        Declare(d);
                        break;
                    case AssignStmt a:
                        Assign(a);
                        break;
                    case IfStmt f:
                        {
                            Enter(f.Pos);
                            bool done = false;
                            for (int i = 0; i < f.Conditions.Length && !done; i++)
                            {
                                if (Condition(f.Conditions[i], f.Conditions[i].Pos))
                                {
                                    ExecuteStatements(f.Bodies[i], blockPos);
                                    done = true;
                                }
                            }

                            if (!done && f.ElseBody is not null)
                            {
                                ExecuteStatements(f.ElseBody, blockPos);
                            }

                            depth--;
                            break;
                        }
                }
            }
        }

        private static MacroValue Storable(MacroValue v, SourcePos pos) => v.Kind switch
        {
            MacroValueKind.Regex => throw new MacroError(MacroCodes.Type, pos, "a regex cannot be stored in a variable"),
            MacroValueKind.Nil => throw new MacroError(MacroCodes.Type, pos, "nil can only be used with is_nil"),
            _ => v,
        };

        /// <summary>
        /// <c>name = v</c> without a subscript (after OrcaSlicer <c>assignment_statement</c>). The target's current kind decides how
        /// the right side is read: a vector target keeps a vector
        /// right side and refuses a scalar; a scalar target reads the right side where a scalar is required (an unsubscripted float
        /// vector gives its element, as <c>speed_toolchange = travel_speed</c>
        /// in the U1 change template) and keeps its own type (float ← number, int ← number truncated toward zero, string ← any scalar
        /// as text, bool ← bool only). An unknown target takes the right side as it is.
        /// </summary>
        private MacroValue AssignWhole(string name, MacroValue current, Expr value)
        {
            if (current.Kind == MacroValueKind.Vector)
            {
                MacroValue v = Storable(Any(value), value.Pos);
                return v.Kind == MacroValueKind.Vector
                    ? v
                    : throw new MacroError(MacroCodes.Type, value.Pos, "'" + name + "' is a vector: a scalar can only be assigned to one of its elements");
            }

            MacroValue rhs = value is VectorLit list
                ? list.Items.Length == 1
                    ? Scalar(list.Items[0])
                    : throw new MacroError(MacroCodes.Type, value.Pos, "cannot assign a vector value to the scalar variable '" + name + "'")
                : Scalar(value);
            rhs = Storable(rhs, value.Pos);
            switch (current.Kind)
            {
                case MacroValueKind.Float:
                    return rhs.Kind is MacroValueKind.Float or MacroValueKind.Int
                        ? MacroValue.Float(MacroOps.AsDouble(rhs))
                        : throw new MacroError(MacroCodes.Type, value.Pos, "'" + name + "' is a float: the right side is not a numeric expression");
                case MacroValueKind.Int:
                    if (rhs.Kind == MacroValueKind.Int)
                    {
                        return rhs;
                    }

                    if (rhs.Kind == MacroValueKind.Float)
                    {
                        return MacroFunctions.TryIntegralToInt64(Math.Truncate(rhs.FloatValue), out long r)
                            ? MacroValue.Int(r)
                            : throw new MacroError(MacroCodes.Overflow, value.Pos, "'" + name + "' is an int: the right side is outside the 64-bit integer range");
                    }

                    throw new MacroError(MacroCodes.Type, value.Pos, "'" + name + "' is an int: the right side is not a numeric expression");
                case MacroValueKind.String:
                    return MacroValue.String(MacroOps.ToText(rhs, value.Pos));
                case MacroValueKind.Bool:
                    return rhs.Kind == MacroValueKind.Bool
                        ? rhs
                        : throw new MacroError(MacroCodes.Type, value.Pos, "'" + name + "' is a bool: the right side is not a boolean expression");
                default:
                    return rhs;
            }
        }

        private void Declare(DeclStmt d)
        {
            if (d.Name is CurrentExtruder or CurrentHead || scope.IsReservedName(d.Name))
            {
                throw new MacroError(MacroCodes.Redecl, d.Pos,
                    "'" + d.Name + "' is a configuration key or injected variable and cannot be declared " + (d.IsGlobal ? "global" : "local"));
            }

            MacroValue v = Storable(Any(d.Value), d.Value.Pos);
            if (d.IsGlobal)
            {
                // Overwrites an existing global, possibly changing its type; a local of the same name keeps shadowing it.
                pendingGlobals[d.Name] = v;
            }
            else
            {
                locals[d.Name] = v;
            }
        }

        private enum TargetKind
        {
            Local,
            Global,
            Writable,
        }

        private void Assign(AssignStmt a)
        {
            TargetKind kind;
            MacroValue current;
            Write? write = null;
            if (locals.TryGetValue(a.Name, out current))
            {
                kind = TargetKind.Local;
            }
            else if (TryGlobal(a.Name, out current))
            {
                kind = TargetKind.Global;
            }
            else if (!conditionMode && scope.CurrentFilament is not null && a.Name is CurrentExtruder or CurrentHead)
            {
                throw new MacroError(MacroCodes.ReadOnly, a.Pos, "'" + a.Name + "' is read-only");
            }
            else if (writes.TryGetValue(a.Name, out write))
            {
                kind = TargetKind.Writable;
                current = write.Value;
            }
            else if (scope.TryLookup(a.Name, out MacroBinding b))
            {
                if (b.Access == MacroAccess.ReadOnly)
                {
                    throw new MacroError(MacroCodes.ReadOnly, a.Pos, "'" + a.Name + "' is read-only");
                }

                if (b.Availability != MacroAvailability.Available)
                {
                    // a writable name not injected here is undeclared (conservative).
                    throw new MacroError(MacroCodes.Undeclared, a.Pos, "'" + a.Name + "' is not defined at this insertion point");
                }

                kind = TargetKind.Writable;
                current = b.Value;
                write = new Write(b.Value, b.SubscriptClass);
                writes[a.Name] = write;
            }
            else
            {
                throw new MacroError(MacroCodes.Undeclared, a.Pos, "assignment to undeclared variable '" + a.Name + "'");
            }

            MacroValue result;
            if (a.Index is null)
            {
                result = AssignWhole(a.Name, current, a.Value);
                if (write is not null)
                {
                    int n = result.Kind == MacroValueKind.Vector ? result.Length : 1;
                    write.Assigned = new bool[n];
                    write.LastPos = new SourcePos[n];
                    Array.Fill(write.Assigned, true);
                    Array.Fill(write.LastPos, a.Pos);
                    write.Whole = true;
                }
            }
            else
            {
                long index = RequireIndex(Scalar(a.Index), a.BracketPos);
                if (current.Kind != MacroValueKind.Vector)
                {
                    throw new MacroError(MacroCodes.Type, a.BracketPos, "'" + a.Name + "' is a " + current.TypeName + ", not a vector");
                }

                CheckRange(a.Name, current, index, a.BracketPos);
                MacroValue element = Storable(Scalar(a.Value), a.Value.Pos);
                result = current.WithElement((int)index, element);
                if (write is not null)
                {
                    if (write.Assigned.Length != result.Length)
                    {
                        // The vector was previously replaced by a scalar or different length; restart the element record.
                        write.Assigned = new bool[result.Length];
                        write.LastPos = new SourcePos[result.Length];
                    }

                    write.Assigned[index] = true;
                    write.LastPos[index] = a.Pos;
                }
            }

            switch (kind)
            {
                case TargetKind.Local:
                    locals[a.Name] = result;
                    break;
                case TargetKind.Global:
                    pendingGlobals[a.Name] = result;
                    break;
                default:
                    write!.Value = result;
                    break;
            }
        }

        // ---- variables ----

        private bool TryGlobal(string name, out MacroValue value)
        {
            if (conditionMode)
            {
                value = default;
                return false;
            }

            return pendingGlobals.TryGetValue(name, out value) || job!.Globals.TryGetValue(name, out value);
        }

        /// <summary>Name lookup: local, global, synthesised <c>current_extruder</c>/<c>current_head</c>, writable overlay, scope. An
        /// undefined name is E-UNKNOWN-VAR, in code and in a legacy placeholder alike.</summary>
        private void Read(string name, SourcePos pos, out MacroValue value, out MacroSubscriptClass cls)
        {
            cls = MacroSubscriptClass.Other;
            if (locals.TryGetValue(name, out value) || TryGlobal(name, out value))
            {
                return;
            }

            int? current = conditionMode ? null : scope.CurrentFilament;
            if (current is int f && name is CurrentExtruder or CurrentHead)
            {
                value = MacroValue.Int(name == CurrentExtruder ? f : scope.HeadOfFilament(f));
                return;
            }

            if (writes.TryGetValue(name, out Write? w))
            {
                value = w.Value;
                cls = w.Class;
                return;
            }

            if (scope.TryLookup(name, out MacroBinding b))
            {
                switch (b.Availability)
                {
                    case MacroAvailability.Available:
                        value = b.Value;
                        cls = b.SubscriptClass;
                        return;
                    case MacroAvailability.Unsupported:
                        throw new MacroError(b.UnsupportedReason ?? MacroCodes.UnsupportedVar, pos,
                            "'" + name + "' is not provided by this engine version", MacroFailureKind.Unsupported);
                    default:
                        throw new MacroError(MacroCodes.UnknownVar, pos, "unknown variable '" + name + "' (not available at this insertion point)");
                }
            }

            throw new MacroError(MacroCodes.UnknownVar, pos, "unknown variable '" + name + "'");
        }

        private MacroValue ReadScalarVariable(string name, SourcePos pos)
        {
            Read(name, pos, out MacroValue v, out MacroSubscriptClass cls);
            if (v.Kind == MacroValueKind.Vector && (locals.ContainsKey(name) || TryGlobal(name, out _)))
            {
                return VariableVectorElement(name, v, pos);
            }

            return Scalarize(name, v, cls, pos);
        }

        /// <summary>
        /// A local or global vector where a scalar is required (after OrcaSlicer <c>vector_element_to_expr</c> without an index): a
        /// float vector (at least one float element) gives the element
        /// of the current filament, the first element when the vector is shorter (or there is no current filament), as a float;
        /// integer, string and bool vectors are E-TYPE.
        /// </summary>
        private MacroValue VariableVectorElement(string name, MacroValue v, SourcePos pos)
        {
            bool anyFloat = false;
            foreach (MacroValue e in v.Elements)
            {
                if (e.Kind == MacroValueKind.Unknown)
                {
                    throw new MacroError(MacroCodes.UnknownPos, pos, "'" + name + "' still contains unknown elements and cannot be taken as a whole");
                }

                if (e.Kind is not (MacroValueKind.Int or MacroValueKind.Float))
                {
                    throw new MacroError(MacroCodes.Type, pos, "vector '" + name + "' used without a subscript where a scalar is required");
                }

                anyFloat |= e.Kind == MacroValueKind.Float;
            }

            // 下标取当前耗材号：模板环境中按头类键已改按逻辑耗材号下标，其副本与原版按头号取同一元素；
            // filament_map 恒等（U1 缺省）时字面量向量也与原版相同，非恒等时字面量可能不同。
            if (!anyFloat)
            {
                throw new MacroError(MacroCodes.Type, pos, "vector '" + name + "' used without a subscript where a scalar is required");
            }

            int? cur = conditionMode ? null : scope.CurrentFilament;
            int index = cur is int f && f < v.Length ? f : 0;
            return MacroValue.Float(MacroOps.AsDouble(v.Elements[index]));
        }

        private MacroValue Scalarize(string name, MacroValue v, MacroSubscriptClass cls, SourcePos pos)
        {
            if (v.Kind == MacroValueKind.Unknown)
            {
                throw new MacroError(MacroCodes.UnknownPos, pos, "'" + name + "' is unknown");
            }

            if (v.Kind != MacroValueKind.Vector)
            {
                return v;
            }

            long index;
            switch (cls)
            {
                case MacroSubscriptClass.PerFilament:
                    {
                        int? cur = conditionMode ? null : scope.CurrentFilament;
                        index = cur is int f && f < v.Length ? f : 0;
                        break;
                    }

                case MacroSubscriptClass.MachineLimits:
                    {
                        int? cur = conditionMode ? null : scope.CurrentFilament;
                        index = cur is int f ? 2L * scope.HeadOfFilament(f) : 0;
                        break;
                    }

                case MacroSubscriptClass.SetIndexed:
                    index = 0;
                    break;
                default:
                    RejectUnknownWhole(name, v, pos);
                    throw new MacroError(MacroCodes.Type, pos, "vector '" + name + "' used without a subscript where a scalar is required");
            }

            MacroValue e = Element(name, v, index, pos, pos);
            return e.Kind == MacroValueKind.Nil
                ? throw new MacroError(MacroCodes.Type, pos, "nil element of '" + name + "' can only be used with is_nil")
                : e;
        }

        private static long RequireIndex(MacroValue v, SourcePos bracketPos) => v.Kind switch
        {
            MacroValueKind.Int => v.IntValue,
            MacroValueKind.Regex => throw new MacroError(MacroCodes.Type, bracketPos, "a regex cannot be an index"),
            _ => throw new MacroError(MacroCodes.Index, bracketPos, "index must be an integer, got " + v.TypeName),
        };

        private static void CheckRange(string name, MacroValue vector, long index, SourcePos bracketPos)
        {
            if (index < 0 || index >= vector.Length)
            {
                throw new MacroError(MacroCodes.Index, bracketPos, string.Create(CultureInfo.InvariantCulture,
                    $"index {index} out of range for '{name}' (size {vector.Length})"));
            }
        }

        private static MacroValue Element(string name, MacroValue vector, long index, SourcePos bracketPos, SourcePos namePos)
        {
            if (vector.Kind != MacroValueKind.Vector)
            {
                throw new MacroError(MacroCodes.Type, bracketPos, "'" + name + "' is a " + vector.TypeName + " and cannot be subscripted");
            }

            CheckRange(name, vector, index, bracketPos);
            MacroValue e = vector.Elements[(int)index];
            return e.Kind == MacroValueKind.Unknown
                ? throw new MacroError(MacroCodes.UnknownPos, namePos, string.Create(CultureInfo.InvariantCulture, $"'{name}[{index}]' is unknown"))
                : e;
        }

        /// <summary>A value taken as a whole must not contain unknown elements (E-UNKNOWN-POS); <c>size</c>/<c>empty</c> bypass this.</summary>
        private static void RejectUnknownWhole(string name, MacroValue value, SourcePos pos)
        {
            if (value.Kind == MacroValueKind.Unknown)
            {
                throw new MacroError(MacroCodes.UnknownPos, pos, "'" + name + "' is unknown");
            }

            if (value.Kind == MacroValueKind.Vector)
            {
                foreach (MacroValue e in value.Elements)
                {
                    if (e.Kind == MacroValueKind.Unknown)
                    {
                        throw new MacroError(MacroCodes.UnknownPos, pos, "'" + name + "' still contains unknown elements and cannot be taken as a whole");
                    }
                }
            }
        }

        private static MacroValue RejectNil(MacroValue v, SourcePos pos) =>
            v.Kind == MacroValueKind.Nil ? throw new MacroError(MacroCodes.Type, pos, "nil can only be used with is_nil") : v;

        // ---- expressions ----

        public bool Condition(Expr e, SourcePos errPos) => MacroOps.Truth(Scalar(e), errPos);

        private MacroValue Scalar(Expr e)
        {
            switch (e)
            {
                case VarRef v:
                    return ReadScalarVariable(v.Name, v.Pos);
                case TernaryExpr t:
                    return Condition(t.Condition, t.Condition.Pos) ? Scalar(t.Then) : Scalar(t.Else);
                default:
                    MacroValue r = Any(e);
                    return r.Kind == MacroValueKind.Vector
                        ? throw new MacroError(MacroCodes.Type, e.Pos, "a vector value cannot be used where a scalar is required")
                        : r;
            }
        }

        private MacroValue Any(Expr e)
        {
            Enter(e.Pos);
            MacroValue r = AnyCore(e);
            depth--;
            return r;
        }

        private MacroValue AnyCore(Expr e)
        {
            switch (e)
            {
                case IntLit i:
                    return MacroValue.Int(i.Value);
                case FloatLit f:
                    return MacroValue.Float(f.Value);
                case StringLit s:
                    return MacroValue.String(s.Value);
                case BoolLit b:
                    return MacroValue.Bool(b.Value);
                case RegexLit r:
                    return MacroValue.Regex(r.Compiled);
                case VarRef v:
                    {
                        Read(v.Name, v.Pos, out MacroValue value, out _);
                        RejectUnknownWhole(v.Name, value, v.Pos);
                        return value;
                    }

                case IndexRef r:
                    {
                        Read(r.Name, r.Pos, out MacroValue value, out _);
                        long index = RequireIndex(Scalar(r.Index), r.BracketPos);
                        return Element(r.Name, value, index, r.BracketPos, r.Pos);
                    }

                case CallExpr c:
                    return Call(c);
                case UnaryExpr u:
                    return Unary(u);
                case BinaryExpr b:
                    {
                        MacroValue left = Scalar(b.Left);
                        MacroValue right = Scalar(b.Right);
                        return b.Op is BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div or BinaryOp.Mod
                            ? MacroOps.Arithmetic(b.Op, left, right, b.OpPos)
                            : MacroValue.Bool(MacroOps.Compare(b.Op, left, right, b.OpPos));
                    }

                case LogicalExpr l:
                    {
                        bool left = Condition(l.Left, l.OpPos);
                        if (l.IsAnd ? !left : left)
                        {
                            return MacroValue.Bool(left);
                        }

                        return MacroValue.Bool(Condition(l.Right, l.OpPos));
                    }

                case MatchExpr m:
                    {
                        MacroValue subject = Scalar(m.Subject);
                        if (subject.Kind != MacroValueKind.String)
                        {
                            throw new MacroError(MacroCodes.Type, m.OpPos, "left side of '" + (m.Negate ? "!~" : "=~") + "' must be a string, got " + subject.TypeName);
                        }

                        MacroValue pattern = Any(m.Pattern);
                        bool matched = MacroRegex.IsMatch(pattern.RegexValue, subject.StringValue);
                        return MacroValue.Bool(matched != m.Negate);
                    }

                case TernaryExpr t:
                    return Condition(t.Condition, t.Condition.Pos) ? Any(t.Then) : Any(t.Else);
                case VectorLit vl:
                    {
                        var items = new MacroValue[vl.Items.Length];
                        for (int i = 0; i < items.Length; i++)
                        {
                            MacroValue item = Scalar(vl.Items[i]);
                            if (item.Kind is MacroValueKind.Regex or MacroValueKind.Nil)
                            {
                                throw new MacroError(MacroCodes.Type, vl.Items[i].Pos, "a " + item.TypeName + " cannot be a vector element");
                            }

                            items[i] = item;
                        }

                        return MacroValue.VectorOwned(items);
                    }

                default:
                    throw new InvalidOperationException("unhandled node " + e.GetType().Name);
            }
        }

        private MacroValue Unary(UnaryExpr u)
        {
            switch (u.Op)
            {
                case UnaryOp.Not:
                    return MacroValue.Bool(!Condition(u.Operand, u.Pos));
                case UnaryOp.Tilde:
                    {
                        MacroValue s = Scalar(u.Operand);
                        if (s.Kind != MacroValueKind.String)
                        {
                            throw new MacroError(MacroCodes.Type, u.Pos, "'~' needs a string, got " + s.TypeName);
                        }

                        CompiledPattern p = GetPattern(s.StringValue);
                        return p.Check == RegexCheck.Ok
                            ? MacroValue.Regex(p.Regex!)
                            : throw new MacroError(MacroCodes.Regex, u.Pos, "invalid regex '" + s.StringValue + "': " + p.Error);
                    }

                default:
                    return MacroOps.Negate(Scalar(u.Operand), u.Pos, u.Op == UnaryOp.Negate);
            }
        }

        /// <summary><c>~s</c> compile cache: in the job state on the writer path, per evaluation otherwise.</summary>
        private CompiledPattern GetPattern(string pattern)
        {
            if (job is not null)
            {
                return job.GetPattern(pattern);
            }

            if (!localPatterns.TryGetValue(pattern, out CompiledPattern p))
            {
                p = CompiledPattern.Compile(pattern);
                localPatterns[pattern] = p;
            }

            return p;
        }

        // ---- functions ----

        private static MacroError ArgError(CallExpr c, string message) => new(MacroCodes.Arg, c.Pos, c.Name + ": " + message);

        private MacroValue ScalarArg(CallExpr c, int i)
        {
            MacroValue v = Scalar(c.Args[i]);
            return v.Kind == MacroValueKind.Regex
                ? throw new MacroError(MacroCodes.Type, c.Pos, c.Name + ": a regex is not allowed as argument " + (i + 1).ToString(CultureInfo.InvariantCulture))
                : v;
        }

        private MacroValue Numeric(CallExpr c, int i)
        {
            MacroValue v = ScalarArg(c, i);
            return v.IsNumeric ? v : throw ArgError(c, "argument " + (i + 1).ToString(CultureInfo.InvariantCulture) + " must be a number, got " + v.TypeName);
        }

        private MacroValue Call(CallExpr c)
        {
            switch (c.Function.Id)
            {
                case MacroFunctionId.Min:
                case MacroFunctionId.Max:
                    {
                        MacroValue best = Numeric(c, 0);
                        bool allInt = best.Kind == MacroValueKind.Int;
                        for (int i = 1; i < c.Args.Length; i++)
                        {
                            MacroValue v = Numeric(c, i);
                            allInt &= v.Kind == MacroValueKind.Int;
                            int cmp = MacroOps.CompareNumbers(v, best);
                            if (c.Function.Id == MacroFunctionId.Min ? cmp < 0 : cmp > 0)
                            {
                                best = v;
                            }
                        }

                        return allInt ? best : MacroValue.Float(MacroOps.AsDouble(best));
                    }

                case MacroFunctionId.Int:
                case MacroFunctionId.Round:
                case MacroFunctionId.Floor:
                case MacroFunctionId.Ceil:
                    {
                        MacroValue x = Numeric(c, 0);
                        if (x.Kind == MacroValueKind.Int)
                        {
                            return x;
                        }

                        double d = x.FloatValue;
                        bool ok;
                        long r;
                        if (c.Function.Id == MacroFunctionId.Round)
                        {
                            ok = MacroFunctions.TryRound(d, out r);
                        }
                        else
                        {
                            double integral = c.Function.Id switch
                            {
                                MacroFunctionId.Int => Math.Truncate(d),
                                MacroFunctionId.Floor => Math.Floor(d),
                                _ => Math.Ceiling(d),
                            };
                            ok = MacroFunctions.TryIntegralToInt64(integral, out r);
                        }

                        return ok ? MacroValue.Int(r) : throw new MacroError(MacroCodes.Overflow, c.Pos, c.Name + ": result is outside the 64-bit integer range");
                    }

                case MacroFunctionId.Digits:
                case MacroFunctionId.ZDigits:
                    {
                        MacroValue x = Numeric(c, 0);
                        int w = IntArg(c, 1, 255, "width");
                        int d = c.Args.Length > 2 ? IntArg(c, 2, 20, "decimals") : 0;
                        return MacroValue.String(MacroFunctions.FormatDigits(x, w, d, c.Function.Id == MacroFunctionId.ZDigits));
                    }

                case MacroFunctionId.InterpolateTable:
                    return InterpolateTable(c);
                case MacroFunctionId.OneOf:
                    {
                        MacroValue v = ScalarArg(c, 0);
                        if (v.Kind != MacroValueKind.String)
                        {
                            throw ArgError(c, "argument 1 must be a string, got " + v.TypeName);
                        }

                        for (int i = 1; i < c.Args.Length; i++)
                        {
                            MacroValue p = Scalar(c.Args[i]);
                            bool hit = p.Kind switch
                            {
                                MacroValueKind.String => string.Equals(p.StringValue, v.StringValue, StringComparison.Ordinal),
                                MacroValueKind.Regex => MacroRegex.IsMatch(p.RegexValue, v.StringValue),
                                _ => throw ArgError(c, "argument " + (i + 1).ToString(CultureInfo.InvariantCulture) + " must be a string or a regex, got " + p.TypeName),
                            };
                            if (hit)
                            {
                                return MacroValue.True;
                            }
                        }

                        return MacroValue.False;
                    }

                case MacroFunctionId.Size:
                case MacroFunctionId.Empty:
                    {
                        MacroValue v;
                        if (c.Args[0] is VarRef bare)
                        {
                            Read(bare.Name, bare.Pos, out v, out _); // size/empty take no element values
                        }
                        else
                        {
                            v = Any(c.Args[0]);
                        }

                        if (v.Kind == MacroValueKind.Regex)
                        {
                            throw new MacroError(MacroCodes.Type, c.Pos, c.Name + ": a regex is not allowed here");
                        }

                        if (v.Kind == MacroValueKind.Vector)
                        {
                            return c.Function.Id == MacroFunctionId.Size ? MacroValue.Int(v.Length) : MacroValue.Bool(v.Length == 0);
                        }

                        if (c.Function.Id == MacroFunctionId.Empty && v.Kind == MacroValueKind.String)
                        {
                            return MacroValue.Bool(v.StringValue.Length == 0);
                        }

                        throw ArgError(c, "argument must be a vector" + (c.Function.Id == MacroFunctionId.Empty ? " or a string" : string.Empty) + ", got " + v.TypeName);
                    }

                case MacroFunctionId.IsNil:
                    {
                        if (c.Args[0] is not IndexRef)
                        {
                            throw ArgError(c, "argument must be a subscripted vector element");
                        }

                        return MacroValue.Bool(Any(c.Args[0]).Kind == MacroValueKind.Nil);
                    }

                case MacroFunctionId.Random:
                    return Random(c);
                default:
                    // regex_replace: in the function table, not provided by this version; executed (P2 bypassed) it is E-ARG.
                    // An ordinary error (CLI exit 5, Worker MACRO_EVAL); P2 still reports MACRO_UNSUPPORTED_FUNC statically.
                    throw new MacroError(MacroCodes.Arg, c.Pos, "function '" + c.Name + "' is not provided");
            }
        }

        private int IntArg(CallExpr c, int i, int max, string what)
        {
            MacroValue v = ScalarArg(c, i);
            if (v.Kind != MacroValueKind.Int)
            {
                throw ArgError(c, what + " must be an integer, got " + v.TypeName);
            }

            if (v.IntValue < 0 || v.IntValue > max)
            {
                throw ArgError(c, string.Create(CultureInfo.InvariantCulture, $"{what} must be in [0, {max}], got {v.IntValue}"));
            }

            return (int)v.IntValue;
        }

        private MacroValue InterpolateTable(CallExpr c)
        {
            double x = MacroOps.AsDouble(Numeric(c, 0));
            int n = c.Args.Length - 1;
            var xs = new double[n];
            var ys = new double[n];
            for (int i = 0; i < n; i++)
            {
                MacroValue pair = Any(c.Args[i + 1]);
                if (pair.Kind != MacroValueKind.Vector || pair.Length != 2 || !pair.Elements[0].IsNumeric || !pair.Elements[1].IsNumeric)
                {
                    throw ArgError(c, "argument " + (i + 2).ToString(CultureInfo.InvariantCulture) + " must be a pair of numbers");
                }

                xs[i] = MacroOps.AsDouble(pair.Elements[0]);
                ys[i] = MacroOps.AsDouble(pair.Elements[1]);
                if (i > 0 && !(xs[i] > xs[i - 1]))
                {
                    throw ArgError(c, "x values must be strictly increasing");
                }
            }

            if (x <= xs[0])
            {
                return MacroValue.Float(ys[0]);
            }

            if (x >= xs[n - 1])
            {
                return MacroValue.Float(ys[n - 1]);
            }

            int k = 0;
            while (!(x < xs[k + 1]))
            {
                k++;
            }

            // Each intermediate is checked for finiteness.
            double dy = MacroOps.CheckFinite(ys[k + 1] - ys[k], c.Pos, c.Name);
            double dx = MacroOps.CheckFinite(xs[k + 1] - xs[k], c.Pos, c.Name);
            double t = MacroOps.CheckFinite(x - xs[k], c.Pos, c.Name);
            double r = MacroOps.CheckFinite(ys[k] + MacroOps.CheckFinite(MacroOps.CheckFinite(t * dy, c.Pos, c.Name) / dx, c.Pos, c.Name), c.Pos, c.Name);
            return MacroValue.Float(r);
        }

        private MacroValue Random(CallExpr c)
        {
            MacroValue a = Numeric(c, 0);
            MacroValue b = Numeric(c, 1);
            ulong s = MacroRandom.Seed(seed, template.Name, occurrence, randomCalls++);
            if (a.Kind == MacroValueKind.Int && b.Kind == MacroValueKind.Int)
            {
                return a.IntValue > b.IntValue
                    ? throw ArgError(c, "a must not be greater than b")
                    : MacroValue.Int(MacroRandom.NextInt(s, a.IntValue, b.IntValue));
            }

            double x = MacroOps.AsDouble(a);
            double y = MacroOps.AsDouble(b);
            if (x > y)
            {
                throw ArgError(c, "a must not be greater than b");
            }

            double? r = MacroRandom.NextFloat(s, x, y);
            return r is double v ? MacroValue.Float(v) : throw new MacroError(MacroCodes.Overflow, c.Pos, "random: b - a is not finite");
        }
    }
}
