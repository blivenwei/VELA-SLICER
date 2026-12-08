using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Pipeline;

/// <summary>耗材收缩补偿：照 OrcaSlicer v2.5.0 真正缩放几何。判定照 <c>Print::update_shrinkage_compensation</c>：全部耗材两键都相同时用该值；否则 U_all
/// 上两键都相同时用该值；否则不缩放并告警。缩放照 <c>get_matrix_with_applied_shrinkage_compensation</c>：XY 绕实例原点缩放、XY 平移不缩放，Z 平移随之缩放；系数为 100 / 值。施加在
/// <see cref="M4Inputs"/> 的第二遍准备中（越床筛选与 P0 放置之前）。</summary>
internal static class ShrinkCompensation
{
    /// <summary>两键（XY、Z）。</summary>
    internal static readonly string[] Keys = ["filament_shrink", "filament_shrinkage_compensation_z"];

    private const double MinPercent = 50;   // 〔Lix PrintConfig.cpp：min 50、max 150；超出时 validate 拒切〕
    private const double MaxPercent = 150;

    /// <summary>
    /// 判定结果：<see cref="ProblemKey"/> 非 null 时为第一个读不出或超出 50–150 的键与该耗材（0 起，P2 回退）。否则 <see cref="XyPercent"/>、
    /// <see cref="ZPercent"/> 为施加的值（%；不施加时为 100）；<see cref="Mismatch"/> 为真表示因取值不同而不施加（P2 发 <c>W-SLC-SHRINK-MISMATCH</c>）。
    /// </summary>
    internal readonly record struct Decision(string? ProblemKey, int ProblemFilament, double XyPercent, double ZPercent, bool Mismatch)
    {
        /// <summary>两键都为 100%（不缩放；含回退与不一致）。</summary>
        public bool IsIdentity => XyPercent == 100 && ZPercent == 100;

        public double XyScale => 100.0 / XyPercent;

        /// <summary>Z 缩放系数 100 / 值。</summary>
        public double ZScale => 100.0 / ZPercent;
    }

    /// <summary>按耗材判定。整键缺失取原版缺省 100%。每个耗材（用到与否）的值须读得出且在 50–150 之内（原版 <c>validate</c> 超出即拒切）。之后：全部耗材两键都相同 → 施加；否则
    /// <paramref name="usedAll"/> 上相同 → 施加（U_all 为空时不施加）；否则不施加、<see cref="Decision.Mismatch"/>。U_all 中不小于耗材数的号（混色槽号）照原版 <c>get_at</c>
    /// 取第 0 个耗材的值。</summary>
    internal static Decision Decide(ConfigView view, FilamentMap map, IReadOnlyList<int> usedAll, int filamentCount)
    {
        ArgumentNullException.ThrowIfNull(usedAll);
        (double[] Xy, double[] Z)? values = Values(view, map, filamentCount, out Decision? problem);
        return values is { } v ? Choose(v.Xy, v.Z, usedAll) : problem!.Value;
    }

    /// <summary>两键逐耗材的值（%；整键缺失取 100），<see cref="Decide"/> 的前半；某耗材读不出或超出 50–150 时返回 null，<paramref name="problem"/> 为回退的判定。</summary>
    internal static (double[] Xy, double[] Z)? Values(ConfigView view, FilamentMap map, int filamentCount, out Decision? problem)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(map);
        int n = Math.Max(1, filamentCount);
        var values = new double[Keys.Length][];
        for (int k = 0; k < Keys.Length; k++)
        {
            string key = Keys[k];
            values[k] = new double[n];
            if (view.GetText(key).Status == ReadStatus.Missing)
            {
                Array.Fill(values[k], 100.0);
                continue;
            }

            for (int f = 0; f < n; f++)
            {
                ConfigRead<ConfigNumberValue> read = view.GetFilamentNumber(key, f, map.ToolOf(new FilamentId(f)).Value);
                if (read.Status != ReadStatus.Ok || !(read.Value.Value >= MinPercent && read.Value.Value <= MaxPercent))
                {
                    problem = new Decision(key, f, 100, 100, false);
                    return null;
                }

                values[k][f] = read.Value.Value;
            }
        }

        problem = null;
        return (values[0], values[1]);
    }

    internal static Decision Choose(IReadOnlyList<double> xy, IReadOnlyList<double> z, IReadOnlyList<int> usedAll)
    {
        ArgumentNullException.ThrowIfNull(xy);
        ArgumentNullException.ThrowIfNull(z);
        ArgumentNullException.ThrowIfNull(usedAll);
        bool all = true;
        for (int f = 1; f < xy.Count && all; f++)
        {
            all = xy[f] == xy[0] && z[f] == z[0];
        }

        if (all)
        {
            return new Decision(null, -1, xy[0], z[0], false);
        }

        int At(int f) => f >= 0 && f < xy.Count ? f : 0;
        if (usedAll.Count == 0)
        {
            return new Decision(null, -1, 100, 100, true);
        }

        int first = At(usedAll[0]);
        for (int i = 1; i < usedAll.Count; i++)
        {
            int f = At(usedAll[i]);
            if (xy[f] != xy[first] || z[f] != z[first])
            {
                return new Decision(null, -1, 100, 100, true);
            }
        }

        return new Decision(null, -1, xy[first], z[first], false);
    }

    internal static Scene Apply(Scene scene, Decision d)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (d.ProblemKey is not null || d.Mismatch || d.IsIdentity)
        {
            throw new ArgumentException("shrinkage compensation is applied only for a decided, non-identity factor", nameof(d));
        }

        double s = d.XyScale, z = d.ZScale;
        var objects = new List<ModelObject>(scene.Objects.Count);
        foreach (ModelObject obj in scene.Objects)
        {
            var instances = new List<Instance>(obj.Instances.Count);
            foreach (Instance inst in obj.Instances)
            {
                instances.Add(inst with { Transform = Scale(inst.Transform, s, z) });
            }

            objects.Add(new ModelObject(obj.Id, obj.Name, obj.Parts, instances, obj.Settings, ScaleRanges(obj.HeightRanges, z), ScaleProfile(obj.LayerHeightProfile, z), obj.BrimPoints));
        }

        return new Scene(scene.Style, objects, scene.Plates, scene.Report, scene.Features, scene.PlateSettings, scene.Package, scene.SourceFormat)
        {
            GeneratorApplication = scene.GeneratorApplication,
            GeneratorOrcaSlicer = scene.GeneratorOrcaSlicer,
            CustomGcodes = scene.CustomGcodes,
            EmbossNotices = scene.EmbossNotices,
        };
    }

    /// <summary>diag(s, s, z) 左乘变换（列向量约定 S·A）：行向量矩阵的第 j 列乘 s_j；XY 平移不变、Z 平移乘 z（原版先把 XY 平移置零、缩放后加回）。</summary>
    internal static AffineRaw Scale(AffineRaw m, double s, double z) => new(
        m.M00 * s, m.M01 * s, m.M02 * z,
        m.M10 * s, m.M11 * s, m.M12 * z,
        m.M20 * s, m.M21 * s, m.M22 * z,
        m.M30, m.M31, m.M32 * z);

    internal static IReadOnlyList<HeightRange> ScaleRanges(IReadOnlyList<HeightRange> ranges, double z)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        if (ranges.Count == 0)
        {
            return ranges;
        }

        var result = new List<HeightRange>(ranges.Count);
        foreach (HeightRange r in ranges)
        {
            result.Add(r with { MinNm = ScaleNm(r.MinNm, z), MaxNm = ScaleNm(r.MaxNm, z) });
        }

        return result;
    }

    /// <summary>层高曲线 (z, h) 平铺：z 乘 Z 系数、h 不变〔OrcaSlicer Slicing.cpp〕。</summary>
    internal static IReadOnlyList<long> ScaleProfile(IReadOnlyList<long> profile, double z)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.Count == 0)
        {
            return profile;
        }

        var result = new long[profile.Count];
        for (int i = 0; i < profile.Count; i++)
        {
            result[i] = i % 2 == 0 ? ScaleNm(profile[i], z) : profile[i];
        }

        return result;
    }

    private static long ScaleNm(long v, double z) => Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway(v * z);
}
