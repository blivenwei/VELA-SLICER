using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Model;
using SlicerNet.Core.Session;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Pipeline;

public sealed class DimensionCalibrationReport
{
    public const string Used = "used";
    public const string TableInvalid = "table-invalid";

    /// <summary>校准路径自身内部不一致时的兜底原因。</summary>
    public const string InternalMismatchReason = "internal-mismatch";

    /// <summary>兜底回报：采用的是不带表的结果，物体清单取自成功的不带表那次的最终盘上物体，加上表里列了而不在其中的物体（<c>not-on-plate</c>）；每个物体未套用、原因 <c>fallback</c>。</summary>
    public static DimensionCalibrationReport Fallback(DimensionCalibrationTable table, IReadOnlyList<int> tableProjects, IReadOnlyList<int> finalProjects, string reason)
    {
        ArgumentNullException.ThrowIfNull(table);
        var objects = new List<DimensionCalibrationObjectReport>();
        var onPlate = new HashSet<int>();
        foreach (int pid in finalProjects)
        {
            if (DimensionCalibrationPlanner.TableIndex(tableProjects, pid) is int t)
            {
                onPlate.Add(t);
                objects.Add(new DimensionCalibrationObjectReport(t, false, "fallback"));
            }
        }

        foreach (DimensionCalibrationObject o in table.Objects)
        {
            if (!onPlate.Contains(o.Index))
            {
                objects.Add(new DimensionCalibrationObjectReport(o.Index, false, "not-on-plate"));
            }
        }

        return new DimensionCalibrationReport { Table = DimensionCalibrationReport.Used, Objects = objects, Outcome = "fallback", FallbackReason = reason };
    }

    /// <summary><c>used</c> / <c>table-invalid</c>。</summary>
    public required string Table { get; init; }

    /// <summary>表作废的原因（第一条不合）；可用时 null。</summary>
    public string? TableProblem { get; init; }

    /// <summary>逐物体：盘上物体按场景次序，其后是表里列了而不在盘上的物体（按表中次序）。</summary>
    public required IReadOnlyList<DimensionCalibrationObjectReport> Objects { get; init; }

    /// <summary><c>applied</c> / <c>xy-mismatch</c> / <c>z-preset-mismatch</c> / <c>none</c> / <c>fallback</c>。</summary>
    public required string Outcome { get; init; }

    /// <summary><c>applied</c> 时为 W，<c>xy-mismatch</c> 时为 <c>100</c>，其余 null。</summary>
    public string? PlateFilamentShrink { get; init; }

    /// <summary>兜底时带表那次的失败码（或 <c>internal-mismatch</c>）；其余 null。</summary>
    public string? FallbackReason { get; init; }
}

/// <summary>一个物体的回报：<see cref="Applied"/> 为真时带 <see cref="FilamentShrink"/>、<see cref="Values"/>（写入的键值）与
/// <see cref="Manual"/>（手填不写的键）；<see cref="BadEntries"/> 为越限作废的格（兜底时为 null）。</summary>
public sealed record DimensionCalibrationObjectReport(int Index, bool Applied, string? Reason, string? FilamentShrink = null,
    IReadOnlyList<KeyValuePair<string, string>>? Values = null, IReadOnlyList<string>? Manual = null, IReadOnlyList<(int Filament, int Head)>? BadEntries = null);

/// <summary>第一遍 P1 求出的校准计划：只记结果，不改场景。第二遍沿用它注入物体级三项与整板判定，只重算事实部分（<see cref="Facts"/>）比较。</summary>
internal sealed class DimensionCalibrationPlan
{
    public required DimensionCalibrationReport Report { get; init; }

    /// <summary>整板收缩判定（E2；A 为空或不做时同不带表）。</summary>
    public required ShrinkCompensation.Decision Decided { get; init; }

    /// <summary>按工程物体号要写的物体级键值（取整后的定点文本，按 <see cref="DimensionCalibrationTable.CompensationKeys"/> 次序）。</summary>
    public required IReadOnlyDictionary<int, IReadOnlyList<KeyValuePair<string, string>>> Writes { get; init; }

    public required string Facts { get; init; }

    /// <summary>能证明表没有改变作业：表作废，或 A 为空、没有要写的键、且判定与不带表时相同。</summary>
    public required bool ChangesNothing { get; init; }

    public bool InternalMismatch { get; init; }

    public bool HasWrites => Writes.Count > 0;
}

/// <summary>P1 末尾求计划与事实所需的量（都已定：U_all、区域表、映射、来源划分）。</summary>
internal sealed record DimensionCalibrationInputs(
    Scene Scene,
    IReadOnlyList<int> FinalProjects,
    IReadOnlyList<int> TableProjects,
    RegionConfigTable Regions,
    Mixed.MixedSlicing? Mixed,
    Mixed.MixedSlotSetup? Slots,
    FilamentMap Filaments,
    int FilamentCount,
    int HeadCount,
    EffectiveConfig Effective,
    int[] UsedAll,
    int[][] UsedPerObject,
    int[][] Own,
    int[][] Other,
    int[] Plate,
    (double[] Xy, double[] Z)? ShrinkValues,
    ShrinkCompensation.Decision Baseline);

internal static class DimensionCalibrationPlanner
{
    /// <summary>局部改了就不套用的指纹键（D-DIM-003 5.5；只在零件、修饰体、高度范围层可写的部分）。</summary>
    private static readonly string[] RegionKeys = ["outer_wall_line_width", "inner_wall_line_width", "outer_wall_speed", "wall_loops", "precise_outer_wall"];

    private const double ShrinkTolerance = 0.05 + 1e-9;
    private const double CompensationTolerance = 0.01 + 1e-9;

    /// <summary>表作废（形状不合或耗材号、头号越界）时的计划：不改动，回报 <c>table-invalid</c>。</summary>
    public static DimensionCalibrationPlan Invalid(string problem, ShrinkCompensation.Decision baseline) => new()
    {
        Report = new DimensionCalibrationReport { Table = DimensionCalibrationReport.TableInvalid, TableProblem = problem, Objects = [], Outcome = "none" },
        Decided = baseline,
        Writes = new Dictionary<int, IReadOnlyList<KeyValuePair<string, string>>>(),
        Facts = string.Empty,
        ChangesNothing = true,
    };

    internal static Func<int, int> TableIndexOrSelf(IReadOnlyList<int> tableProjects) => pid => TableIndex(tableProjects, pid) ?? pid;

    /// <summary>工程物体号 → 表的序号（<paramref name="tableProjects"/> 中的位置）；不在其中为 null。</summary>
    internal static int? TableIndex(IReadOnlyList<int> tableProjects, int pid)
    {
        for (int t = 0; t < tableProjects.Count; t++)
        {
            if (tableProjects[t] == pid)
            {
                return t;
            }
        }

        return null;
    }

    /// <summary>事实部分：每个物体的涂色、外墙耗材集合与头，U_all、按物体 / 来源集合与 U_all 上的 Z 值。注入的三键不影响这些事实；两遍不同即内部不一致。</summary>
    public static string Facts(DimensionCalibrationInputs x)
    {
        ArgumentNullException.ThrowIfNull(x);
        var sb = new StringBuilder();
        for (int o = 0; o < x.Scene.Objects.Count; o++)
        {
            ModelObject obj = x.Scene.Objects[o];
            sb.Append('o').Append(o < x.FinalProjects.Count ? x.FinalProjects[o] : -1).Append(Painted(obj, x.FilamentCount) ? "P" : "-");
            for (int p = 0; p < obj.Parts.Count; p++)
            {
                if (obj.Parts[p].Kind != PartKind.Printable)
                {
                    continue;
                }

                sb.Append(" p").Append(p).Append(':');
                foreach (int f in x.Regions.OuterWallFilaments(o, p))
                {
                    sb.Append(f).Append('@').Append(f < x.FilamentCount ? x.Filaments.ToolOf(new FilamentId(f)).Value : -1).Append(',');
                }
            }

            sb.Append(" u").Append(Ids(x.UsedPerObject[o])).Append(" own").Append(Ids(x.Own[o])).Append(" other").Append(Ids(x.Other[o])).Append('\n');
        }

        sb.Append("all").Append(Ids(x.UsedAll)).Append(" plate").Append(Ids(x.Plate)).Append(" z");
        if (x.ShrinkValues is { } v)
        {
            foreach (int f in x.UsedAll)
            {
                sb.Append(BitConverter.DoubleToInt64Bits(v.Z[f >= 0 && f < v.Z.Length ? f : 0]).ToString(CultureInfo.InvariantCulture)).Append(',');
            }
        }
        else
        {
            sb.Append('?');
        }

        return sb.ToString();
    }

    private static string Ids(IReadOnlyList<int> ids) => "[" + string.Join(",", ids.Select(i => i.ToString(CultureInfo.InvariantCulture))) + "]";

    private static bool Painted(ModelObject obj, int filamentCount) =>
        filamentCount > 1 && obj.Parts.Any(p => p.Kind == PartKind.Printable && p.Mesh.PaintColor is not null);

    /// <summary>第一遍：判定、整板收缩率与要写的键值。</summary>
    public static DimensionCalibrationPlan Build(DimensionCalibrationTable table, DimensionCalibrationInputs x)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(x);
        if (table.Problem is { } invalid)
        {
            return Invalid(invalid, x.Baseline);
        }

        if (table.CountProblem(x.FilamentCount, x.HeadCount) is { } count)
        {
            return Invalid(count, x.Baseline);
        }

        string facts = Facts(x);
        if (!SourcesConsistent(x))
        {
            return new DimensionCalibrationPlan
            {
                Report = new DimensionCalibrationReport { Table = DimensionCalibrationReport.Used, Objects = [], Outcome = "none" },
                Decided = x.Baseline,
                Writes = new Dictionary<int, IReadOnlyList<KeyValuePair<string, string>>>(),
                Facts = facts,
                ChangesNothing = false,
                InternalMismatch = true,
            };
        }

        var byTable = new Dictionary<int, DimensionCalibrationObject>();
        foreach (DimensionCalibrationObject o in table.Objects)
        {
            byTable[o.Index] = o;
        }

        var reports = new List<DimensionCalibrationObjectReport>();
        var writes = new Dictionary<int, IReadOnlyList<KeyValuePair<string, string>>>();
        var applied = new List<(int Object, double Shrink)>();
        var onPlate = new HashSet<int>();
        for (int o = 0; o < x.Scene.Objects.Count; o++)
        {
            int pid = x.FinalProjects[o];
            if (TableIndex(x.TableProjects, pid) is not int t)
            {
                continue;
            }

            onPlate.Add(t);
            IReadOnlyList<DimensionCalibrationEntry> entries = byTable.TryGetValue(t, out DimensionCalibrationObject? listed) ? listed.Entries : [];
            List<(int, int)> bad = [.. entries.Where(e => !e.InRange).Select(e => (e.Filament, e.Head))];
            ObjectResult r = Judge(x, o, entries, bad.Count > 0);
            if (r.Reason is not null)
            {
                reports.Add(new DimensionCalibrationObjectReport(t, false, r.Reason, BadEntries: bad));
                continue;
            }

            reports.Add(new DimensionCalibrationObjectReport(t, true, null, Round(r.Shrink, 2), r.Writes, r.Manual, bad));
            applied.Add((o, r.Shrink));
            if (r.Writes.Count > 0)
            {
                writes[pid] = r.Writes;
            }
        }

        foreach (DimensionCalibrationObject o in table.Objects)
        {
            if (!onPlate.Contains(o.Index))
            {
                reports.Add(new DimensionCalibrationObjectReport(o.Index, false, "not-on-plate", BadEntries: [.. o.Entries.Where(e => !e.InRange).Select(e => (e.Filament, e.Head))]));
            }
        }

        (ShrinkCompensation.Decision decided, string outcome, string? plateShrink) = Plate(x, applied);
        return new DimensionCalibrationPlan
        {
            Report = new DimensionCalibrationReport { Table = DimensionCalibrationReport.Used, Objects = reports, Outcome = outcome, PlateFilamentShrink = plateShrink },
            Decided = decided,
            Writes = writes,
            Facts = facts,
            ChangesNothing = applied.Count == 0 && writes.Count == 0 && decided == x.Baseline,
        };
    }

    private sealed record ObjectResult(string? Reason, double Shrink, IReadOnlyList<KeyValuePair<string, string>> Writes, IReadOnlyList<string> Manual);

    private static ObjectResult NotApplied(string reason) => new(reason, 0, [], []);

    /// <summary>逐物体判定（D-DIM-003 第 5 节），第一条命中即定原因。</summary>
    private static ObjectResult Judge(DimensionCalibrationInputs x, int o, IReadOnlyList<DimensionCalibrationEntry> entries, bool hasBadEntries)
    {
        ModelObject obj = x.Scene.Objects[o];

        // 1. 涂色。
        if (Painted(obj, x.FilamentCount))
        {
            return NotApplied("painted");
        }

        // 2. 外墙耗材（混色前的号）：虚拟号或 B 格式混色槽 → mixed。
        var parts = new List<IReadOnlyCollection<int>>();
        for (int p = 0; p < obj.Parts.Count; p++)
        {
            if (obj.Parts[p].Kind == PartKind.Printable)
            {
                parts.Add(x.Regions.OuterWallFilaments(o, p));
            }
        }

        foreach (IReadOnlyCollection<int> sp in parts)
        {
            foreach (int f in sp)
            {
                if ((x.Mixed is not null && x.Mixed.IsVirtual(new FilamentId(f))) || (x.Slots is not null && x.Slots.IsMixedSlot(f)))
                {
                    return NotApplied("mixed");
                }
            }
        }

        // 越限的格：这一格对应的物体不套用。
        if (hasBadEntries)
        {
            return NotApplied("invalid-value");
        }

        // 3. 头：内部 0 起的耗材号 F 对应表里 (F + 1, ToolOf(F) + 1)。没有外墙耗材的模型零件（零件耗材无效，P1 另判）按无结果。
        var cells = new Dictionary<(int, int), DimensionCalibrationEntry>();
        foreach (DimensionCalibrationEntry e in entries)
        {
            cells[(e.Filament, e.Head)] = e;
        }

        var partCells = new List<List<DimensionCalibrationEntry>>();
        foreach (IReadOnlyCollection<int> sp in parts)
        {
            if (sp.Count == 0)
            {
                return NotApplied("no-result");
            }

            var list = new List<DimensionCalibrationEntry>();
            foreach (int f in sp)
            {
                if (f >= x.FilamentCount || !cells.TryGetValue((f + 1, x.Filaments.ToolOf(new FilamentId(f)).Value + 1), out DimensionCalibrationEntry? cell))
                {
                    return NotApplied("no-result");
                }

                list.Add(cell);
            }

            partCells.Add(list);
        }

        if (partCells.Count == 0)
        {
            return NotApplied("no-result");
        }

        // 4. 一致与平均（未取整的 double）。
        List<DimensionCalibrationEntry> all = [.. partCells.SelectMany(c => c).Distinct()];
        if (Spread(all, e => e.FilamentShrink) > ShrinkTolerance || Spread(all, e => e.XyContour) > CompensationTolerance
            || Spread(all, e => e.XyHole) > CompensationTolerance || Spread(all, e => e.ElefantFoot) > CompensationTolerance)
        {
            return NotApplied("inconsistent");
        }

        double Mean(Func<DimensionCalibrationEntry, double> value) => partCells.Average(c => c.Average(value));
        double shrink = Mean(e => e.FilamentShrink);
        double[] comp = [Mean(e => e.XyContour), Mean(e => e.XyHole), Mean(e => e.ElefantFoot)];

        // 5. 局部改了指纹键（含高度范围层高、层高曲线）。
        if (RegionOverrides(obj, x.Effective))
        {
            return NotApplied("region-overrides");
        }

        // 7. 手填优先；8. 写入值（取整、再查界与能读，任何一键不过整个物体不套用）。
        var writes = new List<KeyValuePair<string, string>>();
        var manual = new List<string>();
        for (int k = 0; k < DimensionCalibrationTable.CompensationKeys.Length; k++)
        {
            string key = DimensionCalibrationTable.CompensationKeys[k];
            if (SupportFilamentSets.Setting(obj.Settings, key) is not null)
            {
                manual.Add(key);
                continue;
            }

            decimal rounded = RoundDecimal(comp[k], 3);
            if (k == 2 && rounded < 0)
            {
                rounded = 0;
            }

            double back = (double)rounded;
            bool inRange = k == 2
                ? back >= -DimensionCalibrationTable.Tolerance && back <= DimensionCalibrationTable.CompensationLimit + DimensionCalibrationTable.Tolerance
                : Math.Abs(back) <= DimensionCalibrationTable.CompensationLimit + DimensionCalibrationTable.Tolerance;
            string text = Text(rounded, 3);
            if (!inRange || !NativeOptionCodec.TryCanonicalize(key, text, out _, out _))
            {
                return NotApplied("invalid-value");
            }

            writes.Add(new KeyValuePair<string, string>(key, text));
        }

        return new ObjectResult(null, shrink, writes, manual);
    }

    private static double Spread(List<DimensionCalibrationEntry> cells, Func<DimensionCalibrationEntry, double> value) =>
        cells.Count == 0 ? 0 : cells.Max(value) - cells.Min(value);

    /// <summary>局部改了指纹键：模型零件、修饰体或高度范围写了 <see cref="RegionKeys"/> 之一且与物体级生效值不同；高度范围写了 <c>layer_height</c>；或物体带层高曲线。</summary>
    private static bool RegionOverrides(ModelObject obj, EffectiveConfig effective)
    {
        if (obj.LayerHeightProfile.Count > 0)
        {
            return true;
        }

        foreach (HeightRange range in obj.HeightRanges)
        {
            if (SupportFilamentSets.Setting(range.Settings, "layer_height") is not null || Differs(range.Settings, obj, effective))
            {
                return true;
            }
        }

        foreach (Part part in obj.Parts)
        {
            if (part.Kind is (PartKind.Printable or PartKind.Modifier) && Differs(part.Settings, obj, effective))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Differs(IReadOnlyList<KeyValuePair<string, string>> settings, ModelObject obj, EffectiveConfig effective)
    {
        foreach (string key in RegionKeys)
        {
            if (SupportFilamentSets.Setting(settings, key) is not string local)
            {
                continue;
            }

            string? objectLevel = SupportFilamentSets.Setting(obj.Settings, key) ?? effective.Get(key)?.LineText();
            if (objectLevel is null
                || !NativeOptionCodec.TryCanonicalize(key, local, out string a, out _)
                || !NativeOptionCodec.TryCanonicalize(key, objectLevel, out string b, out _)
                || !string.Equals(a, b, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>整板收缩率。A 为空、判定读不出 / 超范围：照不带表，<c>none</c>；U_all 上 Z 不全相等：<c>z-preset-mismatch</c>；候选值 {s_o} ∪ {U_other 预设值} 差 ≤ 0.05
    /// → <c>applied</c>（有预设候选取其平均，否则取 {s_o} 平均，2 位小数）；否则 <c>xy-mismatch</c>（XY 100%）。</summary>
    private static (ShrinkCompensation.Decision Decided, string Outcome, string? PlateShrink) Plate(DimensionCalibrationInputs x, List<(int Object, double Shrink)> applied)
    {
        if (applied.Count == 0 || x.Baseline.ProblemKey is not null || x.ShrinkValues is not { } values)
        {
            return (x.Baseline, "none", null);
        }

        int At(int f) => f >= 0 && f < values.Xy.Length ? f : 0;
        double? zc = null;
        foreach (int f in x.UsedAll)
        {
            double z = values.Z[At(f)];
            if (zc is double first && z != first)
            {
                return (x.Baseline, "z-preset-mismatch", null);
            }

            zc = z;
        }

        double commonZ = zc ?? values.Z[0];
        var inA = new HashSet<int>(applied.Select(a => a.Object));
        var other = new SortedSet<int>(x.Plate);
        for (int o = 0; o < x.Scene.Objects.Count; o++)
        {
            other.UnionWith(x.Other[o]);
            if (!inA.Contains(o))
            {
                other.UnionWith(x.Own[o]);
            }
        }

        List<double> presets = [.. other.Select(f => values.Xy[At(f)])];
        List<double> candidates = [.. applied.Select(a => a.Shrink), .. presets];
        if (candidates.Max() - candidates.Min() > ShrinkTolerance)
        {
            return (new ShrinkCompensation.Decision(null, -1, 100, commonZ, false), "xy-mismatch", "100");
        }

        decimal w = RoundDecimal(presets.Count > 0 ? presets.Average() : applied.Average(a => a.Shrink), 2);
        return (new ShrinkCompensation.Decision(null, -1, (double)w, commonZ, false), "applied", Text(w, 2));
    }

    private static bool SourcesConsistent(DimensionCalibrationInputs x)
    {
        var all = new SortedSet<int>(x.Plate);
        for (int o = 0; o < x.UsedPerObject.Length; o++)
        {
            var union = new SortedSet<int>(x.Own[o]);
            union.UnionWith(x.Other[o]);
            if (!union.SetEquals(x.UsedPerObject[o]))
            {
                return false;
            }

            all.UnionWith(union);
        }

        return all.SetEquals(x.UsedAll);
    }

    internal static decimal RoundDecimal(double value, int digits)
    {
        decimal scale = 1m;
        for (int i = 0; i < digits; i++)
        {
            scale *= 10m;
        }

        decimal d = (decimal)value * scale;
        bool negative = d < 0;
        if (negative)
        {
            d = -d;
        }

        // 中点远离 0：对绝对值取 floor(m + 1/2)（唯一舍入入口 Rounding.HalfUp）。
        int[] bits = decimal.GetBits(d);
        int exponent = (bits[3] >> 16) & 0xFF;
        Int128 mantissa = ((Int128)(uint)bits[2] << 64) | ((Int128)(uint)bits[1] << 32) | (uint)bits[0];
        Int128 den = 1;
        for (int i = 0; i < exponent; i++)
        {
            den *= 10;
        }

        decimal rounded = (decimal)Numerics.Rounding.HalfUp(mantissa, den) / scale;
        return negative ? -rounded : rounded;
    }

    /// <summary>定点文本：不变区域、去掉末尾 0、至少 1 位整数；<c>-0</c> 写 <c>0</c>。</summary>
    internal static string Text(decimal value, int digits) =>
        value == 0m ? "0" : value.ToString(digits == 2 ? "0.##" : "0.###", CultureInfo.InvariantCulture);

    /// <summary>s_o 的显示值（2 位小数）。</summary>
    private static string Round(double value, int digits) => Text(RoundDecimal(value, digits), digits);
}
