using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SlicerNet.Core.Macro;

/// <summary>The injected variables the static scan may fold: <c>initial_extruder</c> and <c>total_layer_count</c> (job-invariant), and
/// <c>max_layer_z</c> (the value the writer injects into that evaluation). Null leaves the variable undeterminable.</summary>
public readonly record struct PreToolChangeConstants(int? InitialExtruder, int? TotalLayerCount, long? MaxLayerZNm = null);

/// <summary>
/// Static scan of change_filament_gcode up to the first T with constant folding (closed list F1–F7). It never evaluates the template
/// and produces no output. Anything outside the list is
/// undeterminable; the result is then <c>Determinable = false</c> and the writer lifts as if ΔZ_tpl = 0 (F6, F7).
/// <list type="bullet">
/// <item>F1 constants: literals, configuration values, <see cref="PreToolChangeConstants"/>. Every other injected variable, every
/// global and <c>current_extruder</c>/<c>current_head</c> are undeterminable.</item>
/// <item>F2 operations: <c>+ - * /</c>, unary minus/plus, comparisons, <c>and</c>/<c>or</c>/<c>not</c>, <c>min</c>/<c>max</c>. One
/// undeterminable operand makes the result undeterminable (no short circuit); an evaluation error does too, without reporting.</item>
/// <item>F3 locals: a declaration or assignment records the folded value; a name assigned in an undeterminable branch becomes
/// undeterminable after it.</item>
/// <item>F4 conditions: a folded condition scans only the taken branch; otherwise every branch is scanned from the same state and the
/// Z changes take the minimum. Branches that leave a different mode (G90/G91), a different absolute Z or partial line, or reach T in
/// some but not all, make the scan undeterminable.</item>
/// <item>F5: regex, <c>%</c>, <c>~</c>, other functions are not folded. Concatenated output keeps its literal pieces, but a command
/// word containing any computed character is undeterminable (except a literal <c>T</c> followed by a computed tool number, which is
/// the first T). An unfoldable piece that may be a string makes the scan undeterminable; one known to be a number or a bool only makes
/// its parameter computed.</item>
/// <item>F6: only G0/G1 Z words count; a non-folded Z word, G2/G3 or G92 with a Z word, and any command that may move (CommandScan)
/// before the first T make the scan undeterminable.</item>
/// </list>
/// </summary>
internal sealed class TemplateFold
{
    private readonly MacroConfigScope? config;
    private readonly PreToolChangeConstants constants;
    private readonly bool timeMode;
    private State s;
    private bool failed;

    private TemplateFold(MacroConfigScope? config, PreToolChangeConstants constants, bool absoluteXyz, bool timeMode = false)
    {
        this.config = config;
        this.constants = constants;
        this.timeMode = timeMode;
        s = new State { Abs = absoluteXyz };
    }

    /// <summary>
    /// 模板中可静态确定的运动时间（s）：与 <see cref="Scan"/> 同一套折叠（F1–F5），扫全文（不在 T 处停）。每条 G0 / G1：各字均折叠为数时计入 Σ L / F（L 为三维长度；没有 XYZ 位移时取 |E|）；
    /// F 未写出时沿用 <paramref name="entryFeedMmPerMin"/>。字含计算结果、起点未知的绝对位移、F 未知的运动计 0；会移动的宏、G28 之后位置未知。
    /// F4 分叉取各分支的最小值，不可合并时整段计 0（偏短）。进入时位置未知（绝对 XYZ），E 按相对（写出器在模板前写 M83）。不求值模板，只依赖模板文本与配置。
    /// </summary>
    public static double MotionSeconds(MacroTemplate template, bool absoluteXyz, MacroConfigScope? config, PreToolChangeConstants constants, double entryFeedMmPerMin)
    {
        var fold = new TemplateFold(config, constants, absoluteXyz, timeMode: true);
        fold.s.Feed = entryFeedMmPerMin > 0 ? entryFeedMmPerMin : null;
        fold.ScanItems(template.Items);
        if (!fold.failed && fold.s.Line.Length > 0)
        {
            fold.EndLine();
        }

        return fold.failed ? 0.0 : fold.s.TimeS;
    }

    public static PreToolChangeZ Scan(MacroTemplate template, bool absoluteXyz, MacroConfigScope? config, PreToolChangeConstants constants)
    {
        var fold = new TemplateFold(config, constants, absoluteXyz);
        fold.ScanItems(template.Items);
        if (!fold.failed && !fold.s.Done && fold.s.Line.Length > 0)
        {
            fold.EndLine();
        }

        return fold.failed || !fold.s.Done
            ? new PreToolChangeZ(false, 0, null, 0)
            : new PreToolChangeZ(true, fold.s.Relative, fold.s.Absolute, fold.s.AfterAbsolute);
    }

    private bool Stopped => failed || s.Done;

    private void ScanItems(TemplateItem[] items)
    {
        foreach (TemplateItem item in items)
        {
            if (Stopped)
            {
                return;
            }

            switch (item)
            {
                case TextItem t:
                    Emit(t.Text, computed: false);
                    break;
                case PlaceholderItem p:
                    EmitPlaceholder(p);
                    break;
                case BlockItem b:
                    ScanStatements(b.Body);
                    break;
                case CondItem c:
                    Choose(c.Conditions, c.Branches, c.ElseBranch, ScanItems);
                    break;
            }
        }
    }

    private void ScanStatements(Stmt[] body)
    {
        foreach (Stmt st in body)
        {
            if (Stopped)
            {
                return;
            }

            switch (st)
            {
                case ExprStmt e:
                    EmitExpr(e.Value);
                    break;
                case DeclStmt d:
                    s.Vars[d.Name] = Fold(d.Value);
                    s.Assigned.Add(d.Name);
                    break;
                case AssignStmt a:
                    Assign(a);
                    break;
                case IfStmt f:
                    Choose(f.Conditions, f.Bodies, f.ElseBody, ScanStatements);
                    break;
            }
        }
    }

    private void Assign(AssignStmt a)
    {
        if (!s.Vars.TryGetValue(a.Name, out MacroValue? current))
        {
            return; // an injected variable (e.g. position[2]) or a global of another template: produces no G-code, not counted
        }

        MacroValue? value = Fold(a.Value);
        if (a.Index is null)
        {
            // 同求值器 AssignWhole：标量目标保持自身类型、按需要标量的位置取值；折不出或类型不合时记为未知。
            s.Vars[a.Name] = current switch
            {
                { Kind: MacroValueKind.Vector } => value is { Kind: MacroValueKind.Vector } ? value : null,
                null => null,
                _ => value switch
                {
                    { Kind: MacroValueKind.Float or MacroValueKind.Int } when current.Value.Kind == MacroValueKind.Float => MacroValue.Float(MacroOps.AsDouble(value.Value)),
                    { Kind: MacroValueKind.Int } when current.Value.Kind == MacroValueKind.Int => value,
                    { Kind: MacroValueKind.Bool } when current.Value.Kind == MacroValueKind.Bool => value,
                    { Kind: not (MacroValueKind.Vector or MacroValueKind.Regex or MacroValueKind.Nil or MacroValueKind.Unknown) } when current.Value.Kind == MacroValueKind.String
                        => MacroValue.String(MacroOps.ToText(value.Value, default)),
                    _ => null,
                },
            };
        }
        else
        {
            MacroValue? index = Fold(a.Index);
            s.Vars[a.Name] = current is { Kind: MacroValueKind.Vector } vec && index is { Kind: MacroValueKind.Int } i && value is { } v
                && i.IntValue >= 0 && i.IntValue < vec.Length && v.Kind is not (MacroValueKind.Vector or MacroValueKind.Regex)
                ? vec.WithElement((int)i.IntValue, v)
                : null;
        }

        s.Assigned.Add(a.Name);
    }

    /// <summary>F4: the taken branch when the conditions fold; otherwise every remaining branch, merged.</summary>
    private void Choose<T>(Expr[] conditions, T[] bodies, T? elseBody, Action<T> scan)
        where T : class
    {
        for (int i = 0; i < conditions.Length; i++)
        {
            bool? truth = Truth(Fold(conditions[i]));
            if (truth is null)
            {
                var candidates = new List<T?>(bodies[i..]) { elseBody };
                Fork(candidates, scan);
                return;
            }

            if (truth.Value)
            {
                scan(bodies[i]);
                return;
            }
        }

        if (elseBody is not null)
        {
            scan(elseBody);
        }
    }

    private void Fork<T>(List<T?> candidates, Action<T> scan)
        where T : class
    {
        State before = s;
        var results = new List<State>(candidates.Count);
        foreach (T? body in candidates)
        {
            s = before.Fork();
            if (body is not null)
            {
                scan(body);
            }

            if (failed)
            {
                return;
            }

            results.Add(s);
        }

        State merged = before.Fork();
        merged.Assigned.UnionWith(before.Assigned);
        bool done = results[0].Done;
        foreach (State r in results)
        {
            if (r.Done != done || r.Absolute != results[0].Absolute
                || (!done && (r.Abs != results[0].Abs || !r.Line.Equals(results[0].Line) || !r.Computed.SequenceEqual(results[0].Computed))))
            {
                failed = true;
                return;
            }

            merged.Assigned.UnionWith(r.Assigned);
        }

        if (timeMode)
        {
            double t = results[0].TimeS;
            foreach (State r in results)
            {
                t = Math.Min(t, r.TimeS);
            }

            merged.TimeS = t;
            merged.X = Same(results, r => r.X);
            merged.Y = Same(results, r => r.Y);
            merged.Z = Same(results, r => r.Z);
            merged.Feed = results.TrueForAll(r => r.Feed == results[0].Feed) ? results[0].Feed : null;
            if (!results.TrueForAll(r => r.RelE == results[0].RelE))
            {
                failed = true;                                           // 各分支 E 模式不同：整段计 0（偏短）
                return;
            }

            merged.RelE = results[0].RelE;
            merged.EPos = results.TrueForAll(r => r.EPos == results[0].EPos) ? results[0].EPos : null;
        }

        merged.Relative = MinOf(results, r => r.Relative);
        merged.AfterAbsolute = MinOf(results, r => r.AfterAbsolute);
        merged.Done = done;
        merged.Abs = results[0].Abs;
        merged.Absolute = results[0].Absolute;
        merged.Line.Clear().Append(results[0].Line);
        merged.Computed.Clear();
        merged.Computed.AddRange(results[0].Computed);
        foreach (State r in results)
        {
            foreach (string name in r.Assigned)
            {
                merged.Vars[name] = null; // F3: assigned in an undeterminable branch
            }
        }

        s = merged;
    }

    private static double? Same(List<State> results, Func<State, double?> f)
    {
        double? v = f(results[0]);
        return results.TrueForAll(r => f(r) == v) ? v : null;
    }

    private static long MinOf(List<State> results, Func<State, long> f)
    {
        long m = f(results[0]);
        foreach (State r in results)
        {
            m = Math.Min(m, f(r));
        }

        return m;
    }

    /// <summary>
    /// Output of an expression statement. String concatenation is emitted piece by piece so that literal pieces stay literal; every other
    /// piece is "computed" even when it folds (F5: a command word built from computed text is not recognisable).
    /// </summary>
    private void EmitExpr(Expr e)
    {
        if (e is StringLit lit)
        {
            Emit(lit.Value, computed: false);
        }
        else if (e is BinaryExpr { Op: BinaryOp.Add } b && IsStringy(b))
        {
            EmitExpr(b.Left);
            EmitExpr(b.Right);
        }
        else if (Fold(e) is { } v && Text(v) is { } text)
        {
            Emit(text, computed: true);
        }
        else
        {
            EmitUnfolded(NonString(e));
        }
    }

    /// <summary>
    /// An unfoldable piece: one that may be a string may bring line breaks and commands, so the scan is undeterminable; a
    /// piece known to be a number or a bool only makes the parameter it sits in computed.
    /// </summary>
    private void EmitUnfolded(bool nonString)
    {
        if (nonString)
        {
            Emit(TemplateMotion.OpaqueText, computed: true);
        }
        else
        {
            failed = true;
        }
    }

    /// <summary>Static type: true when the expression's value can only be a number or a bool (never a string).</summary>
    private bool NonString(Expr e) => e switch
    {
        IntLit or FloatLit or BoolLit => true,
        UnaryExpr => true, // - + not ~: numbers or bools (or an evaluation error)
        BinaryExpr { Op: BinaryOp.Add } b => NonString(b.Left) && NonString(b.Right),
        BinaryExpr or LogicalExpr or MatchExpr => true,
        TernaryExpr t => NonString(t.Then) && NonString(t.Else),
        CallExpr c => c.Function.Id is not (MacroFunctionId.Digits or MacroFunctionId.ZDigits or MacroFunctionId.RegexReplace or MacroFunctionId.InterpolateTable),
        VarRef v => NameNonString(v.Name, element: false),
        IndexRef ix => NameNonString(ix.Name, element: true),
        _ => false,
    };

    private bool NameNonString(string name, bool element)
    {
        if (s.Vars.TryGetValue(name, out MacroValue? local))
        {
            return local is { } lv && ScalarsNonString(lv); // an undeterminable local has no known type
        }

        if (name is "current_extruder" or "current_head")
        {
            return true;
        }

        if (MacroProvision.TryGet(name, out ProvisionEntry? entry))
        {
            return entry!.Type is ProvisionType.Int or ProvisionType.Float or ProvisionType.Length or ProvisionType.Bool
                || (element && entry.Type is ProvisionType.IntVector or ProvisionType.FloatVector or ProvisionType.LengthVector or ProvisionType.BoolVector);
        }

        return config is not null && config.TryLookup(name, out MacroBinding b) && b.Availability == MacroAvailability.Available && ScalarsNonString(b.Value);
    }

    private static bool ScalarsNonString(MacroValue v)
    {
        if (v.Kind != MacroValueKind.Vector)
        {
            return v.Kind is MacroValueKind.Int or MacroValueKind.Float or MacroValueKind.Bool;
        }

        foreach (MacroValue item in v.Elements)
        {
            if (item.Kind is not (MacroValueKind.Int or MacroValueKind.Float or MacroValueKind.Bool))
            {
                return false;
            }
        }

        return v.Length > 0;
    }

    private static bool IsStringy(BinaryExpr b) =>
        b.Left is StringLit || b.Right is StringLit || (b.Left is BinaryExpr { Op: BinaryOp.Add } l && IsStringy(l));

    private void EmitPlaceholder(PlaceholderItem p)
    {
        MacroValue? v = Lookup(p.Name);
        if (p.IndexName is not null)
        {
            v = Element(v, Lookup(p.IndexName));
        }

        if (v is { Kind: not MacroValueKind.Vector } scalar && (scalar.PlaceholderText ?? Text(scalar, placeholder: true)) is { } text)
        {
            Emit(text, computed: true);
        }
        else
        {
            EmitUnfolded(NameNonString(p.Name, element: p.IndexName is not null));
        }
    }

    private static string? Text(MacroValue v, bool placeholder = false)
    {
        try
        {
            return placeholder ? MacroOps.PlaceholderText(v, default) : MacroOps.ToText(v, default);
        }
        catch (MacroError)
        {
            return null;
        }
    }

    private void Emit(string text, bool computed)
    {
        foreach (char c in text)
        {
            if (Stopped)
            {
                return;
            }

            if (c is '\n' or '\r')
            {
                EndLine();
            }
            else
            {
                s.Line.Append(c);
                s.Computed.Add(computed);
            }
        }
    }

    private void EndLine()
    {
        string line = s.Line.ToString();
        bool[] mask = [.. s.Computed];
        s.Line.Clear();
        s.Computed.Clear();
        if (!TemplateMotion.TryCommand(line, out string key, out string[] words))
        {
            return;
        }

        // The command word's characters: the first token before ';' (TryCommand's split).
        int start = 0;
        while (line[start] is ' ' or '\t')
        {
            start++;
        }

        bool firstComputed = mask[start];
        bool computed = false;
        for (int i = start; i < line.Length && line[i] is not (' ' or '\t' or ';'); i++)
        {
            computed |= mask[i];
        }

        if (!firstComputed && key[0] == 'T' && (key.Length == 1 || TemplateMotion.IsStrictStandard(key) || computed))
        {
            if (!timeMode)
            {
                s.Done = true; // a literal T followed by a computed tool number counts as the first T
            }
            else
            {
                // 计时模式：T 之后位置未知；E 坐标也置为未知（保守：固件换头时是否改写 E 坐标未核实；与 P8 兜底 EAdvanceScan 同步）。继续扫描。
                (s.X, s.Y, s.Z, s.EPos) = (null, null, null, null);
            }

            return;
        }

        if (computed)
        {
            failed = true; // F5: command word not recognisable
            return;
        }

        if (timeMode)
        {
            TimeCommand(key, words, line);
            return;
        }

        switch (key)
        {
            case "G90":
                s.Abs = true;
                return;
            case "G91":
                s.Abs = false;
                return;
            case "G0":
            case "G1":
                if (TemplateMotion.Word(words, 'Z') is { } zw)
                {
                    if (!TemplateMotion.TryNm(zw, out long nm))
                    {
                        failed = true; // computed or malformed Z (F6)
                    }
                    else if (s.Abs)
                    {
                        s.Absolute = nm;
                        s.AfterAbsolute = 0;
                    }
                    else if (s.Absolute is not null)
                    {
                        s.AfterAbsolute += nm;
                    }
                    else
                    {
                        s.Relative += nm;
                    }
                }

                return;
            case "G2":
            case "G3":
            case "G92":
                failed |= TemplateMotion.Word(words, 'Z') is not null; // F6 counts G0/G1 only; G92 Z changes the frame
                return;
        }

        failed |= CommandScan.Of(line).MakesXyzUnknown;
    }

    /// <summary>
    /// 计时模式下的一条非 T 命令（<see cref="MotionSeconds"/>）：G90 / G91、M82 / M83 切换绝对 / 相对（与 P8 兜底的 <c>EAdvanceScan</c> 同一口径）；G0 / G1 计时；
    /// G2 / G3 不计时、XYZ 变为未知；G92 所给轴变为未知（偏短），给 E 时 E 坐标取该值，不带参数时 XYZ 与 E 坐标都变为未知；G28 与会移动的宏使 XYZ 变为未知。
    /// </summary>
    private void TimeCommand(string key, string[] words, string line)
    {
        switch (key)
        {
            case "G90":
                s.Abs = true;
                return;
            case "G91":
                s.Abs = false;
                return;
            case "M82":
                s.RelE = false;
                return;
            case "M83":
                s.RelE = true;
                return;
            case "G0":
            case "G1":
                TimeLine(words);
                return;
            case "G2":
            case "G3":
                (s.X, s.Y, s.Z) = (null, null, null);
                return;
            case "G92":
            {
                bool any = false;
                if (TemplateMotion.Word(words, 'X') is not null)
                {
                    (any, s.X) = (true, null);
                }

                if (TemplateMotion.Word(words, 'Y') is not null)
                {
                    (any, s.Y) = (true, null);
                }

                if (TemplateMotion.Word(words, 'Z') is not null)
                {
                    (any, s.Z) = (true, null);
                }

                if (TemplateMotion.Word(words, 'E') is { } ew)
                {
                    any = true;
                    s.EPos = TemplateMotion.TryNumber(ew, out double ev) && double.IsFinite(ev) ? ev : null;
                }

                if (!any)
                {
                    (s.X, s.Y, s.Z, s.EPos) = (null, null, null, null);
                }

                return;
            }

            default:
                if (key == "G28" || CommandScan.Of(line).MakesXyzUnknown)
                {
                    (s.X, s.Y, s.Z) = (null, null, null);                // 位置未知；此后只有相对位移可计
                }

                return;
        }
    }

    /// <summary>计时模式下的一条 G0 / G1（<see cref="MotionSeconds"/>）。</summary>
    private void TimeLine(string[] words)
    {
        if (TemplateMotion.Word(words, 'F') is { } fw)
        {
            s.Feed = TemplateMotion.TryNumber(fw, out double fv) && fv > 0 && double.IsFinite(fv) ? fv : null;
        }

        bool lengthKnown = true;
        double sq = 0.0;
        bool moved = false;
        double? Axis(char letter, double? cur)
        {
            if (TemplateMotion.Word(words, letter) is not { } w)
            {
                return cur;
            }

            moved = true;
            if (!TemplateMotion.TryNumber(w, out double v) || !double.IsFinite(v))
            {
                lengthKnown = false;
                return null;
            }

            double? next = s.Abs ? v : cur + v;
            double? delta = s.Abs ? (cur is double c ? v - c : null) : v;
            if (delta is double d)
            {
                sq += d * d;
            }
            else
            {
                lengthKnown = false;
            }

            return next;
        }

        s.X = Axis('X', s.X);
        s.Y = Axis('Y', s.Y);
        s.Z = Axis('Z', s.Z);
        double length = Math.Sqrt(sq);
        // |E| 只在没有 XYZ 字、或 XYZ 位移全部已知且为 0 时取；有 XYZ 字但位移不可确定（例如起点未知的绝对位移）时整行计 0，
        // 不能用 E 量顶替（顶替会多算，方向不安全）。
        // E：相对模式按 |E|；绝对模式（M82）按与当前 E 坐标之差，坐标未知（裸 G92 之后、或从未设定）时计 0（与 EAdvanceScan 同一口径，
        // 只是此处为估时，未知取 0 而不判不支持）。E 坐标在任何带 E 的 G0 / G1 行之后都更新。
        double? eStep = null;
        if (TemplateMotion.Word(words, 'E') is { } ew)
        {
            if (TemplateMotion.TryNumber(ew, out double e) && double.IsFinite(e))
            {
                eStep = s.RelE ? e : (s.EPos is double ep ? e - ep : null);
                s.EPos = s.RelE ? (s.EPos is double cur ? cur + e : null) : e;
            }
            else
            {
                s.EPos = null;
            }
        }

        if (!moved || (lengthKnown && length == 0.0))
        {
            length = eStep is double de ? Math.Abs(de) : 0.0;
            lengthKnown = length > 0.0;
        }

        if (lengthKnown && length > 0.0 && s.Feed is double f)
        {
            s.TimeS += length / (f / 60.0);
        }
    }

    private MacroValue? Lookup(string name)
    {
        if (s.Vars.TryGetValue(name, out MacroValue? local))
        {
            return local;
        }

        if (name is "current_extruder" or "current_head")
        {
            return null;
        }

        if (MacroProvision.Contains(name))
        {
            return name switch
            {
                "initial_extruder" or "initial_tool" => constants.InitialExtruder is int f ? MacroValue.Int(f) : null,
                "total_layer_count" => constants.TotalLayerCount is int n ? MacroValue.Int(n) : null,
                "max_layer_z" => constants.MaxLayerZNm is long z ? MacroInjection.Mm(z) : null,
                "max_print_height" => MaxPrintHeight(), // 配置派生（同 MacroCallScope：printable_height 向下取整）
                _ => null,
            };
        }

        return config is not null && config.TryLookup(name, out MacroBinding b) && b.Availability == MacroAvailability.Available
            && b.Value.Kind is not (MacroValueKind.Nil or MacroValueKind.Unknown or MacroValueKind.Regex)
            ? b.Value
            : null;
    }

    private MacroValue? MaxPrintHeight() =>
        config is not null && config.TryLookup("printable_height", out MacroBinding h) && h.Availability == MacroAvailability.Available && h.Value.IsNumeric
            ? MacroValue.Float(Math.Floor(MacroOps.AsDouble(h.Value)))
            : null;

    private static MacroValue? Element(MacroValue? vector, MacroValue? index) =>
        vector is { Kind: MacroValueKind.Vector } v && index is { Kind: MacroValueKind.Int } i && i.IntValue >= 0 && i.IntValue < v.Length
            && v.Elements[(int)i.IntValue].Kind is not (MacroValueKind.Nil or MacroValueKind.Unknown)
            ? v.Elements[(int)i.IntValue]
            : null;

    private static bool? Truth(MacroValue? v)
    {
        if (v is not { } value)
        {
            return null;
        }

        try
        {
            return MacroOps.Truth(value, default);
        }
        catch (MacroError)
        {
            return null;
        }
    }

    /// <summary>F2: the folded value, or null when undeterminable (evaluation errors included).</summary>
    private MacroValue? Fold(Expr e)
    {
        try
        {
            return FoldCore(e);
        }
        catch (MacroError)
        {
            return null;
        }
    }

    private MacroValue? FoldCore(Expr e)
    {
        switch (e)
        {
            case IntLit i:
                return MacroValue.Int(i.Value);
            case FloatLit f:
                return MacroValue.Float(f.Value);
            case StringLit str:
                return MacroValue.String(str.Value);
            case BoolLit b:
                return MacroValue.Bool(b.Value);
            case VarRef v:
                return Lookup(v.Name) is { Kind: not MacroValueKind.Vector } scalar ? scalar : null;
            case IndexRef ix:
                return Element(Lookup(ix.Name), Fold(ix.Index));
            case CallExpr c when c.Function.Id is MacroFunctionId.Min or MacroFunctionId.Max:
                return MinMax(c);
            case UnaryExpr u:
                if (Fold(u.Operand) is not { } operand)
                {
                    return null;
                }

                return u.Op switch
                {
                    UnaryOp.Negate => MacroOps.Negate(operand, u.Pos, minus: true),
                    UnaryOp.Plus => MacroOps.Negate(operand, u.Pos, minus: false),
                    UnaryOp.Not => MacroValue.Bool(!MacroOps.Truth(operand, u.Pos)),
                    _ => null,
                };
            case BinaryExpr bin:
                {
                    MacroValue? l = Fold(bin.Left);
                    MacroValue? r = Fold(bin.Right);
                    if (l is not { } a || r is not { } b2)
                    {
                        return null;
                    }

                    return bin.Op switch
                    {
                        BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div => Finite(MacroOps.Arithmetic(bin.Op, a, b2, bin.OpPos)),
                        BinaryOp.Mod => null,
                        _ => MacroValue.Bool(MacroOps.Compare(bin.Op, a, b2, bin.OpPos)),
                    };
                }

            case LogicalExpr lg:
                {
                    bool? l = Truth(Fold(lg.Left));
                    bool? r = Truth(Fold(lg.Right));
                    return l is null || r is null ? null : MacroValue.Bool(lg.IsAnd ? l.Value && r.Value : l.Value || r.Value);
                }

            case TernaryExpr t:
                return Truth(Fold(t.Condition)) switch
                {
                    true => Fold(t.Then),
                    false => Fold(t.Else),
                    null => null,
                };
            case VectorLit vl:
                {
                    var items = new MacroValue[vl.Items.Length];
                    for (int i = 0; i < items.Length; i++)
                    {
                        if (Fold(vl.Items[i]) is not { Kind: not (MacroValueKind.Vector or MacroValueKind.Regex) } item)
                        {
                            return null;
                        }

                        items[i] = item;
                    }

                    return MacroValue.VectorOwned(items);
                }

            default:
                return null; // regex, match, other functions (F5)
        }
    }

    private static MacroValue? Finite(MacroValue v) => v.Kind == MacroValueKind.Float && !double.IsFinite(v.FloatValue) ? null : v;

    private MacroValue? MinMax(CallExpr c)
    {
        MacroValue? best = null;
        bool allInt = true;
        foreach (Expr arg in c.Args)
        {
            if (Fold(arg) is not { IsNumeric: true } v)
            {
                return null;
            }

            allInt &= v.Kind == MacroValueKind.Int;
            if (best is not { } cur || (c.Function.Id == MacroFunctionId.Min ? MacroOps.CompareNumbers(v, cur) < 0 : MacroOps.CompareNumbers(v, cur) > 0))
            {
                best = v;
            }
        }

        return allInt ? best : MacroValue.Float(MacroOps.AsDouble(best!.Value));
    }

    private sealed class State
    {
        public StringBuilder Line { get; } = new();

        /// <summary>Per character of <see cref="Line"/>: produced by a computed piece (F5).</summary>
        public List<bool> Computed { get; } = [];

        public bool Abs { get; set; }

        public long Relative { get; set; }

        public long? Absolute { get; set; }

        public long AfterAbsolute { get; set; }

        public bool Done { get; set; }

        /// <summary>计时模式：累计时间（s）、位置（mm，未知为 null）、模态 F（mm/min，未知为 null）。</summary>
        public double TimeS { get; set; }

        public double? X { get; set; }

        public double? Y { get; set; }

        public double? Z { get; set; }

        public double? Feed { get; set; }

        /// <summary>计时模式：E 相对（M83，写出器在模板前写 M83）/ 绝对（M82）；E 坐标（mm，未知为 null）。</summary>
        public bool RelE { get; set; } = true;

        public double? EPos { get; set; }

        /// <summary>Locals and globals declared by this template; null = undeterminable (F3).</summary>
        public Dictionary<string, MacroValue?> Vars { get; } = new(StringComparer.Ordinal);

        /// <summary>Names declared or assigned since the enclosing fork (F3).</summary>
        public HashSet<string> Assigned { get; } = new(StringComparer.Ordinal);

        public State Fork()
        {
            var c = new State { Abs = Abs, Relative = Relative, Absolute = Absolute, AfterAbsolute = AfterAbsolute, Done = Done, TimeS = TimeS, X = X, Y = Y, Z = Z, Feed = Feed, RelE = RelE, EPos = EPos };
            c.Line.Append(Line);
            c.Computed.AddRange(Computed);
            foreach (KeyValuePair<string, MacroValue?> kv in Vars)
            {
                c.Vars[kv.Key] = kv.Value;
            }

            return c;
        }
    }
}
