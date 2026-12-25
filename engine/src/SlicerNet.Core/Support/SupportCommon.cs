using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Support;

/// <summary>各支撑样式共用的尾段（原版共用段〔Lix：SupportCommon.cpp〕）：界面 / 过渡层投影、首层法兰与物体 brim 区、不重叠断言。有机树与普通支撑共用，由调用方给出投影窗口、规整函数与障碍。按原版阶段级行为自写，
/// 不翻译代码。</summary>
internal static class SupportCommon
{
    /// <summary>在池化工作区上求一次几何（调用方持有工作区池与取消标记）。</summary>
    internal delegate PolygonSet GeoRun(Func<SupportGeo, PolygonSet> body);

    internal static readonly SupportAreaUse[] Uses = [SupportAreaUse.Interface, SupportAreaUse.BottomContact, SupportAreaUse.Transition, SupportAreaUse.Base];

    /// <summary>原版 <c>ClipperSafetyOffset</c>（合并同层同高支撑区时的外扩量，斜接上限 3）。</summary>
    internal const long MergeSafetyOffsetNm = 10;

    /// <summary>同层两块支撑区合并成一块出线〔Lix：SupportCommon.cpp <c>union_safety_offset</c>〕：两块都非空时取并集外扩 10 nm（斜接 3），使只隔一道 ≤ 20 nm 缝的两块并成一块；
    /// 有一块为空时原样返回另一块（原版只合并两块都非空的层）。</summary>
    internal static PolygonSet MergeSameLayer(SupportGeo g, PolygonSet a, PolygonSet b) =>
        a.Count == 0 ? b : b.Count == 0 ? a : g.Offset(g.Union([a, b]), MergeSafetyOffsetNm, JoinKind.Miter, 3.0);

    /// <summary>一层四种用途的区域（互不相交）。</summary>
    internal sealed class LayerAreas
    {
        public PolygonSet Interface = PolygonSet.Empty;
        public PolygonSet BottomContact = PolygonSet.Empty;
        public PolygonSet Transition = PolygonSet.Empty;
        public PolygonSet Base = PolygonSet.Empty;

        public PolygonSet Get(SupportAreaUse u) => u switch
        {
            SupportAreaUse.Interface => Interface,
            SupportAreaUse.BottomContact => BottomContact,
            SupportAreaUse.Transition => Transition,
            _ => Base,
        };

        public void Set(SupportAreaUse u, PolygonSet s)
        {
            switch (u)
            {
                case SupportAreaUse.Interface: Interface = s; break;
                case SupportAreaUse.BottomContact: BottomContact = s; break;
                case SupportAreaUse.Transition: Transition = s; break;
                default: Base = s; break;
            }
        }

        public bool IsEmpty => Interface.Count == 0 && BottomContact.Count == 0 && Transition.Count == 0 && Base.Count == 0;
    }

    /// <summary>
    /// 界面投影窗口（层数）：顶部接触向下 <see cref="CfgTop"/> 层内投影，其中最远的 <see cref="BaseTop"/> 层为过渡（<see cref="OnlyTop"/> = 其余）；底部接触向上
    /// <see cref="NBot"/> 层内（含本层）投影，近处 <see cref="OnlyBot"/> 层为界面、其余 <see cref="BaseBot"/> 层为过渡。
    /// 底部接触所在层本身不出线（有机树的底部接触只是投影种子，照原版）。<see cref="AllTransitionWhenNoOnlyTop"/>：<see cref="OnlyTop"/> = 0 且有过渡层时顶部投影全部为过渡（原版
    /// top_interface_z = −∞；普通支撑用）。
    /// </summary>
    internal readonly record struct InterfaceWindow(int CfgTop, int BaseTop, int OnlyTop, int NBot, int BaseBot, int OnlyBot, bool AllTransitionWhenNoOnlyTop = false);

    /// <summary>界面区的规整（原版按样式：grid 为 <c>union_safety_offset</c>，其余为闭运算 + 外平滑）。参数为几何、待并的接触区、镜像线距（线距 / 密度）。</summary>
    internal delegate PolygonSet Regularizer(SupportGeo g, List<PolygonSet> parts, long mirrorSpacing);

    /// <summary>
    /// 按原版 generate_interface_layers 把顶部接触 <paramref name="top"/>、底部接触 <paramref name="bottom"/> 投影到各层并与基体 <paramref name="bases"/>
    /// 求交，写入 <paramref name="areas"/> 的四种用途。
    /// <paramref name="topPre"/> / <paramref name="basePre"/> 为预先放置的界面 / 过渡（有机树顶盖），并入、不被基体裁剪。<paramref name="topProjected"/>：
    /// 向下投影用的顶部接触（缺省同 <paramref name="top"/>；普通支撑 snug 为接触层的悬垂区）。
    /// <paramref name="contactOnly"/>：写入"本层有顶部接触、而投影来的界面 / 过渡都为空"的层（原版只有顶部接触的层），底部接触由调用方另扣。<paramref name="merged"/>：写入顶部接触并入的同层界面，
    /// 供接触环扣除区用。
    /// </summary>
    internal static void ProjectInterfaces(
        LayerAreas[] areas, PolygonSet[] top, PolygonSet[] bottom, PolygonSet[] bases, PolygonSet[] topPre, PolygonSet[] basePre,
        InterfaceWindow w, Regularizer regularize, long mirTop, long mirBot, GeoRun ops, ParallelOptions parallel, PolygonSet[]? topProjected = null,
        bool[]? contactOnly = null, PolygonSet[]? merged = null)
    {
        PolygonSet[] topSrc = topProjected ?? top;
        int n = areas.Length;
        int cfgTop = w.CfgTop, baseTop = w.BaseTop, onlyTop = w.OnlyTop, nBot = w.NBot, onlyBot = w.OnlyBot;
        Parallel.For(0, n, parallel, k =>
        {
            var topI = new List<PolygonSet>();
            var topT = new List<PolygonSet>();
            if (cfgTop > 0)
            {
                for (int kk = k; kk <= Math.Min(n - 1, k + cfgTop); kk++)
                {
                    if (topSrc[kk].Count > 0)
                    {
                        (baseTop > 0 && (kk - k > onlyTop || (onlyTop == 0 && w.AllTransitionWhenNoOnlyTop)) ? topT : topI).Add(topSrc[kk]);
                    }
                }
            }

            var botI = new List<PolygonSet>();
            var botT = new List<PolygonSet>();
            if (nBot > 0)
            {
                for (int kk = Math.Max(0, k - (nBot - 1)); kk <= k; kk++)
                {
                    if (bottom[kk].Count > 0)
                    {
                        (k - kk < onlyBot ? botI : botT).Add(bottom[kk]);
                    }
                }
            }

            PolygonSet b = bases[k];
            bool topTyped = topI.Count > 0 || topPre[k].Count > 0;
            PolygonSet iface = ops(g =>
            {
                PolygonSet proj = g.Intersect(g.Union([regularize(g, botI, mirBot), regularize(g, topI, mirTop)]), b);
                return g.Union([proj, topPre[k]]);
            });
            b = ops(g => g.Difference(b, iface));
            PolygonSet trans = ops(g =>
            {
                PolygonSet proj = g.Intersect(g.Union([regularize(g, botT, mirBot), regularize(g, topT, mirTop)]), b);
                return g.Difference(g.Union([proj, basePre[k]]), iface);
            });
            b = ops(g => g.Difference(b, trans));
            if (contactOnly is not null)
            {
                contactOnly[k] = top[k].Count > 0 && iface.Count == 0 && trans.Count == 0;
            }

            LayerAreas a = areas[k];
            if (topTyped)
            {
                a.Interface = ops(g => MergeSameLayer(g, top[k], iface)); // 顶部接触并入同层界面（原版 top_contact_layer.merge(interface_layer)）
                if (merged is not null)
                {
                    merged[k] = iface;
                }
            }
            else
            {
                a.Interface = top[k];
                a.BottomContact = ops(g => g.Difference(iface, top[k]));
            }

            a.Transition = ops(g => g.Difference(g.Difference(trans, a.Interface), a.BottomContact));
            a.Base = ops(g => g.Difference(g.Difference(g.Difference(b, a.Interface), a.BottomContact), a.Transition));
        });
    }

    /// <summary>第 0 层首层法兰（无筏）〔Lix：SupportCommon.cpp 无筏分支〕：基体按 <c>raft_first_layer_expansion</c> 分 max(5, ⌈外扩 / 首层线宽⌉) 步外扩（斜接），每步减去
    /// <paramref name="trim"/>（物体首层 ⊕ 首层间隙 ∪ 外部障碍与阻断区，由调用方给出）；最后各用途减去物体 brim 区 <paramref name="brim"/>（先外扩再扣）。</summary>
    internal static void Flange(LayerAreas a, PolygonSet trim, PolygonSet brim, long expansion, long firstLayerLineWidthNm, Func<PolygonSet, PolygonSet> removeTiny, GeoRun ops)
    {
        if (a.Base.Count > 0)
        {
            PolygonSet b = a.Base;
            if (expansion > 0)
            {
                long lw = Math.Max(1, firstLayerLineWidthNm);
                int steps = Math.Max(5, (int)((expansion + lw - 1) / lw));
                long step = expansion / steps;
                for (int i = 0; i < steps && step > 0; i++)
                {
                    PolygonSet cur = b;
                    b = ops(g => g.Difference(g.Offset(cur, step, JoinKind.Miter, 3.0), trim));
                }
            }
            else
            {
                // 不外扩时同样按首层间隙等扣一次（原版 raft = diff(raft, trimming)）。
                PolygonSet cur = b;
                b = ops(g => g.Difference(cur, trim));
            }

            PolygonSet others = ops(g => g.Offset(g.Union([a.Interface, a.BottomContact, a.Transition]), TreeGeometry.EpsilonNm, JoinKind.Square, 2.0));
            a.Base = ops(g => removeTiny(g.Difference(b, others)));
        }

        // brim 区在法兰外扩之后扣（原版先外扩再扣 brim〔Lix：SupportCommon.cpp〕；先扣会让法兰重新长进 brim 保留区）。
        if (brim.Count > 0)
        {
            foreach (SupportAreaUse u in Uses)
            {
                PolygonSet r = a.Get(u);
                a.Set(u, ops(g => removeTiny(g.Difference(r, brim))));
            }
        }
    }

    /// <summary>物体 brim 区（本物体首层 lslices <paramref name="outline"/>；原版只对本物体〔Lix：SupportCommon.cpp〕，他实例的 brim 估计已在外部障碍中）。</summary>
    internal static PolygonSet BrimZone(PolygonSet outline, BrimZoneMode mode, long brimObjectGapNm, GeoRun ops)
    {
        long gap = Math.Max(0, brimObjectGapNm);
        return mode switch
        {
            BrimZoneMode.None => PolygonSet.Empty,
            BrimZoneMode.OuterAndInner => ops(g => g.Offset(outline, gap, JoinKind.Square, 2.0)),
            _ => ops(g =>
            {
                var outer = new List<Point2[]>();
                var holes = new List<Point2[]>();
                for (int i = 0; i < outline.Count; i++)
                {
                    outer.Add(outline[i].Outer.ToArray());
                    for (int h = 0; h < outline[i].HoleCount; h++)
                    {
                        Point2[] ring = outline[i].Hole(h).ToArray();
                        Array.Reverse(ring);
                        holes.Add(ring);
                    }
                }

                PolygonSet filled = g.UnionRings(outer);
                if (mode == BrimZoneMode.Outer)
                {
                    // 只外圈：逐多边形外扩外轮廓、扣回原孔，再求并（原版保留原孔〔Lix：SupportCommon.cpp〕；孔填满会删光孔内的支撑首层）。
                    var parts = new List<PolygonSet>(outline.Count);
                    for (int i = 0; i < outline.Count; i++)
                    {
                        PolygonSet contour = g.UnionRings([outline[i].Outer.ToArray()]);
                        var ownHoles = new List<Point2[]>();
                        for (int h = 0; h < outline[i].HoleCount; h++)
                        {
                            Point2[] ring = outline[i].Hole(h).ToArray();
                            Array.Reverse(ring);
                            ownHoles.Add(ring);
                        }

                        PolygonSet grown = g.Offset(contour, gap, JoinKind.Round, 3.0, 100_000);
                        parts.Add(ownHoles.Count == 0 ? grown : g.Difference(grown, g.UnionRings(ownHoles)));
                    }

                    return g.Union(parts);
                }

                // 只内孔：外轮廓（孔填满）减去孔 ⊖ gap，孔内沿孔边留出 gap。
                PolygonSet holeArea = g.UnionRings(holes);
                return g.Difference(filled, g.Offset(holeArea, -gap, JoinKind.Round, 3.0, 100_000));
            }),
        };
    }

    /// <summary><see cref="ObjectClearance"/> 的圆弧容差（弦高上限，nm）。</summary>
    internal const long ClearanceArcToleranceNm = 1_000;

    /// <summary>
    /// 不重叠断言对本物体的障碍：轮廓 ⊕ <paramref name="gapNm"/>，圆角（D-SUP-001 第 4x 节）。断言的不变式是"支撑区上任何一点到未简化轮廓的距离 ≥ 间距"，
    /// 障碍即轮廓与半径为间距的圆盘之和。圆弧为内接多边形（弦高 ≤ <see cref="ClearanceArcToleranceNm"/>），结果不超出该和（内核的平坦化与短边抽稀各在 1 µm 上下，远小于断言容差）。
    /// 不用方接 / 斜接：缺省内核把转角离 180° 不到 2.56° 的凹尖当作要连接的顶点，方接与超限的斜接在尖端前方补一个方帽，帽角离尖端 √2·间距，
    /// 生成侧（Clipper1 通道）没有这个帽，断言会把间距之外的支撑判成重叠。
    /// </summary>
    internal static PolygonSet ObjectClearance(SupportGeo g, PolygonSet outline, long gapNm) =>
        g.Offset(outline, gapNm, JoinKind.Round, 3.0, ClearanceArcToleranceNm);

    /// <summary>测试用（生产恒为 0，nm）：各不重叠断言对本物体的间距另加这个量。断言的间距于是大于生成侧留出的间距，支撑成为真违例，
    /// 用来分别走严格模式（抛）与生产模式（削）两条路。</summary>
    internal static readonly AsyncLocal<long> TestAssertExtraClearanceNm = new();

    /// <summary>不重叠断言对本物体的间距：<paramref name="xyNm"/>；首层取 min(首层间隙, xy)（S-SUP-002 3.4.7；S-SUP-003 6.1）。</summary>
    internal static long AssertClearanceNm(bool firstLayer, long firstLayerGapNm, long xyNm) =>
        (firstLayer ? Math.Min(Math.Max(0, firstLayerGapNm), xyNm) : xyNm) + TestAssertExtraClearanceNm.Value;

    /// <summary>
    /// 不重叠断言的执行（S-SUP-001 第 6 节第 2 条；ADR-057 4.2 <c>E-SELFCHECK.support_overlap</c>）。严格模式（测试 / CI，
    /// <see cref="Pipeline.Warnings.SelfCheckWarnings.Strict"/>）违例即抛（失败 70）。生产中违例的层交给 <paramref name="trim"/>：各用途减去断言判它的那份障碍
    /// （支撑只会变小），返回削掉的面积（nm²）；削后复判，仍违例照旧抛。返回削过的层（层序），<paramref name="printZ"/> 给出各层层顶 Z。
    /// </summary>
    internal static List<SupportOverlapTrim> EnforceNoOverlap(int n, Func<int, bool> violates, Func<int, double> trim, Func<int, long> printZ, ParallelOptions parallel)
    {
        if (Pipeline.Warnings.SelfCheckWarnings.Strict)
        {
            AssertNoOverlap(n, violates, parallel);
            return [];
        }

        var removed = new double?[n];
        AssertNoOverlap(
            n,
            k =>
            {
                if (!violates(k))
                {
                    return false;
                }

                removed[k] = trim(k);
                return violates(k);
            },
            parallel);
        var trims = new List<SupportOverlapTrim>();
        for (int k = 0; k < n; k++)
        {
            if (removed[k] is double area)
            {
                trims.Add(new SupportOverlapTrim(k, printZ(k), area));
            }
        }

        return trims;
    }

    /// <summary>
    /// 把一层各用途进入障碍的部分削掉：<see cref="LayerOverlaps"/> 判哪份障碍就减哪份（首层基体减 <paramref name="body"/>，其余减 <paramref name="all"/>()）。
    /// 返回削掉的面积（nm²）。
    /// </summary>
    internal static double CutOverlap(LayerAreas a, bool firstLayer, PolygonSet body, Func<PolygonSet> all, GeoRun ops)
    {
        double removed = 0;
        PolygonSet? allOnce = null;
        foreach (SupportAreaUse u in Uses)
        {
            PolygonSet r = a.Get(u);
            if (r.Count == 0)
            {
                continue;
            }

            PolygonSet kept = Cut(r, firstLayer && u == SupportAreaUse.Base ? body : allOnce ??= all(), ops);
            removed += TreeGeometry.Area(r) - TreeGeometry.Area(kept);
            a.Set(u, kept);
        }

        return removed;
    }

    /// <summary>一块支撑区减去障碍，去掉面积 &lt; (0.001 mm)² 的碎片。</summary>
    internal static PolygonSet Cut(PolygonSet region, PolygonSet obstacle, GeoRun ops) => ops(g => TreeShaping.RemoveTiny(g.Difference(region, obstacle)));

    internal static void AssertNoOverlap(int n, Func<int, bool> violates, ParallelOptions parallel)
    {
        CancellationToken ct = parallel.CancellationToken;
        var bad = new bool[n];
        var errors = new Exception?[n];
        Parallel.For(0, n, parallel, k =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                bad[k] = violates(k);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors[k] = ex; // 按层序重抛：与顺序判定时先到的那一层一致
            }
        });
        for (int k = 0; k < n; k++)
        {
            if (errors[k] is Exception ex)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
            }

            if (bad[k])
            {
                throw new Pipeline.PipelineFailureException(
                    "support overlaps the object or another instance at layer " + (k + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + " (S-SUP-001 6.2; S-SUP-002 6.3)");
            }
        }
    }

    /// <summary>
    /// 一层的不重叠判定：各用途与障碍按容差 <paramref name="tol"/> 不重叠。首层基体（<paramref name="firstLayer"/> 且用途为基体，法兰）只对 <paramref name="body"/>
    /// 判，其余对 <paramref name="all"/>()（body ∪ 轮廓间隙）判；两种障碍各只求一次并集与 Inset（<paramref name="insetBody"/> / <paramref name="insetAll"/> 为预算值，可为 null）。
    /// </summary>
    internal static bool LayerOverlaps(
        LayerAreas a, bool firstLayer, PolygonSet body, Func<PolygonSet> all, PolygonSet? bodyAll, PolygonSet? insetBody, PolygonSet? insetAll, long tol)
    {
        if (a.IsEmpty)
        {
            return false;
        }

        foreach (SupportAreaUse u in Uses)
        {
            PolygonSet r = a.Get(u);
            if (r.Count == 0)
            {
                continue;
            }

            bool bare = firstLayer && u == SupportAreaUse.Base;
            PolygonSet bodyU, insetU;
            if (bare)
            {
                bodyU = body;
                insetU = insetBody ??= RegionChecks.InsetForOverlap(body, tol);
            }
            else
            {
                bodyU = bodyAll ??= all();
                insetU = insetAll ??= RegionChecks.InsetForOverlap(bodyU, tol);
            }

            if (RegionChecks.OverlapsBeyondTolerance(r, bodyU, insetU, tol))
            {
                return true;
            }
        }

        return false;
    }
}
