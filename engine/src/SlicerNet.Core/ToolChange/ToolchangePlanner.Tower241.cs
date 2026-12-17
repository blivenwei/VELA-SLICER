using System;
using System.Collections.Generic;
using System.Numerics;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Geo.Region.Clipper;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 官方 2.4.1 普通塔生成器的逐层规划（规划几何）。只在内部开关 <see cref="TowerGenerator.Official241"/> 时走这里；缺省（Lix）一支不经过本文件。
/// 照译〔2.4.1 GCode/WipeTower2.cpp 的 generate_new / tool_change_new / toolchange_unload_new / toolchange_wipe_new / get_next_pos /
/// finish_layer_new / finish_block / rectangle_fill_box〕：判定与行数照原版的 float 运算串，塔局部坐标按 float 求后逐点取到 nm（差 ≤ float 末位）。
/// </summary>
internal static partial class ToolchangePlanner
{
    private const int Iron241Feed = 600;

    /// <summary>官方生成器跨层沿用的状态（原版 <c>m_left_to_right</c>、<c>m_y_shift</c>，都不按层复位）。</summary>
    private sealed class Tower241State
    {
        public bool LeftToRight = true;   // hpp 347
        public float YShift;              // 1456：初值 0

        /// <summary>逐层墙缺口点（<c>get_all_wall_skip_points</c>，只在开墙缺口时求）。</summary>
        public List<System.Numerics.Vector2>[]? SkipPoints;
    }

    /// <summary>塔局部 float 路径的记录器：同原版 <c>WipeTowerWriter2</c> 的当前位置与 F，产出 <see cref="TowerItem"/>（nm）。</summary>
    private sealed class Rec241
    {
        private readonly Func<float, float, Point2> _p;
        private long _w;
        private readonly long _h;
        private readonly bool _first;
        private readonly FilamentSettings _fil;
        private readonly double _k;
        private readonly double _scale;
        private readonly int _travelFallback;
        private int _feed;

        public Rec241(Func<float, float, Point2> p, float x, float y, long w, long h, bool first, FilamentSettings fil, double k, double scale, int travelFallback, int feed = 0)
        {
            _p = p;
            X = x;
            Y = y;
            _w = w;
            _h = h;
            _first = first;
            _fil = fil;
            _k = k;
            _scale = scale;
            _travelFallback = travelFallback;
            _feed = feed;
        }

        public List<TowerItem> Items { get; } = [];

        /// <summary>挤出线宽（nm）。塔宽线时非首层的墙与稀疏网格临时改成封顶宽（D-TCO-041 C），位置与行距仍按原线宽。</summary>
        public long Width
        {
            get => _w;
            set => _w = value;
        }

        public float X { get; private set; }

        public float Y { get; private set; }

        public long ESum { get; private set; }

        public TowerMotionFamily Family { get; set; }

        public Point2 Pos => _p(X, Y);

        public Point2 At(float x, float y) => _p(x, y);

        /// <summary>空移（<paramref name="f"/> = 0：不写 F，沿用当前 F）。不动时不写。</summary>
        public void Travel(float x, float y, int f = 0)
        {
            Point2 a = Pos, b = _p(x, y);
            X = x;
            Y = y;
            if (f > 0)
            {
                _feed = f;
            }

            if (a == b)
            {
                return;
            }

            Items.Add(f > 0 ? TowerItem.Move(Family, [b], f) : TowerItem.MoveInherit(Family, [b], _feed > 0 ? _feed : _travelFallback));
        }

        /// <summary>挤出一段（<paramref name="f"/> = 0：沿用当前 F）；E 按本记录器的线宽、层厚、耗材与系数（P8 同一函数）。</summary>
        public void Extrude(float x, float y, int f = 0, bool separateFeed = false)
        {
            Point2 a = Pos, b = _p(x, y);
            X = x;
            Y = y;
            if (f > 0)
            {
                _feed = f;
            }

            if (a == b)
            {
                return;
            }

            TowerItem item = TowerItem.Extrude(Family, TowerPath(a, b, _w, _h, _first), _feed > 0 ? _feed : _travelFallback);
            if (_scale != 1.0)
            {
                item = item.WithFlowScale(_scale);
            }

            Items.Add(separateFeed ? item.WithSeparateFeed() : item);
            ESum = checked(ESum + ExtrusionMath.FilamentLengthNm(a, b, _w, _h, _fil, _k));
        }

        /// <summary>闭合四边形（<c>rectangle</c> 的 4 条边写成一个闭合挤出项，起于 <paramref name="corners"/>[0]）。</summary>
        public void Loop(Point2[] corners, int f)
        {
            if (f > 0)
            {
                _feed = f;
            }

            Items.Add(TowerItem.Extrude(Family, new ExtrusionPath(corners, closed: true, _w, _h, ExtrusionRole.PrimeTower, _first, default, source: null), _feed > 0 ? _feed : _travelFallback));
            long sum = 0;
            for (int i = 0; i < corners.Length; i++)
            {
                sum = checked(sum + ExtrusionMath.FilamentLengthNm(corners[i], corners[(i + 1) % corners.Length], _w, _h, _fil, _k));
            }

            ESum = checked(ESum + sum);
        }

        public void SetPos(float x, float y)
        {
            X = x;
            Y = y;
        }

        public void Retract(TowerItemKind kind, long eNm, int f)
        {
            if (eNm > 0)
            {
                Items.Add(TowerItem.EOnly(kind, Family, eNm, f));
                _feed = f;
            }
        }

        public void Raw(TowerItem item) => Items.Add(item);
    }

    /// <summary>
    /// 冲刷行逐行 F：照 <c>toolchange_wipe_new</c> 先按官方目标速度求爬升（首层或“跳过稀疏层且此前已换刀 ≤ 1 次”取首层速度，
    /// 否则 min(<c>wipe_tower_max_purge_speed</c>, 稀疏填充速度（≤ 0 时 80））；<c>Contact</c> 换刀取 20 mm/s），再逐行按本库的体积流量上限封顶
    /// （冲刷 1.0 × mvs 按 w·h·f 截面、软料 0.9 × mvs；官方写出器逐行按 1.0 × mvs、实际截面封顶）。塔宽线快起步：起步曲线 "0.5,1"，非首层目标 = 流量上限。
    /// 返回（挤出行的 F，不封顶的爬升 F：起擦回铁平终点的空移用，官方 travel 不封顶）。
    /// </summary>
    private static (int[] Rows, int[] Ramp) WipeFeeds241(ToolChangeSettings s, FilamentId to, long w, long h, bool first, double fx, double k, bool slowFirst, bool solidTool, int rows)
    {
        bool firstLike = first || (slowFirst && s.SparseLayersSkipped);
        if (!solidTool && TowerPrime.Speeds(s, to, TowerSizer.CrossSection(w, h) * ExactRational.FromDouble(k * fx), firstLike) is not null)
        {
            int[] s2 = WipeFeeds(s, to, w, h, first, fx, k, slowFirst, rows);
            return (s2, s2);
        }

        // 体积流量上限（同 PurgeSpeed 的两条，不含速度项）：1.0 × mvs ÷ (w·h·f)；软料再 ≤ 0.9 × mvs ÷ (k·A)·÷ f。
        ExactRational f = ExactRational.FromDouble(fx);
        ExactRational cap = ExactRational.FromDouble(s.Filament(to).MaxVolumetricSpeed)
            * ExactRational.FromInt(BigInteger.Pow(10, 12)) / (ExactRational.FromInt((BigInteger)w * h) * f);
        if (IsSoft(s, to))
        {
            cap = ExactRational.Min(cap, SoftCap(s, to, new ExactRational(9, 10), w, h, first) / f);
        }

        // 塔宽线快起步：非首层、非接触换刀的目标 = min(流量上限, 机器最高速)，不受 wipe_tower_max_purge_speed 与稀疏填充速度限制。
        ExactRational target = solidTool ? ExactRational.FromInt(20)
            : firstLike ? ExactRational.FromDouble(s.InitialLayerSpeedOf(to))
            : FlowOnlyTarget(s, to, first) ? ExactRational.Min(cap, ExactRational.FromDouble(s.MachineMaxSpeedMmS))
            : ExactRational.Min(ExactRational.FromDouble(s.WipeTowerMaxPurgeSpeed), ExactRational.FromDouble(s.SparseInfillSpeedOf(to) is var sv && sv > 0 ? sv : 80));
        int[] ramp = PurgeFeeds(target, rows, s.WideFastPurge);

        long capFeed = (cap * ExactRational.FromInt(60)).HalfUpToInt64();
        int capF = (int)Math.Clamp(capFeed, 1, int.MaxValue);
        var feeds = new int[rows];
        for (int i = 0; i < rows; i++)
        {
            feeds[i] = Math.Min(ramp[i], capF);
        }

        return (feeds, ramp);
    }

    /// <summary>一段块填充（原版 <c>finish_block</c> / <c>finish_block_solid</c> / <c>finish_layer_new</c> 的填充框）。</summary>
    private sealed record Fill241(List<TowerItem> Items, int[] Marks, Point2 Start, Point2 End);

    /// <summary>
    /// 一个塔层（官方生成器）。<paramref name="t"/> 为塔层序号（= 原版 <c>m_cur_layer_id</c>）；<paramref name="outer"/> 为全塔墙中心线矩形（塔局部原点 = 左下角）。
    /// </summary>
    private static TowerLayer BuildTowerLayer241(
        int t, int outputLayer, long z, long h, List<int> evs, List<EventDraft> drafts, FilamentId fc, int closureAfter, Tower241Plan plan, Tower241State st,
        RectNm outer, long towerHeight, TowerWidths[] widths, long wMax, ToolChangeSettings s, long firstBrimExtentCenterNm, bool solubleNext,
        int toolchangesBefore, bool prevInterface)
    {
        float w = plan.PositionWidth, width = plan.Width, towerDepth = plan.Depth;
        float depth = plan.LayerDepth[t];
        if (depth < w)
        {
            // 原版整层跳过：只在全塔没有换刀时出现（筏强制的无换刀塔）；暂不支持。
            throw new NotSupportedException("official 2.4.1 tower generator: a tower layer shallower than one perimeter width (tower without tool changes) is not supported yet (D-TCO-033 stage 1)");
        }

        int m = plan.Categories.Length;
        if (m == 1 && depth < towerDepth - w)
        {
            // 单块时本层居中（y_shift 对齐到 w；条件不成立时沿用上一层的值）。
            st.YShift = Tower241Float.AlignRound((towerDepth - depth) / 2f, w);
        }

        float yShift = st.YShift;
        Point2 P(float x, float y) => new(outer.MinX + Tower241Plan.Nm(x), outer.MinY + Tower241Plan.Nm(y + yShift));

        bool first = t == 0;
        double k = first ? s.TowerFlowFactorFirstLayer : s.TowerFlowFactor;
        var cursor = (float[])plan.BlockStart.Clone();     // reset_block_status
        var lastTo = new FilamentId?[m];
        var lastNozzle = new FilamentId?[m];
        var bands = new TowerBand[evs.Count];
        var bandEnd = new Point2[evs.Count];
        var unloadEnd = new Point2[evs.Count];
        FilamentId? finalTool = evs.Count > 0 ? drafts[evs[^1]].To : null;

        // ---- 墙框（finish_layer_new）：单块取本层深 + w，多块取全塔深 D；align_perimeter 对齐到 w 的整数倍。
        float boxH = m == 1 ? depth + w : towerDepth;
        (float down, float up) = Tower241Float.AlignPerimeter(0f, boxH, w, towerDepth, yShift);
        var frame = new RectNm(outer.MinX, outer.MinY + Tower241Plan.Nm(down + yShift), outer.MaxX, outer.MinY + Tower241Plan.Nm(up + yShift));

        // 收尾段（墙）生成时写出器的位置：finish_layer_new 的 set_initial_position（m_left_to_right ? 填充框 ru : lu）。
        // 收尾段在插入点那一刻生成，所以按那时的 m_left_to_right 与当前耗材所在块的当前位置求；有换刀的层不写填充，墙从这里起。
        Point2? anchor = null;
        System.Numerics.Vector2? anchorLocal = null;
        Point2 Anchor(FilamentId tool)
        {
            int kb = plan.BlockOf(plan.FilamentCategory[tool.Value]);
            if (kb < 0 && m == 1)
            {
                kb = 0;
            }

            float y0 = kb >= 0 ? cursor[kb] : w;
            float fillDepth = MathF.Max(0f, MathF.Max(0f, depth - plan.ToolchangesDepth(t)) - w);
            float yTop = y0 + fillDepth;
            float xa = st.LeftToRight ? w + (width - (2 * w)) : w;
            anchorLocal = new System.Numerics.Vector2(xa, yTop);
            return P(xa, yTop);
        }

        if (closureAfter < 0 && evs.Count > 0)
        {
            anchor = Anchor(drafts[evs[0]].From);
        }

        for (int i = 0; i < evs.Count; i++)
        {
            EventDraft e = drafts[evs[i]];
            TowerEvent te = plan.Events[t][i];
            if (te.From != e.From || te.To != e.To)
            {
                throw new InvalidOperationException("official 2.4.1 tower plan out of step with the tool change events");
            }

            Tower241Float.Change ch = plan.Changes[t][i];
            Tower241Float.ChangeInputs ci = plan.Inputs[t][i];
            int ka = plan.BlockOf(plan.FilamentCategory[e.From.Value]), kc = plan.BlockOf(plan.FilamentCategory[e.To.Value]);
            if (ka < 0 || kc < 0)
            {
                throw new InvalidOperationException("tower category block missing for a tool change (D-TCO-033)");
            }

            bool solidNozzle = plan.Types[ka][t] == TowerBlockLayerType.Contact;
            bool solidTool = plan.Types[kc][t] == TowerBlockLayerType.Contact;
            TowerWidths wf = widths[e.From.Value], wt = widths[e.To.Value];
            FilamentSettings ff = s.Filament(e.From), ft = s.Filament(e.To);

            // ---- 卸料（toolchange_unload_new）：线宽 w_r，框 X 偏移 x₀ = w + (w_r − w)/2，Y 起于换出块的当前位置 + (w_r − w)/2，高 d_r。
            float lw = ci.RammingLineWidth;
            float x0 = w + ((lw - w) / 2);
            float boxW = width - (2 * x0);
            int lines = (int)MathF.Ceiling(ch.RammingLength / boxW);
            float dyU = lw * 1f;
            dyU = first ? dyU : dyU * ci.ExtraSpacing;
            float ldY = cursor[ka] + ((lw - w) / 2);
            float ruY = ldY + ch.RammingDepth;
            var urec = new Rec241(P, x0, ldY, wf.Wu, h, first, ff, k, 1.0, TravelFeed(s, e.From)) { Family = TowerMotionFamily.Unload };
            Point2 entry = urec.Pos;
            int unloadRows = 0;
            Point2[] unloadWipe = [];
            if (lines > 0)
            {
                int feedU = UnloadFeed(s, e.From, wf.Wu, h, first);
                float xl = x0, xr = x0 + boxW;
                if (solidNozzle)
                {
                    lines = (int)Math.Floor(Tower241Float.Epsilon + (double)((ruY - ldY + ((lw - w) / 2f)) / lw));
                }

                bool ltr = true;
                for (int r = 0; ; r++)
                {
                    // ram(x1, x2)：先零长度带 F 到 x1，再挤到 x2。
                    urec.Travel(ltr ? xl : xr, urec.Y);
                    urec.Extrude(ltr ? xr : xl, urec.Y, feedU, separateFeed: true);
                    unloadRows++;
                    if (r == lines - 1)
                    {
                        break;
                    }

                    if (urec.Y + dyU - ruY + ((lw + w) / 2) > (float)Tower241Float.Epsilon)
                    {
                        break;
                    }

                    urec.Travel(urec.X, urec.Y + dyU);
                    ltr = !ltr;
                }

                cursor[ka] += ch.RammingDepth;
                lastNozzle[ka] = e.From;
                st.LeftToRight = ltr;
                // 擦嘴路径：末点 → 沿末行反向到塔边（m_left_to_right ? (0, y) : (塔宽, y)；换刀回抽沿它擦）。
                unloadWipe = [urec.Pos, urec.At(ltr ? 0f : width, urec.Y)];
            }

            unloadEnd[i] = urec.Pos;

            // ---- 冲刷（tool_change_new + toolchange_wipe_new）：框 X ∈ [w, W − w]，Y 起于换入块的当前位置，高 d_w。
            float wipeDepth = ch.RequiredDepth - ch.RammingDepth;
            float bxl = w, bxr = w + (width - (2 * w));
            float bld = cursor[kc], blu = cursor[kc] + wipeDepth;
            (float sx, float sy) = NextPos241(t, bxl, bxr, bld, ch.WipeLength, ci);
            bool slowFirst = (long)toolchangesBefore + i <= 1;
            float flow = first ? 1.18f : ci.ExtraFlow;
            var wrec = new Rec241(P, sx, sy, wt.W, h, first, ft, k * flow, flow, TravelFeed(s, e.To)) { Family = TowerMotionFamily.Purge };
            Point2 start = wrec.Pos;
            float dy = (first ? ci.ExtraFlow : ci.ExtraSpacingWipe) * ci.ToWidth;
            float toWipe = solidTool ? float.MaxValue : ch.WipeLength;
            bool wltr = ((t + 3) % 4) >= 2;
            bool fromUp = t % 2 == 1;
            int maxRows = Math.Max(1, (int)Math.Min(1_000_000f, (wipeDepth / dy) + 4f));
            (int[] feeds, int[] rampFeeds) = WipeFeeds241(s, e.To, wt.W, h, first, ci.ExtraFlow, k, slowFirst, solidTool, maxRows);
            int ironFrom = -1, ironCount = 0;
            TowerItem[] boxStart = [];
            int wipeRows = 0;
            for (int r = 0; ; r++)
            {
                int feed = feeds[Math.Min(r, feeds.Length - 1)];
                if (r == 0 && s.WallGap)
                {
                    float rowEnd = wltr ? bxr : bxl;
                    if (!solidTool && !s.SkipTowerIroning)   // 试验开关打开时不起擦（照 Bambu H3C should_line_ironing = false）
                    {
                        // 起擦：沿行向挤出 ≤ 3 mm → 回抽 → 退回 1.5L（F600）→ 前进 0.5L（F240）→ 以起点为中心的方形螺旋 → 回铁平终点 → 恢复。
                        float sign = wltr ? 1f : -1f;
                        float iron = 3f;
                        float dx = rowEnd - wrec.X;
                        if (MathF.Abs(dx) < iron)
                        {
                            iron = MathF.Abs(dx);
                        }

                        wrec.Family = TowerMotionFamily.WipeStart;
                        wrec.Extrude(wrec.X + (sign * iron), wrec.Y, feed);
                        int retractF = Feed(ExactRational.FromDouble(ft.RetractSpeed));
                        wrec.Retract(TowerItemKind.Retract, ft.RetractLengthNm, retractF);
                        ironFrom = wrec.Items.Count;
                        wrec.Family = TowerMotionFamily.WipeStartIroning;
                        wrec.Travel(wrec.X - (sign * 1.5f * iron), wrec.Y, Iron241Feed);
                        wrec.Travel(wrec.X + (sign * 0.5f * iron), wrec.Y, WipeReturnFeed);
                        float px = wrec.X + (sign * 1f * iron), py = wrec.Y;
                        Point2 c = wrec.Pos;
                        Point2[]? spiral = IroningSpiral(c, 1, wMax, s.Tower(e.To).TowerIroningAreaMm2);
                        if (spiral is { Length: > 0 })
                        {
                            wrec.Raw(TowerItem.Move(TowerMotionFamily.WipeStartIroning, spiral, Iron241Feed));
                        }

                        // 回铁平终点按爬升速度（官方 travel 不按体积流量封顶）。
                        wrec.Travel(px, py, Math.Min(rampFeeds[0], TravelFeed(s, e.To)));
                        ironCount = wrec.Items.Count - ironFrom;

                        // 越出塔占地外缘时的退化写法：起点周围的方框，按本层墙框裁剪（同 Lix 一支）。
                        Point2 p3 = wrec.Pos;
                        long bx0 = Math.Max(c.X - WipeBoxHalfNm, frame.MinX), bx1 = Math.Min(c.X + WipeBoxHalfNm, frame.MaxX);
                        long by0 = Math.Max(c.Y - WipeBoxHalfNm, frame.MinY), by1 = Math.Min(c.Y + WipeBoxHalfNm, frame.MaxY);
                        boxStart =
                        [
                            TowerItem.Move(TowerMotionFamily.WipeStart, [new(bx0, by0), new(bx1, by0), new(bx1, by1), new(bx0, by1), new(bx0, by0)], WipeBoxFeed),
                            TowerItem.Move(TowerMotionFamily.WipeStart, [p3], WipeReturnFeed),
                        ];
                        if (spiral is null)
                        {
                            wrec.Items.RemoveRange(ironFrom, ironCount);
                            wrec.Items.AddRange(boxStart);
                            ironFrom = -1;
                            ironCount = 0;
                            boxStart = [];
                        }

                        wrec.Family = TowerMotionFamily.WipeStart;
                        wrec.Retract(TowerItemKind.Deretract, ft.RetractLengthNm, retractF);
                        wrec.Family = TowerMotionFamily.Purge;
                    }

                    wrec.Extrude(rowEnd, wrec.Y, feed);
                }
                else
                {
                    wrec.Extrude(wltr ? bxr : bxl, wrec.Y, feed);
                }

                wipeRows++;
                if (!fromUp && (wrec.Y + dy - (float)Tower241Float.Epsilon > blu - w))
                {
                    break;   // 下一行放不下
                }

                if (fromUp && (wrec.Y - dy + (float)Tower241Float.Epsilon) < bld)
                {
                    break;   // 2605–2606
                }

                toWipe -= bxr - bxl;
                if (toWipe < Tower241Float.WtEpsilon)
                {
                    break;
                }

                wrec.Extrude(wrec.X, fromUp ? wrec.Y - dy : wrec.Y + dy);
                wltr = !wltr;
            }

            // 擦嘴路径：末点 → 沿行向到塔边；换入耗材不是本层最后一次换入时行向再翻一次。
            Point2[] exitWipe = [wrec.Pos, wrec.At(!wltr ? width : 0f, wrec.Y)];
            if (e.To != finalTool)
            {
                wltr = !wltr;
            }

            st.LeftToRight = wltr;
            cursor[kc] += wipeDepth;
            lastTo[kc] = e.To;
            bandEnd[i] = wrec.Pos;

            long eReqU = e.UnloadMm3 > 0 ? ExtrusionMath.VolumeToFilamentNm(e.UnloadMm3, ff) : 0;
            long eReqW = ExtrusionMath.VolumeToFilamentNm(e.WipeMm3, ft);
            long depthNm = checked(Tower241Plan.Nm(ch.RammingDepth) + Tower241Plan.Nm(wipeDepth));
            long puNm = Tower241Plan.Nm(dyU), sjNm = Tower241Plan.Nm(dy);
            TowerItem[] unloadItems = [.. urec.Items];
            TowerItem[] wipeItems = [.. wrec.Items];
            bands[i] = new TowerBand(
                evs[i], entry, start, start, depthNm, depthNm, wf.Wu, puNm, unloadRows, wt.W, sjNm, wipeRows, eReqU, eReqW,
                ExtrusionMath.FilamentLengthNm(Tower241Plan.Nm(boxW), wf.Wu, h, ff, k), ExtrusionMath.FilamentLengthNm(Tower241Plan.Nm(bxr - bxl), wt.W, h, ft, k * flow),
                urec.ESum, wrec.ESum, unloadItems, wipeItems)
            {
                ExitWipe = exitWipe,
                UnloadWipe = unloadWipe,
                ToolContact = solidTool,
                FromWidthNm = wf.W,
                IroningFrom = ironFrom,
                IroningCount = ironCount,
                IroningFallback = boxStart,
                // 官方擦够 wipe_length（或写满框）即停：写出少于本库冲刷量时照经典带的带顶截停报黄，不静默减量。
                TopStopped = !solidTool && wrec.ESum < eReqW,
                // 卸料框放不下规划行数时官方写到框顶即停，Contact 块按框高改行数：卸料线宽比 < 1 时可少于卸料量。
                // 照出，写出器只核写出 ≈ 计划、少于要求量时报黄。按满行写出时 n_r = ⌈L ÷ b⌉ 行不会少于卸料量，所以只看写出量。
                UnloadTopStopped = urec.ESum < eReqU,
            };
            e.Band = i;
            e.BandStart = start;
            if (i == closureAfter)
            {
                anchor = Anchor(e.To);
            }
        }

        if (evs.Count == 0)
        {
            anchor = Anchor(fc);
        }

        // ---- 墙耗材与块填充（generate_new 3580–3722）。
        FilamentId? wall = WallFilament241(evs, drafts, s);
        var regions = new List<int>();
        var sparse = new List<TowerItem>();
        TowerWidths wc = widths[fc.Value];
        bool closureFirst = first || (long)toolchangesBefore + closureAfter + 1 <= 1;
        var postUnload = new List<Fill241>[evs.Count];
        var postWipe = new List<Fill241>[evs.Count];
        var toClosure = new List<Fill241>();
        bool anyTyped = false;
        for (int b = 0; b < m; b++)
        {
            anyTyped |= plan.Types[b][t] != TowerBlockLayerType.Normal;
        }

        if (wall is null && !anyTyped)
        {
            // 无换刀层、各块 Normal：收尾段带整层填充（finish_layer_new(true, true)）。
            int feed = BlockFillFeed(s, fc, wc.W, h, first, closureFirst, prevInterface);
            toClosure.AddRange(LayerFills241(plan, t, P, cursor, fc, wc.W, h, first, closureFirst, solubleNext, feed, s, st));
        }
        else
        {
            FilamentId effWall = wall ?? fc;   // 无换刀层有非 Normal 块：墙耗材取当前耗材
            int kFirst = evs.Count > 0 ? plan.BlockOf(plan.FilamentCategory[drafts[evs[0]].From.Value]) : -1;
            for (int b = 0; b < m; b++)
            {
                if ((double)cursor[b] + Tower241Float.Epsilon >= plan.BlockStart[b] + plan.BlockLayerDepth[b][t] - w)
                {
                    continue;   // 免填
                }

                FilamentId f = lastTo[b] ?? lastNozzle[b] ?? (evs.Count > 0 && b == kFirst ? drafts[evs[0]].From : effWall);
                TowerBlockLayerType type = plan.Types[b][t];
                bool solid = type is TowerBlockLayerType.Contact or TowerBlockLayerType.ContactUp or TowerBlockLayerType.Solid;
                long wfil = widths[f.Value].W;
                int feed = BlockFillFeed(s, f, wfil, h, first, first, prevInterface);
                Fill241 fill = solid
                    ? SolidBlock241(plan, b, t, P, cursor[b], f, wfil, h, first, type is TowerBlockLayerType.Contact or TowerBlockLayerType.ContactUp ? Math.Min(feed, ContactFeed) : feed, s, st)
                    : NormalBlock241(plan, b, t, P, cursor[b], f, wfil, h, first, solubleNext, feed, s, st);

                // 接入位置：f 本层有换入 → 接在它第一次换入的冲刷之后；本块本层没有换入且 f 有换出 → 接在它第一次换出的卸料之后（后建的在前）；否则并入收尾段。
                int bi = evs.FindIndex(ei => drafts[ei].To == f);
                if (bi >= 0)
                {
                    (postWipe[bi] ??= []).Add(fill);
                    continue;
                }

                bi = lastTo[b] is null ? evs.FindIndex(ei => drafts[ei].From == f) : -1;
                if (bi >= 0)
                {
                    (postUnload[bi] ??= []).Insert(0, fill);
                    continue;
                }

                toClosure.Add(fill);
            }
        }

        for (int i = 0; i < evs.Count; i++)
        {
            if (postUnload[i] is null && postWipe[i] is null)
            {
                continue;
            }

            (TowerItem[] uItems, int[] uMarks, _, TowerPiece241[] uPieces) = Chain241(postUnload[i], unloadEnd[i]);
            (TowerItem[] wItems, int[] wMarks, Point2? wEnd, TowerPiece241[] wPieces) = Chain241(postWipe[i], bandEnd[i]);
            bands[i] = bands[i].WithBlockFills(uItems, uMarks, wItems, wMarks, wItems.Length > 0 ? FillExitWipe(wItems.AsSpan()) : null, uPieces, wPieces);
            if (wEnd is Point2 we)
            {
                bandEnd[i] = we;
            }
        }

        // 块填充并入收尾段（emit_finish_blocks_for_wall 的 merge_tcr(finish_layer_tcr, 块填充)）：写在墙与 brim 之后，各段是独立的塔段文本，
        // 第一段从收尾段的终点接。无换刀层、各块 Normal 的整层填充是收尾段自身的一部分（finish_layer_new(true, true)），仍在墙前。
        bool fillsAfterWall = toClosure.Count > 0 && !(wall is null && !anyTyped);
        Point2? before = closureAfter >= 0 ? bandEnd[closureAfter] : null;
        Point2? cEnd = null;
        if (!fillsAfterWall)
        {
            (TowerItem[] cItems, int[] cMarks, cEnd, _) = Chain241(toClosure, evs.Count == 0 ? anchor : before);
            sparse.AddRange(cItems);
            regions.AddRange(cMarks);
        }

        // 墙的起点：无换刀层的整层填充写完处；其余为收尾段的初始位置（finish_layer_new 在块填充之前生成）。
        Point2? here = evs.Count == 0 && !fillsAfterWall ? cEnd ?? anchor : anchor;

        // ---- 墙与 brim 的速度：finish_layer_new 的 feedrate（首层取首层速度，否则 min(最大冲刷速度, 稀疏填充速度)），再按现有上限封顶。
        ExactRational closure = closureFirst && !first
            ? ExactRational.Min(ClosureSpeed(s, fc, wc.W, h, false), ExactRational.FromDouble(s.InitialLayerSpeedOf(fc)))
            : ClosureSpeed(s, fc, wc.W, h, first);
        int wallFeed = Feed(closureFirst ? closure : ExactRational.Min(closure, ExactRational.FromDouble(s.SparseInfillSpeedOf(fc) is var sv && sv > 0 ? sv : 80)));
        var walls = new List<TowerItem>();
        var brim = new List<TowerItem>();
        int nb;
        if (s.Outline.WallType != TowerWallType.Cone && !s.ArcFitting)
        {
            nb = WallAndBrim241(plan, st, t, z, towerHeight, down, up, yShift, outer, here, closureFirst, first, wc.W, h, wallFeed, s, fc, walls, brim,
                evs.Count == 0 && !fillsAfterWall && cEnd is not null ? null : anchorLocal);
        }
        else
        {
            // 锥形墙与圆弧拟合（B-01 不用）仍是现有写法。
            nb = WallAndBrimCurrent(plan, t, z, towerHeight, outer, frame, bands, here, closureFirst, first, wc, h, wMax, wallFeed, s, fc, firstBrimExtentCenterNm, walls, brim);
        }

        TowerPiece241[]? pieces = null;
        if (fillsAfterWall)
        {
            // 第一段块填充从收尾段（墙、brim）的终点接（merge_tcr 的 first.end_pos）。
            (TowerItem[] fItems, int[] fMarks, _, pieces) = Chain241(toClosure, LastPoint241(brim) ?? LastPoint241(walls) ?? here);
            sparse.AddRange(fItems);
            regions.AddRange(fMarks);
        }

        return new TowerLayer(
            t + 1, outputLayer, z, h, evs.Count > 0 ? TowerLayerKind.Toolchange : TowerLayerKind.Sparse, 1, fc, wc.W, nb,
            bands, [.. sparse], [.. walls], [.. brim])
        {
            Body = frame,
            SparseMarkerIndex = -1,
            SparseRegions = [.. regions],
            SparsePieces241 = pieces,
            FillsAfterWall241 = fillsAfterWall,
            // 收尾段的起点（set_initial_position）：墙从这里起的收尾段（不带整层填充）照原版先空移到这里、段头之后再到墙的起点。
            MergeStart241 = fillsAfterWall || toClosure.Count == 0 ? anchor : null,
        };
    }

    /// <summary>
    /// 官方墙与 brim：墙多边形（肋 / 矩形、倒圆）、缺口（<c>get_wall_skip_points</c> + <c>contrust_gap_for_skip_points</c>）、<c>generate_path</c> 写法
    /// （离当前位置最近的段起、断开处回抽 → F600 空移 → 恢复），brim 每圈为上一圈的 Miter 外扩。
    /// 圈数：首层 int((b + p/2) ÷ p)；非首层本层规划深与首层不同时 0，否则 min(圈数, int(3 ÷ p)) − 层号（官方不读倒角开关与最大倒角宽配置）。返回 brim 圈数。
    /// </summary>
    private static int WallAndBrim241(
        Tower241Plan plan, Tower241State st, int t, long z, long towerHeight, float down, float up, float yShift, RectNm outer, Point2? here, bool closureFirst, bool first,
        long lineWidth, long h, int feed, ToolChangeSettings s, FilamentId fc, List<TowerItem> walls, List<TowerItem> brim, System.Numerics.Vector2? hereLocal = null)
    {
        // 写出器收到的是 unscaled<float>(点) = float(点) × float(SCALING_FACTOR)〔generate_path、polygon〕，再加 y_shift。
        Point2 ToBed(C1.IntPoint p) => new(outer.MinX + Tower241Plan.Nm((float)p.X * (float)Type1.Type1Geometry.ScalingFactor),
            outer.MinY + Tower241Plan.Nm(((float)p.Y * (float)Type1.Type1Geometry.ScalingFactor) + yShift));
        System.Numerics.Vector2 ToLocal(Point2 p) => new(Tower241Planner.F(p.X - outer.MinX), Tower241Planner.F(p.Y - outer.MinY) - yShift);

        bool rib = s.Outline.WallType == TowerWallType.Rib;
        var box = new Tower241Wall.Box(down, up, plan.Width);
        List<C1.IntPoint> wall = Tower241Wall.WallPolygon(box, rib, s.Outline.Fillet, plan.Depth, plan.RibWidth, plan.RibLength,
            Tower241Planner.F(z), Tower241Planner.F(towerHeight), yShift);
        List<List<C1.IntPoint>> pieces;
        List<C1.IntPoint> insertSkip;
        if (s.WallGap)
        {
            st.SkipPoints ??= Tower241Wall.SkipPoints(plan, s.TowerInterface is not null);
            pieces = Tower241Wall.Gap(wall, st.SkipPoints[t], plan.Width, 2.5f * plan.PositionWidth, out insertSkip);
        }
        else
        {
            pieces = [Type1.Type1Geometry.ToPolyline(wall)];
            insertSkip = wall;
        }

        var bedPieces = new List<Point2[]>(pieces.Count);
        foreach (List<C1.IntPoint> pl in pieces)
        {
            bedPieces.Add(pl.ConvertAll(ToBed).ToArray());
        }

        // 起段照 generate_path 的 get_closet_idx：局部 float 坐标（unscaled<float>）的平方距离，严格小于才换（平局取先出现的段）。
        int? startSegment = null;
        if (here is Point2 hp)
        {
            System.Numerics.Vector2 anchor = hereLocal ?? ToLocal(hp);
            float best = float.MaxValue;
            int k = 0;
            foreach (List<C1.IntPoint> pl in pieces)
            {
                for (int i = 0; i + 1 < pl.Count; i++, k++)
                {
                    float d = Type1.Type1Geometry.SquaredNorm(Type1.Type1Geometry.UnscaledF(pl[i]) - anchor);
                    if (d < best)
                    {
                        best = d;
                        startSegment = k;
                    }
                }
            }
        }

        // 塔宽线：非首层的外墙按封顶宽写（D-TCO-041 C，Bambu 2.9.2.62 WipeTower.cpp 4259–4272）；brim 与倒角圈仍按墙耗材线宽。
        long cappedWall = first ? 0 : GridCap241(s, fc, lineWidth);
        long drawnWall = cappedWall > 0 ? cappedWall : lineWidth;
        WriteGappedWall(walls, bedPieces, here, drawnWall, h, first, feed, s.Filament(fc), arcFitting: false, startSegment: startSegment);

        float spacing = Tower241Planner.F(lineWidth) - (Tower241Planner.F(h) * (float)(1.0 - (Math.PI / 4)));
        if (first && s.FirstLayerFill)
        {
            // 试验开关（D-TCO-041 D）：首层墙内除补挤区外的空隙用同心圈填满〔Bambu 2.9.2.62 WipeTower.cpp 4291–4338〕。
            FirstLayerVoidFill241(plan, insertSkip, spacing, lineWidth, h, feed, TravelFeed(s, fc), LastPoint(walls, here), ToBed, ToLocal, walls);
        }

        int loops = (int)((Tower241Planner.F(s.PrimeTowerBrimWidthNm) + (spacing / 2f)) / spacing);
        if (!closureFirst)
        {
            loops = plan.LayerDepth[t] != plan.LayerDepth[0] ? 0 : Math.Min(loops, (int)(3f / spacing)) - t;
        }

        if (loops <= 0)
        {
            return 0;
        }

        Point2? pos = LastPoint(walls, here);
        System.Numerics.Vector2 cur = pos is Point2 pp ? ToLocal(pp) : default;
        List<C1.IntPoint> ring = insertSkip;
        long delta = (long)(spacing / (float)Type1.Type1Geometry.ScalingFactor);
        // 外墙按封顶宽写时，第一圈按两种宽度的平均求圈距贴住墙（Bambu 2.9.2.62 WipeTower.cpp 4351–4356）。
        long delta0 = cappedWall > 0
            ? (long)(((0.5f * (Tower241Planner.F(drawnWall) + Tower241Planner.F(lineWidth))) - (Tower241Planner.F(h) * (float)(1.0 - (Math.PI / 4)))) / (float)Type1.Type1Geometry.ScalingFactor)
            : delta;
        for (int i = 0; i < loops; i++)
        {
            ring = Clipper1Ops.RawOffset([ring], i == 0 ? delta0 : delta, C1.JoinType.jtMiter, Clipper1Ops.DefaultMiterLimit)[0];   // offset(const Polygon&) = raw_offset（不求并）〔ClipperUtils.cpp〕
            List<C1.IntPoint> path = Tower241Wall.PolygonPath(ring, cur);
            if (path.Count < 2)
            {
                continue;
            }

            Point2[] bed = path.ConvertAll(ToBed).ToArray();
            brim.Add(TowerItem.MoveInherit(TowerMotionFamily.Brim, [bed[0]], TravelFeed(s, fc)));
            brim.Add(TowerItem.Extrude(TowerMotionFamily.Brim, new ExtrusionPath(bed, closed: false, lineWidth, h, ExtrusionRole.PrimeTower, first, default, source: null), feed));
            cur = Type1.Type1Geometry.UnscaledF(path[^1]);
        }

        return loops;
    }

    /// <summary>
    /// 首层墙内空隙的同心圈（D-TCO-041 D）〔Bambu 2.9.2.62 WipeTower.cpp 4291–4338，原版只在开侧刮时做〕：补挤区 = 各块本层带
    /// X ∈ [w, W − w]、Y ∈ [块起点, 块起点 + 本层块深 − w]，外扩一个圈距；空隙 = 墙多边形内缩一个圈距 − 补挤区；面积小于圈距² 的岛与孔丢掉；
    /// 每轮写各岛的外轮廓与孔（离当前位置最近的段起，空移后挤出），再整体内缩一个圈距，至多 200 轮。线宽、流量、速度同墙。
    /// </summary>
    private static void FirstLayerVoidFill241(
        Tower241Plan plan, List<C1.IntPoint> wall, float step, long lineWidth, long h, int feed, int travelFeed, Point2? pos,
        Func<C1.IntPoint, Point2> toBed, Func<Point2, System.Numerics.Vector2> toLocal, List<TowerItem> walls)
    {
        if (!(step > 0f) || wall.Count < 3)
        {
            return;
        }

        float w = plan.PositionWidth;
        static long Sc(float v) => (long)(v / (float)Type1.Type1Geometry.ScalingFactor);
        var purged = new List<List<C1.IntPoint>>();
        for (int b = 0; b < plan.Categories.Length; b++)
        {
            float y0 = plan.BlockStart[b], y1 = plan.BlockStart[b] + plan.BlockLayerDepth[b][0] - w;
            if (y1 - y0 <= Tower241Float.WtEpsilon)
            {
                continue;
            }

            long x0 = Sc(w), x1 = Sc(plan.Width - w);
            purged.Add([new C1.IntPoint(x0, Sc(y0)), new C1.IntPoint(x1, Sc(y0)), new C1.IntPoint(x1, Sc(y1)), new C1.IntPoint(x0, Sc(y1))]);
        }

        float stepScaled = step / (float)Type1.Type1Geometry.ScalingFactor;
        List<List<C1.IntPoint>> grown = purged.Count == 0 ? [] : Clipper1Ops.Offset(purged, stepScaled, C1.JoinType.jtMiter, Clipper1Ops.DefaultMiterLimit);
        List<List<C1.IntPoint>> inner = Clipper1Ops.Offset([wall], -stepScaled, C1.JoinType.jtMiter, Clipper1Ops.DefaultMiterLimit);
        PolygonSet voids = Clipper1Ops.FromPaths(Clipper1Ops.Boolean(C1.ClipType.ctDifference, inner, grown));
        double minArea = (double)stepScaled * stepScaled;
        voids = RemoveSmallAndSmallHoles(voids, minArea);
        System.Numerics.Vector2 cur = pos is Point2 pp ? toLocal(pp) : default;
        for (int guard = 0; guard < 200 && voids.Count > 0; guard++)
        {
            for (int i = 0; i < voids.Count; i++)
            {
                Polygon island = voids[i];
                cur = VoidLoop241(Clipper1Ops.ToPath(island.Outer), cur, lineWidth, h, feed, travelFeed, toBed, walls);
                for (int k = 0; k < island.HoleCount; k++)
                {
                    cur = VoidLoop241(Clipper1Ops.ToPath(island.Hole(k)), cur, lineWidth, h, feed, travelFeed, toBed, walls);
                }
            }

            voids = RemoveSmallAndSmallHoles(Clipper1Ops.OffsetExUnited(voids, -stepScaled, JoinKind.Miter, Clipper1Ops.DefaultMiterLimit, 0), minArea);
        }
    }

    private static System.Numerics.Vector2 VoidLoop241(
        List<C1.IntPoint> ring, System.Numerics.Vector2 cur, long lineWidth, long h, int feed, int travelFeed, Func<C1.IntPoint, Point2> toBed, List<TowerItem> walls)
    {
        List<C1.IntPoint> path = Tower241Wall.PolygonPath(ring, cur);
        if (path.Count < 2)
        {
            return cur;
        }

        Point2[] bed = path.ConvertAll(q => toBed(q)).ToArray();
        walls.Add(TowerItem.MoveInherit(TowerMotionFamily.Wall, [bed[0]], travelFeed));
        walls.Add(TowerItem.Extrude(TowerMotionFamily.Wall, new ExtrusionPath(bed, closed: false, lineWidth, h, ExtrusionRole.PrimeTower, true, default, source: null), feed));
        return Type1.Type1Geometry.UnscaledF(path[^1]);
    }

    /// <summary>原版 <c>remove_small_and_small_holes</c>：|外轮廓面积 − 孔面积| &lt; <paramref name="minArea"/> 的岛整个丢掉，余下岛中面积 &lt; <paramref name="minArea"/> 的孔丢掉。</summary>
    private static PolygonSet RemoveSmallAndSmallHoles(PolygonSet set, double minArea)
    {
        var kept = new List<(Point2[] Outer, Point2[][] Holes)>(set.Count);
        for (int i = 0; i < set.Count; i++)
        {
            Polygon p = set[i];
            double area = Math.Abs(RingArea(p.Outer));
            var holes = new List<Point2[]>(p.HoleCount);
            for (int k = 0; k < p.HoleCount; k++)
            {
                double ha = Math.Abs(RingArea(p.Hole(k)));
                area -= ha;
                if (ha >= minArea)
                {
                    holes.Add(p.Hole(k).ToArray());
                }
            }

            if (Math.Abs(area) >= minArea)
            {
                kept.Add((p.Outer.ToArray(), [.. holes]));
            }
        }

        return kept.Count == 0 ? PolygonSet.Empty : PolygonSet.Create(kept);
    }

    private static double RingArea(ReadOnlySpan<Point2> r)
    {
        double sum = 0;
        for (int i = 0; i < r.Length; i++)
        {
            Point2 a = r[i], b = r[(i + 1) % r.Length];
            sum += ((double)a.X * b.Y) - ((double)b.X * a.Y);
        }

        return sum / 2.0;
    }

    /// <summary>
    /// 官方塔位〔2.4.1：generate_support_wall_new 的 <c>m_rib_offset</c> = −(首层墙线包围盒最小点)；GCode.cpp 塔点 = 局部 + 塔位 + m_rib_offset〕：
    /// 墙中心线矩形 R 的左下角 = 配置塔位 − 首层墙线（含缺口切开后的各段）包围盒最小点。锥形墙仍用现有放置；首层塔深 &lt; w（无换刀塔）时不改。
    /// </summary>
    private static TowerPlacement? Placement241(Tower241Plan plan, ToolChangeSettings s, Slicing.TaskTranslation tr, TowerPlacement current, long towerHeight, long firstThickness)
    {
        if (s.Outline.WallType == TowerWallType.Cone || plan.LayerDepth.Length == 0 || plan.LayerDepth[0] < plan.PositionWidth)
        {
            return null;
        }

        float w = plan.PositionWidth;
        float boxH = plan.Categories.Length == 1 ? plan.LayerDepth[0] + w : plan.Depth;
        (float down, float up) = Tower241Float.AlignPerimeter(0f, boxH, w, plan.Depth, 0f);
        var box = new Tower241Wall.Box(down, up, plan.Width);
        List<C1.IntPoint> wall = Tower241Wall.WallPolygon(box, s.Outline.WallType == TowerWallType.Rib, s.Outline.Fillet, plan.Depth, plan.RibWidth, plan.RibLength,
            Tower241Planner.F(firstThickness), Tower241Planner.F(towerHeight), 0f);
        List<List<C1.IntPoint>> pieces = s.WallGap
            ? Tower241Wall.Gap(wall, Tower241Wall.SkipPoints(plan, s.TowerInterface is not null)[0], plan.Width, 2.5f * w, out _)
            : [Type1.Type1Geometry.ToPolyline(wall)];
        long minX = long.MaxValue, minY = long.MaxValue;
        foreach (List<C1.IntPoint> pl in pieces)
        {
            foreach (C1.IntPoint q in pl)
            {
                minX = Math.Min(minX, q.X);
                minY = Math.Min(minY, q.Y);
            }
        }

        if (minX == long.MaxValue)
        {
            return null;
        }

        Point2 o = tr.ToInternal(new Point2(TowerFootprint.BedNm(s.TowerXMm), TowerFootprint.BedNm(s.TowerYMm)));
        RectNm r0 = current.R;
        // m_rib_offset = −unscaled<float>(包围盒最小点)：float(整数) × float(SCALING_FACTOR)。
        long offX = Tower241Plan.Nm((float)minX * (float)Type1.Type1Geometry.ScalingFactor);
        long offY = Tower241Plan.Nm((float)minY * (float)Type1.Type1Geometry.ScalingFactor);
        var r = new RectNm(o.X - offX, o.Y - offY, o.X - offX + r0.Width, o.Y - offY + r0.Depth);
        long wallOff = TowerFootprint.WallOffset(plan.PositionWidth > 0 ? Tower241Plan.Nm(plan.PositionWidth) : 0);
        return current with { Inner = r.Expand(-wallOff), R = r, Delta = new Point2(minX, minY) };
    }

    /// <summary>锥形墙与圆弧拟合时的墙与 brim（现有写法，第 1 期的做法；B-01 不用）。</summary>
    private static int WallAndBrimCurrent(
        Tower241Plan plan, int t, long z, long towerHeight, RectNm outer, RectNm frame, TowerBand[] bands, Point2? here, bool closureFirst, bool first,
        TowerWidths wc, long h, long wMax, int wallFeed, ToolChangeSettings s, FilamentId fc, long firstBrimExtentCenterNm, List<TowerItem> walls, List<TowerItem> brim)
    {
        Point2[] outline = LayerOutline241(outer, frame, s, towerHeight, z);
        List<Point2[]>? pieces = null;
        if (s.WallGap && bands.Length > 0)
        {
            long cx = (outer.MinX + outer.MaxX) / 2;
            var gaps = new TowerWallGap.GapPoint[bands.Length];
            for (int b = 0; b < bands.Length; b++)
            {
                Point2 g = bands[b].Entry;
                g = new Point2(g.X, Math.Clamp(g.Y, frame.MinY + 1, frame.MaxY - 1));
                gaps[b] = new TowerWallGap.GapPoint(g, g.X <= cx ? -1 : 1);
            }

            pieces = TowerWallGap.Cut(outline, gaps, HalfOf(5 * wMax));
        }

        if (s.Outline.WallType == TowerWallType.Cone && closureFirst && ConeInfill(outline, frame, TowerFootprint.BrimPitch(wc.W, h)) is { Count: > 0 } coneLines)
        {
            pieces = [[.. outline, outline[0]], .. coneLines];
        }

        if (pieces is null && s.ArcFitting)
        {
            pieces = [[.. outline, outline[0]]];
        }

        // 塔宽线：非首层外墙按封顶宽写（D-TCO-041 C）；锥形墙首层的锥内线不在此列（首层不封顶）。
        long cappedWall = first ? 0 : GridCap241(s, fc, wc.W);
        long drawnWall = cappedWall > 0 ? cappedWall : wc.W;
        if (pieces is null)
        {
            walls.Add(TowerItem.Extrude(TowerMotionFamily.Wall, new ExtrusionPath(StartNearest(outline, here), closed: true, drawnWall, h, ExtrusionRole.PrimeTower, first, default, source: null), wallFeed));
        }
        else
        {
            WriteGappedWall(walls, pieces, here, drawnWall, h, first, wallFeed, s.Filament(fc), s.ArcFitting);
        }

        long pitch = TowerFootprint.BrimPitch(wc.W, h);
        long pitch0 = cappedWall > 0 ? TowerFootprint.BrimPitch((drawnWall + wc.W) / 2, h) : pitch;   // 第一圈贴住较窄的墙
        int nb;
        if (closureFirst)
        {
            nb = TowerFootprint.BrimLoops(s.PrimeTowerBrimWidthNm, pitch);
        }
        else if (s.BrimChamfer && s.PrimeTowerBrimWidthNm > 0 && pitch > 0 && plan.LayerDepth[t] == plan.LayerDepth[0])
        {
            int byWidth = TowerFootprint.BrimLoops(s.PrimeTowerBrimWidthNm, pitch);
            int byChamfer = checked((int)(s.BrimChamferMaxWidthNm / pitch));
            int raw = Math.Max(0, Math.Min(byWidth, byChamfer) - t);
            nb = Math.Min(raw, checked((int)(firstBrimExtentCenterNm / pitch)));
        }
        else
        {
            nb = 0;
        }

        Point2? brimHere = LastPoint(walls, here);
        Point2[] prevRing = outline;
        for (int i = 1; i <= nb; i++)
        {
            prevRing = OffsetRingMiter(prevRing, i == 1 ? pitch0 : pitch);
            Point2[] ring = StartNearest(prevRing, brimHere);
            brim.Add(TowerItem.MoveInherit(TowerMotionFamily.Brim, [ring[0]], TravelFeed(s, fc)));
            brim.Add(TowerItem.Extrude(TowerMotionFamily.Brim, new ExtrusionPath(ring, closed: true, wc.W, h, ExtrusionRole.PrimeTower, first, default, source: null), wallFeed));
            brimHere = ring[0];
        }

        return nb;
    }

    /// <summary>
    /// 冲刷起点（<c>get_next_pos</c>）：层号 mod 4 = 0 → 框左下；1 → 框右下 + 行数 × dy′；2 → 框右下；3 → 框左下 + 行数 × dy′
    /// （行数 = int(wipe_length ÷ 框宽)，dy′ = <c>m_extra_spacing_wipe</c> × w_to，首层 ÷ <c>m_extra_spacing_wipe</c>）。
    /// </summary>
    private static (float X, float Y) NextPos241(int t, float xl, float xr, float ldY, float wipeLength, in Tower241Float.ChangeInputs ci)
    {
        int lineCount = (int)(wipeLength / (xr - xl));
        float dy = ci.ExtraSpacingWipe * ci.ToWidth;
        if (t == 0)
        {
            dy /= ci.ExtraSpacingWipe;
        }

        float yOffset = lineCount * dy;
        return (t % 4) switch
        {
            0 => (xl, ldY),
            1 => (xr, ldY + yOffset),
            2 => (xr, ldY),
            _ => (xl, ldY + yOffset),
        };
    }

    /// <summary>
    /// 本层墙耗材（<c>get_wall_filament_for_layer</c>）：本层无换刀时 null；指定 <c>wipe_tower_filament</c> 且本层用到它（第 0 次换出或任一次换入）时为它；
    /// 否则为本层第 0 次换刀的换入耗材（指定耗材本层不用时照写墙，按未指定取，已知差异）。
    /// </summary>
    private static FilamentId? WallFilament241(List<int> evs, List<EventDraft> drafts, ToolChangeSettings s)
    {
        if (evs.Count == 0)
        {
            return null;
        }

        if (s.ToolOrder.TowerFilament is int tw)
        {
            var f = new FilamentId(tw);
            if (drafts[evs[0]].From == f || evs.Exists(ei => drafts[ei].To == f))
            {
                return f;
            }
        }
        else if (s.UnifiedWallFilament && s.GlobalWallFilament is FilamentId wall)
        {
            // 试验开关（D-TCO-041 B）：全塔墙耗材本层用到（第 0 次换出或任一次换入）时为它；否则同类别的第 0 次换出、再其次同类别的首个换入；都没有时取第 0 次换入
            // 〔Bambu 2.9.2.62 WipeTower.cpp 7531–7579 get_wall_filament_for_layer；U1 无打印高度限制、无合并层，is_valid_last_layer 与 fits_this_layer 恒真〕。
            TowerSizingInputs si = s.SizingInputs;
            int category = si.CategoryOf(wall);
            FilamentId? candidate = null;
            for (int idx = 0; idx < evs.Count; idx++)
            {
                EventDraft e = drafts[evs[idx]];
                if (idx == 0)
                {
                    if (e.From == wall)
                    {
                        return wall;
                    }

                    if (si.CategoryOf(e.From) == category)
                    {
                        candidate = e.From;
                    }
                }

                if (e.To == wall)
                {
                    return wall;
                }

                if (candidate is null && si.CategoryOf(e.To) == category)
                {
                    candidate = e.To;
                }
            }

            if (candidate is FilamentId c)
            {
                return c;
            }
        }

        return drafts[evs[0]].To;
    }

    /// <summary>
    /// 全塔墙耗材（D-TCO-041 B）〔Bambu 2.9.2.62 WipeTower.cpp 7450–7515 <c>get_wall_filament_for_all_layer</c>〕：逐塔层计数（无换刀层计当前耗材；有换刀层计第 0 次换出
    /// 与各次换入，同层同耗材只计一次），类别计数 = 该类别各耗材计数之和（原版"可打底层"过滤在非合并层时不删任何耗材、只按耗材计数重建类别计数）；取计数最大的类别
    /// （并列取类别号小者），再取该类别里计数最大的耗材（并列取耗材号小者）。起点耗材为首次换刀的换出耗材（<c>generate_new</c>）。没有换刀时 null。
    /// </summary>
    private static FilamentId? GlobalWallFilament241(List<int>[] eventsByLayer, List<EventDraft> drafts, List<int> slabLayers, ToolChangeSettings s)
    {
        FilamentId? current = null;
        foreach (int j in slabLayers)
        {
            if (eventsByLayer[j].Count > 0)
            {
                current = drafts[eventsByLayer[j][0]].From;
                break;
            }
        }

        if (current is not FilamentId cur)
        {
            return null;
        }

        var filamentCounts = new SortedDictionary<int, int>();
        void Count(FilamentId f) => filamentCounts[f.Value] = filamentCounts.GetValueOrDefault(f.Value) + 1;
        foreach (int j in slabLayers)
        {
            List<int> evs = eventsByLayer[j];
            if (evs.Count == 0)
            {
                Count(cur);
                continue;
            }

            var usedTools = new HashSet<FilamentId>();
            for (int i = 0; i < evs.Count; i++)
            {
                EventDraft e = drafts[evs[i]];
                if (i == 0)
                {
                    Count(e.From);
                    usedTools.Add(e.From);
                }

                if (!usedTools.Contains(e.To))
                {
                    Count(e.To);
                }

                usedTools.Add(e.To);
            }

            cur = drafts[evs[^1]].To;
        }

        TowerSizingInputs si = s.SizingInputs;
        var categoryCounts = new SortedDictionary<int, int>();
        foreach ((int f, int n) in filamentCounts)
        {
            int c = si.CategoryOf(new FilamentId(f));
            categoryCounts[c] = categoryCounts.GetValueOrDefault(c) + n;
        }

        int selectedCategory = -1, selectedCount = 0;
        foreach ((int c, int n) in categoryCounts)
        {
            if (n > selectedCount)
            {
                selectedCategory = c;
                selectedCount = n;
            }
        }

        int filament = -1, filamentCount = 0;
        foreach ((int f, int n) in filamentCounts)
        {
            if (si.CategoryOf(new FilamentId(f)) == selectedCategory && n > filamentCount)
            {
                filament = f;
                filamentCount = n;
            }
        }

        return filament >= 0 ? new FilamentId(filament) : null;
    }

    /// <summary>
    /// 收尾段的插入位置（<c>generate_new</c>）：墙耗材最后一次换入的那次换刀之后；没有换入而它是第 0 次换出时在全部换刀之前（−1）。
    /// </summary>
    private static int ClosureAfter241(List<int> evs, List<EventDraft> drafts, ToolChangeSettings s)
    {
        if (WallFilament241(evs, drafts, s) is not FilamentId wall)
        {
            return -1;
        }

        for (int i = evs.Count - 1; i >= 0; i--)
        {
            if (drafts[evs[i]].To == wall)
            {
                return i;
            }
        }

        return -1;   // 墙耗材只作第 0 次换出
    }

    /// <summary>项列表的写出终点（闭合挤出回到起点；回抽 / 回填不动）。没有运动项时 null。</summary>
    private static Point2? LastPoint241(List<TowerItem> items)
    {
        for (int i = items.Count - 1; i >= 0; i--)
        {
            TowerItem it = items[i];
            if (it.Kind == TowerItemKind.Extrude && it.Path is ExtrusionPath p && p.Points.Length > 0)
            {
                return p.Closed ? p.Points[0] : p.Points[^1];
            }

            if (it.Kind == TowerItemKind.Travel && it.Travel.Length > 0)
            {
                return it.Travel[^1];
            }
        }

        return null;
    }

    /// <summary>
    /// 把几段填充接成一串（原版 <c>merge_tcr</c>：前段终点与后段起点不同时插一条 F7200 空移）。返回项、空格区区段（成对的 [起, 止)）与终点。
    /// </summary>
    private static (TowerItem[] Items, int[] Marks, Point2? End, TowerPiece241[] Pieces) Chain241(List<Fill241>? fills, Point2? from)
    {
        if (fills is null || fills.Count == 0)
        {
            return ([], [], null, []);
        }

        var items = new List<TowerItem>();
        var marks = new List<int>();
        var pieces = new List<TowerPiece241>();
        Point2? pos = from;
        foreach (Fill241 f in fills)
        {
            bool travel = pos is Point2 p && p != f.Start;
            pieces.Add(new TowerPiece241(items.Count, travel));
            if (travel)
            {
                items.Add(TowerItem.Move(TowerMotionFamily.Sparse, [f.Start], MergeTravelFeed));
            }

            int at = items.Count;
            items.AddRange(f.Items);
            foreach (int mk in f.Marks)
            {
                marks.Add(at + mk);
            }

            pos = f.End;
        }

        return ([.. items], [.. marks], pos, [.. pieces]);
    }

    /// <summary>
    /// <c>rectangle_fill_box</c>：框高 &gt; w − ε 时写外框（空移到最近角，先 X 后 Y，逆时针一圈回到该角）；框高 &gt; ε 时只写底边一条线。
    /// 薄层加厚（<c>need_thick_bridge_flow</c>）不做（已知差异，只少出料）。
    /// </summary>
    private static void RectangleFillBox241(Rec241 rec, float ldx, float ldy, float bw, float bh, float w, int feed, long capped = 0)
    {
        // 塔宽线：非首层的框按封顶宽写（D-TCO-041 C，Bambu 2.9.2.62 WipeTower.cpp 4163–4170、4441–4447）；位置不变。
        long full = rec.Width;
        if (capped > 0)
        {
            rec.Width = capped;
        }

        RectangleFillBoxCore241(rec, ldx, ldy, bw, bh, w, feed);
        rec.Width = full;
    }

    private static void RectangleFillBoxCore241(Rec241 rec, float ldx, float ldy, float bw, float bh, float w, int feed)
    {
        float height = bh;
        if (height > w - Tower241Float.WtEpsilon)
        {
            (float X, float Y)[] c = [(ldx, ldy), (ldx + bw, ldy), (ldx + bw, ldy + height), (ldx, ldy + height)];
            int closest = 0;
            if (rec.X - ldx > ldx + bw - rec.X)
            {
                closest = 1;
            }

            if (rec.Y - ldy > ldy + height - rec.Y)
            {
                closest = closest == 0 ? 3 : 2;
            }

            rec.Travel(c[closest].X, rec.Y);
            rec.Travel(rec.X, c[closest].Y);
            var ring = new Point2[4];
            for (int i = 0; i < 4; i++)
            {
                ring[i] = rec.At(c[(closest + i) % 4].X, c[(closest + i) % 4].Y);
            }

            rec.Loop(ring, feed);
            rec.SetPos(c[closest].X, c[closest].Y);
        }
        else if (height > Tower241Float.WtEpsilon)
        {
            (float X, float Y) p0 = (ldx, ldy), p1 = (ldx + bw, ldy);
            if (MathF.Abs(rec.X - p0.X) > MathF.Abs(rec.X - p1.X))
            {
                (p0, p1) = (p1, p0);
            }

            rec.Travel(p0.X, rec.Y);
            rec.Travel(rec.X, p0.Y);
            rec.Extrude(p1.X, p1.Y, feed);
        }
    }

    /// <summary>
    /// 填充框内的线（<c>finish_block</c> 与 <c>finish_layer_new</c> 同一写法）：框高 − w &gt; w 时空移到 ld + (2w, 0)、写空格区；
    /// 实心（下一层有可溶换刀，或首层）时按 n = int(dy ÷ (w × 系数)) 行；否则倒 U 加竖线（间距 <c>wipe_tower_bridging</c>）。返回空格区区段（不写时 (−1, −1)）。
    /// </summary>
    private static (int From, int To) GridFill241(Rec241 rec, float ldx, float ldy, float bw, float bh, float w, float wf, bool solid, bool firstLayer, int feed, ToolChangeSettings s, long capped = 0)
    {
        float lux = ldx, luy = ldy + bh, rux = ldx + bw;
        float dy = luy - ldy - w;
        float left = lux + (2 * w);
        float right = rux - (2 * w);
        if (!(dy > w))
        {
            return (-1, -1);
        }

        rec.Travel(ldx + (w * 2), ldy);
        int from = rec.Items.Count;
        if (solid)
        {
            float sparseFactor = 1.5f;
            if (firstLayer)
            {
                left -= w;
                right += w;
                sparseFactor = 1f;
            }

            float y = ldy + w;
            int n = (int)(dy / (wf * sparseFactor));
            float spacing = (dy - w) / (n - 1);
            for (int i = 0; i < n; i++)
            {
                rec.Extrude(rec.X, y, feed);
                rec.Extrude(i % 2 == 1 ? left : right, y);
                y += spacing;
            }

            rec.Extrude(rec.X, luy);
        }
        else
        {
            // 塔宽线：倒 U 与竖线按封顶宽写（D-TCO-041 C，Bambu 2.9.2.62 WipeTower.cpp 4200–4215、4485–4500）；位置与间距不变。
            long full = rec.Width;
            if (capped > 0)
            {
                rec.Width = capped;
            }

            rec.Extrude(lux + (w * 2), luy, feed);
            float bridging = Tower241Planner.F(s.WipeTowerBridgingNm);
            int n = 1 + (int)((right - left) / bridging);
            float dx = (right - left) / n;
            for (int i = 1; i <= n; i++)
            {
                float x = left + (dx * i);
                rec.Travel(x, rec.Y);
                rec.Extrude(x, i % 2 == 1 ? ldy : luy);
            }

            rec.Width = full;
        }

        return (from, rec.Items.Count);
    }

    /// <summary>
    /// 墙与稀疏网格的封顶线宽（D-TCO-041 C）：塔宽线（<c>u1tco_tower_wide_fast_purge</c>）时为 min(1.25 × 喷嘴, 该耗材塔线宽)，比塔线宽窄 1 µm 以上才返回，否则 0（不改）
    /// 〔Bambu 2.9.2.62 WipeTower.hpp 720–724 <c>capped_wall_grid_width</c>；WipeTower.cpp 4154–4155 <c>grid_narrowed</c>，WT_EPSILON = 1e-3〕。
    /// </summary>
    internal static long GridCap241(ToolChangeSettings s, FilamentId f, long w)
    {
        if (!s.WideFastPurge)
        {
            return 0;
        }

        long capped = Math.Min(TowerSizer.LineWidth(s.Filament(f).NozzleDiameterNm), w);
        return capped + 1_000 < w ? capped : 0;
    }

    /// <summary><c>finish_block</c>：框 X ∈ [w, W − w]，Y ∈ [块当前位置, 块起点 + 本层块深 − w]；起点按 <c>m_left_to_right</c> 取 ru / lu。</summary>
    private static Fill241 NormalBlock241(
        Tower241Plan plan, int b, int t, Func<float, float, Point2> p, float cur, FilamentId f, long wf, long h, bool first, bool solubleNext, int feed, ToolChangeSettings s, Tower241State st)
    {
        float w = plan.PositionWidth;
        float ldx = w, bw = plan.Width - (2 * w);
        float bh = plan.BlockStart[b] + plan.BlockLayerDepth[b][t] - cur - w;
        var rec = new Rec241(p, st.LeftToRight ? ldx + bw : ldx, cur + bh, wf, h, first, s.Filament(f), first ? s.TowerFlowFactorFirstLayer : s.TowerFlowFactor, 1.0, TravelFeed(s, f), feed)
        {
            Family = TowerMotionFamily.Sparse,
        };
        Point2 start = rec.Pos;
        long capped = GridCap241(s, f, wf);
        if (bh > Tower241Float.WtEpsilon)
        {
            RectangleFillBox241(rec, ldx, cur, bw, bh, w, feed, first ? 0 : capped);
        }

        (int from, int to) = GridFill241(rec, ldx, cur, bw, bh, w, Tower241Planner.F(wf), solubleNext || first, first, feed, s, capped);
        return new Fill241(rec.Items, from >= 0 ? [from, to] : [], start, rec.Pos);
    }

    /// <summary>
    /// <c>finish_block_solid</c>：行数 n = int((框高 + ¼w) ÷ w + 1)，行距 w，起角与行向按层号 mod 4，每行写满框宽；改写 <c>m_left_to_right</c>。
    /// 薄层按 0.2 mm 流量与接口功能的 <c>Contact</c> 预挤出不做（已知差异）。
    /// </summary>
    private static Fill241 SolidBlock241(
        Tower241Plan plan, int b, int t, Func<float, float, Point2> p, float cur, FilamentId f, long wf, long h, bool first, int feed, ToolChangeSettings s, Tower241State st)
    {
        float w = plan.PositionWidth;
        float ldx = w, bw = plan.Width - (2 * w);
        float bh = plan.BlockStart[b] + plan.BlockLayerDepth[b][t] - cur - w;
        float dy = bh;
        float wl = Tower241Planner.F(wf);
        int n = (int)((dy + (0.25 * wl)) / wl + 1);
        float spacing = wl;
        float grid = spacing * (n - 1);
        (float x0, float y0, bool ltr, bool down) = (t % 4) switch
        {
            0 => (ldx, cur, true, false),
            1 => (ldx + bw, cur + grid, false, true),
            2 => (ldx + bw, cur, false, false),
            _ => (ldx, grid + cur, true, true),
        };

        var rec = new Rec241(p, x0, y0, wf, h, first, s.Filament(f), first ? s.TowerFlowFactorFirstLayer : s.TowerFlowFactor, 1.0, TravelFeed(s, f), feed)
        {
            Family = TowerMotionFamily.Sparse,
        };
        Point2 start = rec.Pos;
        float left = ldx, right = ldx + bw;
        for (int i = 0; i < n; i++)
        {
            rec.Extrude(ltr ? right : left, rec.Y, feed);
            if (i == n - 1)
            {
                break;
            }

            ltr = !ltr;
            rec.Extrude(rec.X, rec.Y + (spacing * (down ? -1 : 1)), feed);
        }

        st.LeftToRight = ltr;
        return new Fill241(rec.Items, [0, rec.Items.Count], start, rec.Pos);
    }

    /// <summary>无换刀层的整层填充（<c>finish_layer_new(true, true)</c>）：多块时每块一框（块起点 + w 起、高本层块深 − 2w），否则一框（Y 起于当前耗材所在块的当前位置）。</summary>
    private static List<Fill241> LayerFills241(
        Tower241Plan plan, int t, Func<float, float, Point2> p, float[] cursor, FilamentId fc, long wc, long h, bool first, bool closureFirst, bool solubleNext, int feed,
        ToolChangeSettings s, Tower241State st)
    {
        float w = plan.PositionWidth;
        float bw = plan.Width - (2 * w);
        var boxes = new List<(float Ldy, float H)>();
        if (plan.Categories.Length > 1)
        {
            for (int b = 0; b < plan.Categories.Length; b++)
            {
                float fh = plan.BlockLayerDepth[b][t] - (2 * w);
                if (fh <= Tower241Float.WtEpsilon)
                {
                    continue;
                }

                boxes.Add((plan.BlockStart[b] + w, fh));
            }
        }

        if (boxes.Count == 0)
        {
            float current = MathF.Max(0f, plan.LayerDepth[t] - plan.ToolchangesDepth(t));
            float fillDepth = MathF.Max(0f, current - w);
            int blk = plan.BlockOf(plan.FilamentCategory[fc.Value]);
            if (blk < 0 && plan.Categories.Length == 1)
            {
                blk = 0;
            }

            boxes.Add((blk >= 0 ? cursor[blk] : w, fillDepth));
        }

        var fills = new List<Fill241>();
        var rec = new Rec241(p, st.LeftToRight ? w + bw : w, boxes[0].Ldy + boxes[0].H, wc, h, first, s.Filament(fc), first ? s.TowerFlowFactorFirstLayer : s.TowerFlowFactor, 1.0, TravelFeed(s, fc), feed)
        {
            Family = TowerMotionFamily.Sparse,
        };
        Point2 start = rec.Pos;
        long capped = GridCap241(s, fc, wc);
        var marks = new List<int>();
        for (int i = 0; i < boxes.Count; i++)
        {
            (float ldy, float bh) = boxes[i];
            if (i > 0)
            {
                rec.Travel(st.LeftToRight ? w + bw : w, ldy + bh);
            }

            if (bh > Tower241Float.WtEpsilon)
            {
                RectangleFillBox241(rec, w, ldy, bw, bh, w, feed, first ? 0 : capped);
            }

            (int from, int to) = GridFill241(rec, w, ldy, bw, bh, w, Tower241Planner.F(wc), solubleNext || closureFirst, closureFirst, feed, s, capped);
            if (from >= 0)
            {
                marks.Add(from);
                marks.Add(to);
            }
        }

        fills.Add(new Fill241(rec.Items, [.. marks], start, rec.Pos));
        return fills;
    }

    /// <summary>本层外形（现有写法）：矩形墙取本层墙框；肋与锥按全塔 R 求，矩形部分取本层墙框（可高出全塔 R 不到 1.5w）。</summary>
    private static Point2[] LayerOutline241(RectNm outer, RectNm frame, ToolChangeSettings s, long heightNm, long zNm)
    {
        if (s.Outline.WallType == TowerWallType.Rectangle)
        {
            return [new(frame.MinX, frame.MinY), new(frame.MaxX, frame.MinY), new(frame.MaxX, frame.MaxY), new(frame.MinX, frame.MaxY)];
        }

        long dO = Math.Max(outer.Depth, frame.MaxY - outer.MinY);
        Point2[] local = TowerOutline.Build(outer.Width, dO, s.Outline, heightNm, zNm, frame.MinY - outer.MinY, frame.Depth, ribDepthNm: outer.Depth);
        var o = new Point2[local.Length];
        for (int i = 0; i < local.Length; i++)
        {
            o[i] = new Point2(local[i].X + outer.MinX, local[i].Y + outer.MinY);
        }

        return o;
    }

    /// <summary>首层跨类别换入的冲刷可越过墙框上沿的量 Δ₀：本层各次跨类别换刀的 d_r·(1 − 1/ρ) 之和（nm 上整 + 1 µm）。</summary>
    private static long FirstLayerOverrun241(Tower241Plan plan)
    {
        if (plan.Changes.Length == 0)
        {
            return 0;
        }

        double sum = 0;
        for (int i = 0; i < plan.Changes[0].Length; i++)
        {
            TowerEvent e = plan.Events[0][i];
            if (plan.FilamentCategory[e.From.Value] != plan.FilamentCategory[e.To.Value])
            {
                double after = plan.Changes[0][i].RammingDepth;
                sum += (after * plan.Inputs[0][i].ExtraSpacing) - after;   // 特例前的卸料深 − 特例后
            }
        }

        return sum > 0 ? (long)Math.Ceiling(sum * 1e6) + 1_000 : 0;
    }

    /// <summary>
    /// 官方生成器的塔不变式（代替 <see cref="ToolchangeInvariants.CheckTower"/> 的首层墙框查法）：带与填充的中心线 ⊆ 本层墙框（首层跨类别换入的冲刷可越过上沿至多 Δ₀）；
    /// 墙与 brim 由占地与 P2 断言管。
    /// </summary>
    internal static void CheckTower241(TowerPlan t, long firstLayerOverrunNm, bool wideCap = false)
    {
        ArgumentNullException.ThrowIfNull(t);
        RectNm footprint = FootprintEdge241(t);
        foreach (TowerLayer l in t.Layers)
        {
            RectNm body = l.Body ?? t.Outer;
            RectNm bandBody = l.IsFirst ? new RectNm(body.MinX, body.MinY, body.MaxX, checked(body.MaxY + firstLayerOverrunNm)) : body;
            foreach (TowerBand b in l.Bands)
            {
                Check241Items(b.Unload, l, b.UnloadWidthNm, body);
                Check241Items(b.Wipe, l, b.WipeWidthNm, bandBody, footprint);
                Check241Items(b.PostUnloadFill, l, b.FromWidthNm, body, narrowable: wideCap);
                Check241Items(b.PostWipeFill, l, b.WipeWidthNm, body, narrowable: wideCap);
            }

            Check241Items(l.SparseGrid, l, l.ClosureWidthNm, body, narrowable: wideCap);
            Check241Items(l.Walls, l, l.ClosureWidthNm, null, narrowable: wideCap);
            Check241Items(l.Brim, l, l.ClosureWidthNm, null);
        }
    }

    /// <param name="narrowable">塔宽线开时填充框、稀疏格与外墙可按喷嘴线宽封顶写（D-TCO-041 C），此时只要求 0 &lt; 线宽 ≤ 带/封口宽。</param>
    private static void Check241Items(ReadOnlySpan<TowerItem> items, TowerLayer l, long width, RectNm? centre, RectNm? footprint = null, bool narrowable = false)
    {
        foreach (TowerItem i in items)
        {
            if (i.Kind == TowerItemKind.Extrude)
            {
                ExtrusionPath p = i.Path ?? throw new InvalidOperationException("extrude item without a path");
                Require241(p.WidthNm == width || (narrowable && p.WidthNm > 0 && p.WidthNm < width), "tower extrusion width must match its band or closure width");
                Require241(p.Role == ExtrusionRole.PrimeTower && p.Source is null, "tower extrusion must be a prime tower path without source");
                Require241(p.HeightNm == l.ThicknessNm && p.FirstLayer == l.IsFirst, "tower extrusion height and first-layer flag must match the tower layer");
                if (centre is RectNm c)
                {
                    foreach (Point2 pt in p.Points)
                    {
                        Require241(c.Contains(pt), "tower motion leaves the layer's wall frame (D-TCO-033 7.1)");
                    }
                }
            }
            else if (i.Family == TowerMotionFamily.WipeStartIroning)
            {
                // 起擦空移（已回抽、不挤出）按塔占地外缘查，是塔内检查的例外。
                foreach (Point2 pt in i.Travel)
                {
                    Require241(footprint is RectNm fe && fe.Contains(pt), "tower start-wipe travel leaves the tower footprint edge (S-TC-001 3.10.2 (3))");
                }
            }
            else if (centre is RectNm c)
            {
                foreach (Point2 pt in i.Travel)
                {
                    Require241(c.Contains(pt), "tower travel leaves the layer's wall frame (D-TCO-033 7.1)");
                }
            }
        }
    }

    private static void Require241(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("P7t invariant violated: " + message);
        }
    }

    /// <summary>实际塔占地：全部塔层实际挤出外缘（含线宽外缘 ½w）的并集包围框。官方生成器下首层跨类别冲刷与单块居中的上层墙框都可越出首层墙框，终检、绕行与 P2 断言都按它。</summary>
    internal static RectNm FootprintEdge241(TowerPlan t)
    {
        RectNm? edge = null;
        void Add(ReadOnlySpan<TowerItem> items)
        {
            foreach (TowerItem i in items)
            {
                if (i.Path is ExtrusionPath p)
                {
                    long half = HalfOf(i.FlowScale > 1.0 ? (long)Math.Ceiling(p.WidthNm * i.FlowScale) : p.WidthNm);
                    foreach (Point2 q in p.Points)
                    {
                        var r = new RectNm(q.X - half, q.Y - half, q.X + half, q.Y + half);
                        edge = edge is RectNm e ? e.Union(r) : r;
                    }

                    if (p.Arcs is PathArcs arcs)
                    {
                        // 圆弧可凸出端点包围盒：并上弧扫过的坐标轴方向极值点（圆心 ± 半径，向外取整 + 1 nm），再外扩半线宽。
                        foreach (Geo.Arcs.ArcSegment a in arcs.Ordered)
                        {
                            for (int qd = 0; qd < 4; qd++)
                            {
                                double th = qd * Math.PI / 2;
                                double rel = a.AngleRadians >= 0 ? th - a.PolarStartTheta : a.PolarStartTheta - th;
                                rel = rel % (2 * Math.PI);
                                if (rel < 0)
                                {
                                    rel += 2 * Math.PI;
                                }

                                if (rel > Math.Abs(a.AngleRadians))
                                {
                                    continue;
                                }

                                long rr = (long)Math.Ceiling(a.Radius) + 1;
                                var x = new Point2(a.Center.X + (qd == 0 ? rr : qd == 2 ? -rr : 0), a.Center.Y + (qd == 1 ? rr : qd == 3 ? -rr : 0));
                                var r = new RectNm(x.X - half, x.Y - half, x.X + half, x.Y + half);
                                edge = edge is RectNm e ? e.Union(r) : r;
                            }
                        }
                    }
                }
            }
        }

        foreach (TowerLayer l in t.Layers)
        {
            foreach (TowerBand b in l.Bands)
            {
                Add(b.Unload);
                Add(b.Wipe);
                Add(b.PostUnloadFill);
                Add(b.PostWipeFill);
            }

            Add(l.SparseGrid);
            Add(l.Walls);
            Add(l.Brim);
        }

        return edge ?? t.Outer;
    }
}
