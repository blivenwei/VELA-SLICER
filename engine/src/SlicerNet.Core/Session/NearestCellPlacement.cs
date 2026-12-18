using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using SlicerNet.Core.Arrange;
using SlicerNet.Core.Arrange.Nest;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>
/// 克隆（不勾"克隆后排列"）的副本摆放：照原版 <c>Selection::clone</c> 逐份粘贴〔Snapmaker Orca 2.4.1 Selection.cpp 501–511〕，每份照
/// <c>paste_objects_from_clipboard</c>〔Selection.cpp 3130–3185〕放到离源最近的空格（<c>GLCanvas3D::get_empty_cells</c> /
/// <c>get_nearest_empty_cell</c>，GLCanvas3D.cpp 6336–6400），然后 <c>Plater::changed_objects</c> 让没下沉的对象落到床上〔Plater.cpp 23554–23559〕。
/// 与原版不同（负责人 2026-12-18 定）：原版一个格点只要在<b>某一个</b>实例的凸包外就记为空（逐实例收集、取并集，GLCanvas3D.cpp 6353–6380），
/// 场景里有两个以上实例时几乎每个格点都"空"，副本 2..N 叠在源上；本库要求格点不在<b>任何</b>实例的凸包里才算空。
/// 实例凸包用该实例自己的完整变换投影（原版用第 0 个实例的旋转缩放、其余实例只差绕 Z 的转角，GLCanvas3D.cpp 6356–6370；实例之间只差 Z 转角时相同）。
/// 坐标为世界坐标；<paramref name="appended"/> 为剪贴板里的对象（世界坐标），返回按对象连排的全部副本。
/// </summary>
internal static class NearestCellPlacement
{
    /// <summary>原版 <c>BuildVolume::SceneEpsilon</c>（= EPSILON）。</summary>
    private const double SceneEpsilon = 1e-4;

    /// <summary>原版 <c>BuildVolume::BedEpsilon</c>（3 × EPSILON），<c>PartPlate::intersects</c> 用（PartPlate.cpp 3263–3273）。</summary>
    private const double BedEpsilon = 3e-4;

    /// <summary>原版 <c>SINKING_Z_THRESHOLD</c>（Model.hpp 1805）。</summary>
    private const float SinkingZThreshold = -0.001f;

    public static ImmutableArray<DocumentObject>.Builder Place(DocumentState current, SessionConfig cfg, PlateLayout layout, int plate,
        ImmutableArray<DocumentObject>.Builder appended, int[] copiesOf, CancellationToken cancel)
    {
        (double ox, double oy, _) = layout.Origin(plate);
        // 当前盘的打印空间（PartPlate::get_build_volume，PartPlate.hpp 458–465）：床的包围盒外扩 SceneEpsilon，高到 printable_height。
        double bedMinX = layout.BedMin.X + ox - SceneEpsilon, bedMinY = layout.BedMin.Y + oy - SceneEpsilon;
        double bedMaxX = layout.BedMax.X + ox + SceneEpsilon, bedMaxY = layout.BedMax.Y + oy + SceneEpsilon;
        double height = cfg.TryGetDouble("printable_height", out double h) ? h : 0;
        double centreZ = (-SceneEpsilon + height + (2 * SceneEpsilon)) / 2;

        // 场景里各实例的凸包（世界、缩放后的整数坐标）；粘贴的每份加进来后也参与之后的查找（原版先 add_object 再找空格，Selection.cpp 3159）。
        var hulls = new List<Point2[]>();
        foreach (DocumentObject o in current.Objects)
        {
            AddHulls(cfg, o, hulls);
        }

        int rounds = 0;
        foreach (int n in copiesOf)
        {
            rounds = Math.Max(rounds, n);
        }

        var copies = new List<DocumentObject>[appended.Count];
        for (int i = 0; i < appended.Count; i++)
        {
            copies[i] = new List<DocumentObject>(copiesOf[i]);
        }

        // 逐份粘贴：第 r 次粘贴的剪贴板是还要第 r 份的那些对象，放每个对象的第 r 份。
        for (int r = 0; r < rounds; r++)
        {
            int lead = -1;
            int active = 0;
            for (int i = 0; i < appended.Count; i++)
            {
                if (r < copiesOf[i])
                {
                    lead = lead < 0 ? i : lead;
                    active++;
                }
            }

            (double shiftX, double shiftY) = active > 1 ? GroupShift(appended, copiesOf, r) : (0d, 0d);
            (float X, float Y) cellAll = default;
            for (int i = 0; i < appended.Count; i++)
            {
                if (r >= copiesOf[i])
                {
                    continue;
                }

                cancel.ThrowIfCancellationRequested();
                DocumentObject src = appended[i];
                Affine34 first = src.Instances[0].Transform;
                (double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ) box = PlateLayout.WorldBounds(src, src.Instances[0]) ?? (0, 0, 0, 0, 0, 0);
                bool inCurrent = box.MinX <= bedMaxX - SceneEpsilon + BedEpsilon && box.MaxX >= bedMinX + SceneEpsilon - BedEpsilon
                    && box.MinY <= bedMaxY - SceneEpsilon + BedEpsilon && box.MaxY >= bedMinY + SceneEpsilon - BedEpsilon;
                double startX = inCurrent ? (box.MinX + box.MaxX) / 2 : (bedMinX + bedMaxX) / 2;
                double startY = inCurrent ? (box.MinY + box.MaxY) / 2 : (bedMinY + bedMaxY) / 2;
                double offX = inCurrent ? first.A03 : startX, offY = inCurrent ? first.A13 : startY, offZ = inCurrent ? first.A23 : centreZ;
                var step = ((float)(box.MaxX - box.MinX + 1), (float)(box.MaxY - box.MinY + 1));

                // 新的一份先按源位置加进场景，再找空格（Selection.cpp 3159 之后才 3176 / 3170）。
                int own = hulls.Count;
                AddHulls(cfg, src, hulls);
                double x, y;
                if (shiftX != 0 || shiftY != 0)
                {
                    if (i == lead)
                    {
                        cellAll = NearestEmptyCell(((float)startX, (float)startY), step, bedMinX, bedMinY, bedMaxX, bedMaxY, hulls, cancel);
                    }

                    Affine34 leadAt = appended[lead].Instances[0].Transform;
                    x = shiftX + cellAll.X + (first.A03 - leadAt.A03);
                    y = shiftY + cellAll.Y + (first.A13 - leadAt.A13);
                }
                else
                {
                    (float cx, float cy) = NearestEmptyCell(((float)startX, (float)startY), step, bedMinX, bedMinY, bedMaxX, bedMaxY, hulls, cancel);
                    x = cx + (offX - startX);
                    y = cy + (offY - startY);
                }

                // 每个实例的偏移都设成这一位移（Selection.cpp 3180–3182）。
                ImmutableArray<DocumentInstance>.Builder insts = src.Instances.ToBuilder();
                for (int k = 0; k < insts.Count; k++)
                {
                    Affine34 t = insts[k].Transform;
                    insts[k] = insts[k] with { Transform = t with { A03 = x, A13 = y, A23 = offZ } };
                }

                DocumentObject copy = src with { Instances = insts.ToImmutable() };
                // Plater::changed_objects：最低点（第 0 个实例）不低于下沉阈值的对象落到床上。
                if (PlateLayout.WorldBounds(copy, copy.Instances[0]) is { } placed && placed.MinZ >= SinkingZThreshold && placed.MinZ != 0)
                {
                    copy = DocumentImport.Translate(copy, 0, 0, -placed.MinZ);
                }

                hulls.RemoveRange(own, hulls.Count - own);
                AddHulls(cfg, copy, hulls);
                copies[i].Add(copy);
            }
        }

        var expanded = ImmutableArray.CreateBuilder<DocumentObject>();
        foreach (List<DocumentObject> list in copies)
        {
            expanded.AddRange(list);
        }

        return expanded;
    }

    /// <summary>
    /// 多个对象一起复制时整组的错开量（Selection.cpp 3141–3154）：第 <paramref name="round"/> 次粘贴的那些对象第 0 个实例的凸包包围盒合并，
    /// 宽小于深时沿 X 错开整组的宽，否则沿 Y 错开整组的深。
    /// </summary>
    private static (double X, double Y) GroupShift(ImmutableArray<DocumentObject>.Builder appended, int[] copiesOf, int round)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < appended.Count; i++)
        {
            if (round < copiesOf[i] && PlateLayout.WorldBounds(appended[i], appended[i].Instances[0]) is { } b)
            {
                minX = Math.Min(minX, b.MinX);
                minY = Math.Min(minY, b.MinY);
                maxX = Math.Max(maxX, b.MaxX);
                maxY = Math.Max(maxY, b.MaxY);
            }
        }

        if (!double.IsFinite(minX))
        {
            return (0, 0);
        }

        return maxX - minX < maxY - minY ? (maxX - minX, 0d) : (0d, maxY - minY);
    }

    /// <summary>对象各实例的世界凸包（排布轮廓转回实例的 Z 转角再平移，同 <see cref="ModelArrangeEdit.InstanceArrangePoly"/> 的投影凸包）；没有模型部件顶点的对象跳过（原版 hull 为空即跳过）。</summary>
    private static void AddHulls(SessionConfig cfg, DocumentObject o, List<Point2[]> hulls)
    {
        foreach (DocumentInstance inst in o.Instances)
        {
            ArrangePolygon ap = ModelArrangeEdit.InstanceArrangePoly(cfg, o, inst);
            if (ap.Contour.Length == 0)
            {
                continue;
            }

            hulls.Add(ModelArrangeEdit.Rotated(ap.Contour, ap.Rotation, ap.Translation));
        }
    }

    /// <summary>
    /// <c>get_nearest_empty_cell</c>（GLCanvas3D.cpp 6391–6400）：最近的空格；没有空格时退回起点各加床长边的 5%（<c>get_size_proportional_to_max_bed_size(0.05)</c>，同文件 6329–6333）。
    /// 格子从起点按步距铺满打印空间（6344–6352，单精度，同原版 Vec2f），格点不在任何凸包里（含边上）才算空，按到起点的距离排序（6382–6388）。
    /// </summary>
    internal static (float X, float Y) NearestEmptyCell((float X, float Y) start, (float X, float Y) step, double bedMinX, double bedMinY, double bedMaxX, double bedMaxY,
        IReadOnlyList<Point2[]> hulls, CancellationToken cancel = default)
    {
        double minXd = bedMinX, minYd = bedMinY, maxXd = bedMaxX, maxYd = bedMaxY;
        float minX = start.X - (step.X * (int)((start.X - minXd) / step.X));
        float minY = start.Y - (step.Y * (int)((start.Y - minYd) / step.Y));
        // 起点两个坐标都为负时按床中心排序，照原版（GLCanvas3D.cpp 6382–6386）。
        (float X, float Y) origin = start;
        if (start.X < 0 && start.Y < 0)
        {
            origin = ((float)((minXd + maxXd) / 2), (float)((minYd + maxYd) / 2));
        }

        bool found = false;
        float bestDistance = 0;
        (float X, float Y) best = default;
        for (float x = minX; x < maxXd - (step.X / 2); x += step.X)
        {
            cancel.ThrowIfCancellationRequested();
            for (float y = minY; y < maxYd - (step.Y / 2); y += step.Y)
            {
                var p = new Point2(Scale(x), Scale(y));
                bool empty = true;
                foreach (Point2[] hull in hulls)
                {
                    if (Contains(hull, p))
                    {
                        empty = false;
                        break;
                    }
                }

                if (!empty)
                {
                    continue;
                }

                float dx = x - origin.X, dy = y - origin.Y;
                float d = MathF.Sqrt((dx * dx) + (dy * dy));
                // 距离相同的取先铺到的格（原版 std::sort 不稳定，并列时次序未定义）。
                if (!found || d < bestDistance)
                {
                    found = true;
                    bestDistance = d;
                    best = (x, y);
                }
            }
        }

        if (found)
        {
            return best;
        }

        // 床的包围盒（打印空间去掉外扩）的长边。
        double offset = 0.05 * (Math.Max(maxXd - minXd, maxYd - minYd) - (2 * SceneEpsilon));
        return ((float)(start.X + offset), (float)(start.Y + offset));
    }

    /// <summary><c>scale_</c> 再按 <c>Point(double, double)</c> 四舍五入成整数坐标。</summary>
    private static long Scale(float v) => NestGeo.RoundAway(v / Arrangement.ScalingFactor);

    /// <summary><c>Polygon::contains(point)</c>（border_result 为 true，Polygon.hpp 67、Polygon.cpp 759–766）：在边上算在内，否则按奇偶规则。</summary>
    internal static bool Contains(Point2[] ring, Point2 p)
    {
        bool inside = false;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
        {
            Point2 a = ring[j], b = ring[i];
            // 在边上。
            Int128 cross = ((Int128)(b.X - a.X) * (p.Y - a.Y)) - ((Int128)(b.Y - a.Y) * (p.X - a.X));
            if (cross == 0 && p.X >= Math.Min(a.X, b.X) && p.X <= Math.Max(a.X, b.X) && p.Y >= Math.Min(a.Y, b.Y) && p.Y <= Math.Max(a.Y, b.Y))
            {
                return true;
            }

            if ((a.Y > p.Y) != (b.Y > p.Y))
            {
                // p.X < 交点的 X：(b.X − a.X)(p.Y − a.Y)/(b.Y − a.Y) + a.X，按分母符号比较以免除法。
                Int128 lhs = (Int128)(p.X - a.X) * (b.Y - a.Y);
                Int128 rhs = (Int128)(b.X - a.X) * (p.Y - a.Y);
                if (b.Y > a.Y ? lhs < rhs : lhs > rhs)
                {
                    inside = !inside;
                }
            }
        }

        return inside;
    }
}
