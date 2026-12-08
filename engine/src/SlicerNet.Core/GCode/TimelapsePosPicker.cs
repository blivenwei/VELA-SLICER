using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SlicerNet.Core.Geo.Region.Clipper;
using SlicerNet.Core.Numerics;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;
using Path = System.Collections.Generic.List<SlicerNet.Core.Geo.Region.Clipper.Clipper1.IntPoint>;
using PathList = System.Collections.Generic.List<System.Collections.Generic.List<SlicerNet.Core.Geo.Region.Clipper.Clipper1.IntPoint>>;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 延时摄影拍照位选点（原版直译〔Lix：GCode/TimelapsePosPicker.cpp〕）。与 Print/PrintObject 解耦：作业级输入一次给定（<see cref="Setup"/>），每层按 <see cref="PickContext"/> 取点。
/// 坐标单位：带 Nm 的为内部坐标（1 nm），其余为 mm。照原版逐处保留整数截断与舍入（<c>Point(double, double)</c> 为 <c>std::round</c>，<c>coord_t(·)</c> 为截断；<c>float</c> 变量先落成 float）。
/// 几何走 Clipper1 兼容通道（<see cref="Clipper1Ops"/>），按原版 <c>ClipperUtils</c> 的组合口径在本文件内拼装。
/// </summary>
internal sealed class TimelapsePosPicker
{
    private const double ScalingFactor = 0.000001;

    /// <summary>原版 FILTER_THRESHOLD = 5（mm，安全区开运算量）。</summary>
    private const int FilterThreshold = 5;

    /// <summary>原版 MAX_CANDIDATE_SIZE = 5（候选堆容量）。</summary>
    private const int MaxCandidateSize = 5;

    /// <summary>原版缺省斜接限 3（jtMiter）。</summary>
    private const double DefaultMiterLimit = 3.0;

    /// <summary>偏置前抽点系数（原版 ClipperOffsetShortestEdgeFactor）。</summary>
    private const double ShortestEdgeFactor = 0.005;

    /// <summary>
    /// 作业级输入（原版 init 读取的配置项）。点均为 mm。
    /// <para><paramref name="ExtruderPrintableArea"/>：每个挤出头一组点；可为空表。<paramref name="WipeTower"/>：null 时按原版缺省（伪塔位置 0、bbx 四点重合），偏置退化为空、不扣塔区。</para>
    /// <para><paramref name="ExtruderClearanceHeightToRod"/>、<paramref name="ExtruderClearanceRadius"/>：原版赋给 int 成员（截断）；外扩投影与外扩包围盒仍用双精度半径。</para>
    /// <para><paramref name="PlateOffsetX"/>/<paramref name="PlateOffsetY"/>：原版 <c>get_xy_offset().cast&lt;coord_t&gt;()</c>，本类内截断为整数 mm。</para>
    /// </summary>
    internal sealed record Setup(
        IReadOnlyList<(double X, double Y)> PrintableArea,
        IReadOnlyList<(double X, double Y)> BedExcludeArea,
        IReadOnlyList<IReadOnlyList<(double X, double Y)>> ExtruderPrintableArea,
        WipeTowerArea? WipeTower,
        double ExtruderClearanceRadius,
        double ExtruderClearanceHeightToRod,
        IReadOnlyList<double> ExtruderPrintableHeight,
        int NozzleCount,
        bool ByObject,
        bool Smooth,
        double PlateOffsetX,
        double PlateOffsetY);

    /// <summary>擦料塔区域：PosX/PosY 为原版伪塔位置（单精度；先截断成整数 mm 再放大），Min/Max 为塔本地坐标 bbx（含裙边；不计旋转，同原版）。</summary>
    internal readonly record struct WipeTowerArea(float PosX, float PosY, double MinX, double MinY, double MaxX, double MaxY);

    internal readonly record struct InstanceBox(int ObjectIndex, double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ);

    /// <summary>
    /// 每次取点的上下文（原版 PosPickCtx）。<paramref name="CurrXNm"/>/<paramref name="CurrYNm"/> 为写出器当前位置（内部坐标，含盘偏移）；
    /// <paramref name="PrintedObjects"/> 仅逐件打印时给（已打印对象序号，末项为当前对象）；<paramref name="FarthestPoint"/> 为最远点（盘内坐标，内部单位，已减盘原点）。
    /// </summary>
    internal sealed record PickContext(
        long CurrXNm,
        long CurrYNm,
        double PrintZ,
        int? LayerObjectIndex,
        int PictureExtruderId,
        int CurrExtruderId,
        IReadOnlyList<int>? PrintedObjects,
        (long X, long Y)? FarthestPoint);

    private sealed class ExPoly(Path contour, List<Path> holes)
    {
        public Path Contour { get; } = contour;

        public List<Path> Holes { get; } = holes;
    }

    private readonly record struct Box3(double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ);

    private readonly double _clearanceRadius;
    private readonly int _objectCount;
    private readonly List<ExPoly>[] _extruderPrintableArea;
    private readonly Path _bedPolygon = [];
    private readonly long _plateOffsetX;
    private readonly long _plateOffsetY;
    private readonly int _plateHeight;
    private readonly int _plateWidth;
    private readonly bool _byObject;
    private readonly bool _basedOnAllLayer;
    private readonly int _nozzleHeightToRod;
    private readonly int _nozzleClearanceRadius;
    private readonly int? _liftableExtruderId;
    private readonly int? _extruderHeightGap;

    private readonly Box3[][] _realBoxes;

    private (long X, long Y)? _allLayerPos;

    /// <summary>
    /// 原版 init。<paramref name="objectRaftHeights"/> 的长度即对象数，每项为该对象的筏高（原版 get_raft_height）：无筏为 0；有筏时为首层高度加基础层、接触面层的各层高度，
    /// 对象 raft_layers &gt; 1 时再加 contact_raft_layer_height 与 gap_raft_object（取自对象 slicing_parameters()，双精度相加）。
    /// </summary>
    public TimelapsePosPicker(Setup setup, IReadOnlyList<InstanceBox> instances, IReadOnlyList<double> objectRaftHeights)
    {
        _plateOffsetX = (long)setup.PlateOffsetX;
        _plateOffsetY = (long)setup.PlateOffsetY;
        _clearanceRadius = setup.ExtruderClearanceRadius;
        _nozzleHeightToRod = (int)setup.ExtruderClearanceHeightToRod;
        _nozzleClearanceRadius = (int)setup.ExtruderClearanceRadius;
        if (setup.NozzleCount > 1 && setup.ExtruderPrintableHeight.Count > 1)
        {
            double h0 = setup.ExtruderPrintableHeight[0], h1 = setup.ExtruderPrintableHeight[1];
            _extruderHeightGap = (int)Math.Abs(h0 - h1);   // 原版 optional<int> 接双精度：截断
            _liftableExtruderId = h0 < h1 ? 0 : 1;
        }

        _byObject = setup.ByObject;
        _basedOnAllLayer = setup.Smooth;

        _objectCount = objectRaftHeights.Count;
        var perObject = new List<Box3>[_objectCount];
        for (int i = 0; i < _objectCount; i++)
        {
            perObject[i] = [];
        }

        foreach (InstanceBox b in instances)
        {
            // 原版 get_real_instance_bbox：max.z 加筏高；x、y 减整数 mm 盘偏移（双精度减整数）。
            perObject[b.ObjectIndex].Add(new Box3(b.MinX - _plateOffsetX, b.MinY - _plateOffsetY, b.MinZ,
                b.MaxX - _plateOffsetX, b.MaxY - _plateOffsetY, b.MaxZ + objectRaftHeights[b.ObjectIndex]));
        }

        _realBoxes = new Box3[_objectCount][];
        for (int i = 0; i < _objectCount; i++)
        {
            _realBoxes[i] = [.. perObject[i]];
        }

        // construct_printable_area_by_printer
        int extruderCount = setup.NozzleCount;
        _extruderPrintableArea = new List<ExPoly>[extruderCount];
        foreach ((double x, double y) in setup.PrintableArea)
        {
            _bedPolygon.Add(new C1.IntPoint((long)Scale(x), (long)Scale(y)));
        }

        (long _, long _, long bedMaxX, long bedMaxY) = Extents(_bedPolygon);
        _plateHeight = (int)Unscale(bedMaxY);
        _plateWidth = (int)Unscale(bedMaxX);

        var bedExclude = new Path();
        foreach ((double x, double y) in setup.BedExcludeArea)
        {
            bedExclude.Add(new C1.IntPoint((long)Scale(x), (long)Scale(y)));
        }

        WipeTowerArea wt = setup.WipeTower ?? default;
        // 原版：pos.cast<coord_t>() 截断成整数 mm，再 Point{scale_(·), scale_(·)}（舍入）。
        long baseX = RoundToLong(Scale((long)wt.PosX)), baseY = RoundToLong(Scale((long)wt.PosY));
        Path wipeTowerArea =
        [
            Translate(Pt(Scale(wt.MinX), Scale(wt.MinY)), baseX, baseY),
            Translate(Pt(Scale(wt.MaxX), Scale(wt.MinY)), baseX, baseY),
            Translate(Pt(Scale(wt.MaxX), Scale(wt.MaxY)), baseX, baseY),
            Translate(Pt(Scale(wt.MinX), Scale(wt.MaxY)), baseX, baseY),
        ];
        // 四点重合（缺省 bbx）时偏置丢弃该环（去重后不足 3 点），结果为空环，差集不扣任何区域，同原版。
        wipeTowerArea = ExpandObjectProjection(wipeTowerArea, _byObject);

        for (int idx = 0; idx < extruderCount; idx++)
        {
            List<ExPoly> printableArea = DiffEx(Diff([_bedPolygon], [bedExclude]), [wipeTowerArea]);
            if (idx < setup.ExtruderPrintableArea.Count)
            {
                var extruderArea = new Path();
                foreach ((double x, double y) in setup.ExtruderPrintableArea[idx])
                {
                    extruderArea.Add(new C1.IntPoint((long)Scale(x), (long)Scale(y)));
                }

                printableArea = IntersectionEx(ToPaths(printableArea), [extruderArea]);
            }

            _extruderPrintableArea[idx] = printableArea;
        }
    }

    public (int X, int Y) Pick(PickContext ctx)
    {
        (long X, long Y) res = _basedOnAllLayer ? PickPosForAllLayer(ctx) : PickPosForCurrLayer(ctx);
        return ((int)RoundToLong(Unscale(res.X)), (int)RoundToLong(Unscale(res.Y)));
    }

    public static bool IsDefaultPos((int X, int Y) pos) => pos.X == 0 && pos.Y == 0;

    public bool ClearToX0(PickContext ctx)
    {
        bool byObject = _byObject;
        IReadOnlyList<int> objectList = GetObjectList(ctx.PrintedObjects);

        var unclearArea = new List<Path>();
        float zTarget = (float)ctx.PrintZ;
        float zLow = (float)(ctx.PrintZ - 0.5);
        float zHigh = (float)(ctx.PrintZ + 0.5);

        foreach (int obj in objectList)
        {
            foreach (Box3 box in _realBoxes[obj])
            {
                bool isCurrObj = (obj == objectList[^1]) || !byObject;
                bool higherThanCurrPos = box.MaxZ > zTarget;
                if (!isCurrObj && RangeIntersect((int)box.MinZ, (int)box.MaxZ, (int)zLow, (int)zHigh))
                {
                    unclearArea.Add(ExpandObjectProjection(Rect(box), byObject, higherThanCurrPos));
                }
            }
        }

        // 原版：curr_pos − scale_(m_plate_offset) 为双精度，经 Point(double, double) 舍入。
        long cx = RoundToLong(ctx.CurrXNm - Scale(_plateOffsetX));
        long cy = RoundToLong(ctx.CurrYNm - Scale(_plateOffsetY));
        foreach (Path contour in unclearArea)
        {
            (long minX, long minY, long _, long maxY) = Extents(contour);
            if (cy < minY || cy > maxY)
            {
                continue;
            }

            if (minX <= cx)
            {
                return false;
            }
        }

        return true;
    }

    private IReadOnlyList<int> GetObjectList(IReadOnlyList<int>? printedObjects)
    {
        if (printedObjects is not null)
        {
            return printedObjects;
        }

        var all = new int[_objectCount];
        for (int i = 0; i < all.Length; i++)
        {
            all[i] = i;
        }

        return all;
    }

    private List<ExPoly> CollectObjectSlicesData(PickContext ctx, float heightRange, IReadOnlyList<int> objectList, bool byObject)
    {
        float zTarget = (float)ctx.PrintZ;
        float zLow = heightRange < 0 ? (float)(ctx.PrintZ + heightRange) : (float)ctx.PrintZ;
        float zHigh = heightRange < 0 ? (float)ctx.PrintZ : (float)(ctx.PrintZ + heightRange);
        if (zLow <= 0)
        {
            return [new ExPoly([.. _bedPolygon], [])];
        }

        var ret = new List<ExPoly>();
        foreach (int obj in objectList)
        {
            foreach (Box3 box in _realBoxes[obj])
            {
                bool higherThanCurrLayer = ctx.LayerObjectIndex == obj ? false : box.MaxZ > zTarget;
                // 原版 range_intersect 取 int 参数：各量截断。
                if (RangeIntersect((int)box.MinZ, (int)box.MaxZ, (int)zLow, (int)zHigh))
                {
                    ret.Add(new ExPoly(ExpandObjectProjection(Rect(box), byObject, higherThanCurrLayer), []));
                }
            }
        }

        return UnionEx(ToPaths(ret));
    }

    private PathList CollectLimitAreasForCamera(IReadOnlyList<int> objectList)
    {
        var ret = new PathList();
        foreach (int obj in objectList)
        {
            ret.Add(GetLimitAreaForCamera(obj));
        }

        return Union(ret);
    }

    private PathList CollectLimitAreasForRod(IReadOnlyList<int> objectList, PickContext ctx)
    {
        double rodLimitHeight = _nozzleHeightToRod + ctx.PrintZ;
        var candidates = new List<int>();
        foreach (int obj in objectList)
        {
            // 原版 printed_objects->back()；空表时原版为未定义行为，这里视为不跳过。
            if (ctx.PrintedObjects is { Count: > 0 } printed && obj == printed[^1])
            {
                continue;
            }

            if (_realBoxes[obj][0].MaxZ >= rodLimitHeight)
            {
                candidates.Add(obj);
            }
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        var boxes = new List<Box3>(candidates.Count);
        foreach (int obj in candidates)
        {
            boxes.Add(ExpandObjectBox(_realBoxes[obj][0], _byObject));
        }

        // 原版 std::sort（不稳定）按 (min.y, max.y) 升序；键相同的项后续只用到 min.y / max.y，先后不影响结果。这里用插入排序（稳定）。
        for (int i = 1; i < boxes.Count; i++)
        {
            Box3 key = boxes[i];
            int j = i - 1;
            while (j >= 0 && BoxLess(key, boxes[j]))
            {
                boxes[j + 1] = boxes[j];
                j--;
            }

            boxes[j + 1] = key;
        }

        var ranges = new List<(int First, int Second)> { (0, 0) };
        foreach (Box3 b in boxes)
        {
            if (ranges[^1].Second >= b.MinY)
            {
                ranges[^1] = (ranges[^1].First, (int)b.MaxY);   // 原版直接赋 max.y（不取较大者），int 截断
            }
            else
            {
                ranges.Add(((int)b.MinY, (int)b.MaxY));
            }
        }

        if (ranges[^1].Second < _plateHeight)
        {
            ranges.Add((_plateHeight, _plateHeight));
        }

        int lowerYPos = -1, upperYPos = -1;
        // 原版 Point unscaled_curr_pos = {unscale_(x) − m_plate_offset.x(), …}：双精度经 Point(double, double) 舍入。
        long unscaledCurrY = RoundToLong(Unscale(ctx.CurrYNm) - _plateOffsetY);
        for (int idx = 1; idx < ranges.Count; idx++)
        {
            if (unscaledCurrY >= ranges[idx - 1].Second && unscaledCurrY <= ranges[idx].First)
            {
                lowerYPos = ranges[idx - 1].Second;
                upperYPos = ranges[idx].First;
                break;
            }
        }

        if (lowerYPos == -1 && upperYPos == -1)
        {
            return [[.. _bedPolygon]];
        }

        return
        [
            [Pt(Scale(0), Scale(0)), Pt(Scale(_plateWidth), Scale(0)), Pt(Scale(_plateWidth), Scale(lowerYPos)), Pt(Scale(0), Scale(lowerYPos))],
            [Pt(Scale(0), Scale(upperYPos)), Pt(Scale(_plateWidth), Scale(upperYPos)), Pt(Scale(_plateWidth), Scale(_plateHeight)), Pt(Scale(0), Scale(_plateHeight))],
        ];
    }

    private static bool BoxLess(Box3 l, Box3 r) => l.MinY == r.MinY ? l.MaxY < r.MaxY : l.MinY < r.MinY;

    private Path ExpandObjectProjection(Path poly, bool byObject, bool higherThanCurr = true)
    {
        float radius;
        if (byObject)
        {
            radius = higherThanCurr ? (float)Scale(_clearanceRadius) : (float)Scale(_clearanceRadius / 2);
        }
        else
        {
            radius = (float)Scale(_clearanceRadius / 2);
        }

        PathList ret = Clipper1Ops.RawOffset([poly], radius, C1.JoinType.jtMiter, DefaultMiterLimit);
        return ret.Count == 0 ? [] : ret[0];
    }

    private Box3 ExpandObjectBox(Box3 box, bool byObject)
    {
        float radius = byObject ? (float)_clearanceRadius : (float)(_clearanceRadius / 2);
        return new Box3(box.MinX - radius, box.MinY - radius, box.MinZ, box.MaxX + radius, box.MaxY + radius, box.MaxZ);
    }

    private Path GetLimitAreaForCamera(int obj)
    {
        Box3 box = _realBoxes[obj][0];
        float radius = _nozzleClearanceRadius / 2;
        double d = Math.Sqrt(2) * radius;
        double minX = box.MinX - d, minY = box.MinY - d, maxX = box.MaxX + d, maxY = box.MaxY + d;
        return
        [
            new C1.IntPoint(0L, 0L),
            Pt(StdMax(Scale(maxX), 0.0), StdMax(Scale(minY), 0.0)),
            Pt(StdMax(Scale(maxX), 0.0), StdMax(Scale(maxY), 0.0)),
            Pt(StdMax(Scale(minX), 0.0), StdMax(Scale(maxY), 0.0)),
        ];
    }

    private (long X, long Y) GetObjectCenter(int obj)
    {
        Box3 box = _realBoxes[obj][0];
        long minX = RoundToLong(box.MinX), minY = RoundToLong(box.MinY);
        long maxX = RoundToLong(box.MaxX), maxY = RoundToLong(box.MaxY);
        return (RoundToLong(Scale((minX + maxX) / 2)), RoundToLong(Scale((minY + maxY) / 2)));
    }

    private (long X, long Y) GetObjectsCenter(IReadOnlyList<int> objectList)
    {
        if (objectList.Count == 0)
        {
            return (0, 0);
        }

        double sumX = 0.0, sumY = 0.0;
        long totalInstances = 0;
        foreach (int obj in objectList)
        {
            foreach (Box3 box in _realBoxes[obj])
            {
                long minX = RoundToLong(box.MinX), minY = RoundToLong(box.MinY);
                long maxX = RoundToLong(box.MaxX), maxY = RoundToLong(box.MaxY);
                double centerX = (minX + maxX) / 2f;
                double centerY = (minY + maxY) / 2f;
                sumX += centerX;
                sumY += centerY;
                totalInstances += 1;
            }
        }

        return ((long)Scale(sumX / totalInstances), (long)Scale(sumY / totalInstances));
    }

    private (long X, long Y) PickPosForCurrLayer(PickContext ctx)
    {
        float heightGap = 0;
        if (ctx.CurrExtruderId != ctx.PictureExtruderId)
        {
            if (_liftableExtruderId.HasValue && ctx.PictureExtruderId != _liftableExtruderId.Value && _extruderHeightGap.HasValue)
            {
                heightGap = -_extruderHeightGap.Value;
            }
        }

        bool byObject = _byObject;
        IReadOnlyList<int> objectList = GetObjectList(ctx.PrintedObjects);

        List<ExPoly> layerSlices = CollectObjectSlicesData(ctx, heightGap, objectList, byObject);
        PathList cameraLimitAreas = CollectLimitAreasForCamera(objectList);
        PathList rodLimitAreas = byObject ? CollectLimitAreasForRod(objectList, ctx) : [];
        List<ExPoly> unplacableArea = UnionEx(ToPaths(UnionEx(ToPaths(layerSlices), cameraLimitAreas)), rodLimitAreas);
        List<ExPoly> extruderPrintableArea = _extruderPrintableArea[ctx.PictureExtruderId];

        List<ExPoly> safeArea = DiffEx(ToPaths(extruderPrintableArea), ToPaths(unplacableArea));
        safeArea = OpeningEx(safeArea, (float)Scale(FilterThreshold));

        (long X, long Y) centerP = byObject && ctx.PrintedObjects is { Count: > 0 } printed
            ? GetObjectCenter(printed[^1])
            : GetObjectsCenter(objectList);

        List<ExPoly> pathCollisionArea = [];
        if (byObject)
        {
            List<int>? objectWithoutCurr = ctx.PrintedObjects is null ? null : [.. ctx.PrintedObjects];
            if (objectWithoutCurr is { Count: > 0 })
            {
                objectWithoutCurr.RemoveAt(objectWithoutCurr.Count - 1);
            }

            List<ExPoly> layerSlicesWithoutCurr = CollectObjectSlicesData(ctx, heightGap, GetObjectList(objectWithoutCurr), byObject);
            pathCollisionArea = UnionEx(ToPaths(layerSlicesWithoutCurr), rodLimitAreas);
        }

        return PickPosInternal(centerP, safeArea, pathCollisionArea, byObject, ctx.FarthestPoint);
    }

    private (long X, long Y) PickPosForAllLayer(PickContext ctx)
    {
        bool byObject = _byObject;
        if (byObject)
        {
            return (0, 0);
        }

        float heightGap = 0;
        if (ctx.CurrExtruderId != ctx.PictureExtruderId)
        {
            if (_liftableExtruderId.HasValue && ctx.PictureExtruderId != _liftableExtruderId.Value && _extruderHeightGap.HasValue)
            {
                heightGap = _extruderHeightGap.Value;
            }
        }

        if (ctx.PrintZ < heightGap)
        {
            return (0, 0);
        }

        if (_allLayerPos is { } cached)
        {
            return cached;
        }

        var objectProjections = new PathList();
        IReadOnlyList<int> objectList = GetObjectList(null);
        foreach (int obj in objectList)
        {
            foreach (Box3 box in _realBoxes[obj])
            {
                C1.IntPoint minP = Pt(Scale(box.MinX), Scale(box.MinY));
                C1.IntPoint maxP = Pt(Scale(box.MaxX), Scale(box.MaxY));
                Path objProj = [new C1.IntPoint(minP.X, minP.Y), new C1.IntPoint(maxP.X, minP.Y), new C1.IntPoint(maxP.X, maxP.Y), new C1.IntPoint(minP.X, maxP.Y)];
                objectProjections.Add(ExpandObjectProjection(objProj, byObject));
            }
        }

        objectProjections = Union(objectProjections);
        PathList cameraLimitAreas = CollectLimitAreasForCamera(objectList);
        var both = new PathList(objectProjections.Count + cameraLimitAreas.Count);
        both.AddRange(objectProjections);
        both.AddRange(cameraLimitAreas);
        PathList unplacableArea = Union(both);

        List<ExPoly> extruderPrintableArea = [];
        if (_extruderPrintableArea.Length > 1)
        {
            extruderPrintableArea = IntersectionEx(ToPaths(_extruderPrintableArea[0]), ToPaths(_extruderPrintableArea[1]));
        }
        else if (_extruderPrintableArea.Length == 1)
        {
            extruderPrintableArea = _extruderPrintableArea[0];
        }

        List<ExPoly> safeArea = DiffEx(ToPaths(extruderPrintableArea), unplacableArea);
        safeArea = OpeningEx(safeArea, (float)Scale(FilterThreshold));

        (long X, long Y) startingPos = GetObjectsCenter(objectList);

        // 原版此处不传 farthest_point（缺省 nullopt）。
        (long X, long Y) pos = PickPosInternal(startingPos, safeArea, [], byObject, null);
        _allLayerPos = pos;
        return pos;
    }

    /// <summary>原版 pick_pos_internal：当前点已在安全区内则原样返回；否则沿安全区各环的每条边按 L1 长 5 mm 取候选点，每条边只把罚值最小者压入容量 5 的最大堆，最后按弹出次序反转逐个检查路径碰撞。</summary>
    private static (long X, long Y) PickPosInternal((long X, long Y) currPos, List<ExPoly> safeAreas, List<ExPoly> pathCollisionArea, bool detectPathCollision,
        (long X, long Y)? farthestPoint)
    {
        foreach (ExPoly p in safeAreas)
        {
            if (Contains(p, currPos.X, currPos.Y))
            {
                return currPos;
            }
        }

        if (safeAreas.Count == 0)
        {
            return (0, 0);
        }

        var maxHeap = new CandidateHeap();
        double candidatePointSegment = Scale(5), weightOfCamera = 1.0 / 3.0;

        double PenaltyFunc(long cx, long cy)
        {
            if (farthestPoint is { } f)
            {
                // 最远点模式：取离最远点 L1 最近的候选。
                return Math.Abs(f.X - cx) + Math.Abs(f.Y - cy);
            }

            // 移动距离 + 相机遮挡罚值（DefaultCameraPos = (0, 0)）。
            return (Math.Abs(currPos.X - cx) + Math.Abs(currPos.Y - cy)) - (weightOfCamera * (Math.Abs(0 - cx) + Math.Abs(0 - cy)));
        }

        foreach (ExPoly expoly in safeAreas)
        {
            var polys = new List<Path>(expoly.Holes.Count + 1) { expoly.Contour };
            polys.AddRange(expoly.Holes);
            foreach (Path poly in polys)
            {
                for (int idx = 0; idx < poly.Count; idx++)
                {
                    int next = idx + 1 == poly.Count ? 0 : idx + 1;
                    double bestPenalty = double.MaxValue;
                    long bestX = 0, bestY = 0;
                    C1.IntPoint a = poly[idx], b = poly[next];
                    if (Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) < candidatePointSegment)
                    {
                        bestX = a.X;   // 短边只看起点
                        bestY = a.Y;
                        bestPenalty = PenaltyFunc(bestX, bestY);
                    }
                    else
                    {
                        long dirX = b.X - a.X, dirY = b.Y - a.Y;
                        double lengthL1 = Math.Abs(dirX) + Math.Abs(dirY);
                        int numSteps = (int)(lengthL1 / candidatePointSegment);
                        // 原版按 L1 长度而非步数求步长（先乘后除，再截断成 coord_t）。
                        dirX = (long)((double)dirX * candidatePointSegment / lengthL1);
                        dirY = (long)((double)dirY * candidatePointSegment / lengthL1);
                        for (int i = 0; i <= numSteps; i++)
                        {
                            long cx = a.X + (dirX * i), cy = a.Y + (dirY * i);
                            double dist = PenaltyFunc(cx, cy);
                            if (dist < bestPenalty)
                            {
                                bestPenalty = dist;
                                bestX = cx;
                                bestY = cy;
                            }
                        }
                    }

                    maxHeap.Push(new Candidate(bestPenalty, bestX, bestY));
                    if (maxHeap.Count > MaxCandidateSize)
                    {
                        maxHeap.Pop();
                    }
                }
            }
        }

        var topCandidates = new List<(long X, long Y)>();
        while (maxHeap.Count > 0)
        {
            Candidate top = maxHeap.Top;
            topCandidates.Add((top.X, top.Y));
            maxHeap.Pop();
        }

        topCandidates.Reverse();

        foreach ((long X, long Y) p in topCandidates)
        {
            if (!detectPathCollision)
            {
                return p;
            }

            if (IntersectionPlIsEmpty(currPos, p, pathCollisionArea))
            {
                return p;
            }
        }

        return (0, 0);
    }

    private readonly record struct Candidate(double Dist, long X, long Y);

    /// <summary>
    /// 原版 <c>std::priority_queue&lt;CandidatePoint&gt;</c>（vector + std::less 的最大堆）。罚值相等时的先后由库的堆算法决定、标准未规定：
    /// 照比对基准的 Windows 构建（MSVC STL <c>push_heap</c> / <c>pop_heap</c>，<see cref="MsvcStl"/>；两子相等取右子）。
    /// </summary>
    private sealed class CandidateHeap
    {
        private static readonly Func<Candidate, Candidate, bool> Less = static (a, b) => a.Dist < b.Dist;
        private readonly List<Candidate> _a = [];

        public int Count => _a.Count;

        public Candidate Top => _a[0];

        public void Push(Candidate c)
        {
            _a.Add(c);
            MsvcStl.PushHeap(CollectionsMarshal.AsSpan(_a), Less);
        }

        public void Pop()
        {
            MsvcStl.PopHeap(CollectionsMarshal.AsSpan(_a), Less);
            _a.RemoveAt(_a.Count - 1);
        }
    }

    // ---- 几何：按原版 ClipperUtils 的组合口径〔Lix：ClipperUtils.cpp〕 ----

    private static PathList ToPaths(List<ExPoly> src)
    {
        var paths = new PathList();
        foreach (ExPoly e in src)
        {
            paths.Add(e.Contour);
            paths.AddRange(e.Holes);
        }

        return paths;
    }

    private static PathList Diff(PathList subject, PathList clip) => Clipper1Ops.Boolean(C1.ClipType.ctDifference, subject, clip);

    private static PathList Union(PathList subject) => Clipper1Ops.Boolean(C1.ClipType.ctUnion, subject, []);

    private static List<ExPoly> DiffEx(PathList subject, PathList clip) => ClipperEx(C1.ClipType.ctDifference, subject, clip);

    private static List<ExPoly> IntersectionEx(PathList subject, PathList clip) => ClipperEx(C1.ClipType.ctIntersection, subject, clip);

    private static List<ExPoly> UnionEx(PathList subject) => ClipperEx(C1.ClipType.ctUnion, subject, []);

    private static List<ExPoly> UnionEx(PathList subject, PathList clip) => ClipperEx(C1.ClipType.ctUnion, subject, clip);

    private static List<ExPoly> ClipperEx(C1.ClipType op, PathList subject, PathList clip)
    {
        PathList output = Clipper1Ops.Boolean(op, subject, clip);
        return output.Count == 0 ? [] : FromTree(Clipper1Ops.UnionTree(output));
    }

    private static List<ExPoly> OpeningEx(List<ExPoly> src, float delta)
    {
        PathList shrunk = ExPolygonsOffset(src, -delta);
        return FromTree(Clipper1Ops.ExpandTree(shrunk, delta, C1.JoinType.jtMiter, DefaultMiterLimit));
    }

    private static PathList ExPolygonsOffset(List<ExPoly> src, float delta)
    {
        var output = new PathList();
        int collected = 0;
        foreach (ExPoly e in src)
        {
            PathList contours = OffsetOne(e.Contour, delta);
            if (contours.Count == 0)
            {
                continue;
            }

            if (e.Holes.Count == 0)
            {
                output.AddRange(contours);
            }
            else
            {
                var holes = new PathList();
                foreach (Path hole in e.Holes)
                {
                    holes.AddRange(OffsetOne(hole, -delta));
                }

                if (holes.Count == 0)
                {
                    output.AddRange(contours);
                }
                else if (delta < 0)
                {
                    PathList diff = Clipper1Ops.Boolean(C1.ClipType.ctDifference, contours, holes);
                    if (diff.Count == 0)
                    {
                        continue;
                    }

                    output.AddRange(diff);
                }
                else
                {
                    output.AddRange(contours);
                    foreach (Path h in holes)
                    {
                        h.Reverse();
                        output.Add(h);
                    }
                }
            }

            collected++;
        }

        return collected > 1 && delta > 0 ? Clipper1Ops.Union(output) : output;
    }

    private static PathList OffsetOne(Path ring, float delta)
    {
        if (NativeClipper1.Enabled)
        {
            return NativeClipper1.Offset([ring], C1.JoinType.jtMiter, C1.EndType.etClosedPolygon, false, delta, DefaultMiterLimit, Math.Abs(delta * ShortestEdgeFactor));
        }

        var co = new C1.ClipperOffset { ShortestEdgeLength = Math.Abs(delta * ShortestEdgeFactor), MiterLimit = DefaultMiterLimit };
        co.AddPath(ring, C1.JoinType.jtMiter, C1.EndType.etClosedPolygon);
        var result = new PathList();
        co.Execute(ref result, delta);
        return result;
    }

    private static bool IntersectionPlIsEmpty((long X, long Y) a, (long X, long Y) b, List<ExPoly> clip)
    {
        var c = new C1.Clipper();
        c.AddPath([new C1.IntPoint(a.X, a.Y), new C1.IntPoint(b.X, b.Y)], C1.PolyType.ptSubject, false);
        c.AddPaths(ToPaths(clip), C1.PolyType.ptClip, true);
        var tree = new C1.PolyTree();
        c.Execute(C1.ClipType.ctIntersection, tree, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero);
        return !AnyContour(tree);
    }

    private static bool AnyContour(C1.PolyNode node)
    {
        if (node.Contour.Count > 0)
        {
            return true;
        }

        foreach (C1.PolyNode child in node.Childs)
        {
            if (AnyContour(child))
            {
                return true;
            }
        }

        return false;
    }

    private static List<ExPoly> FromTree(C1.PolyTree tree)
    {
        var ret = new List<ExPoly>();
        foreach (C1.PolyNode n in tree.Childs)
        {
            AddNode(n, ret);
        }

        return ret;
    }

    private static void AddNode(C1.PolyNode node, List<ExPoly> ret)
    {
        var holes = new List<Path>(node.ChildCount);
        ret.Add(new ExPoly(node.Contour, holes));
        foreach (C1.PolyNode hole in node.Childs)
        {
            holes.Add(hole.Contour);
            foreach (C1.PolyNode inner in hole.Childs)
            {
                AddNode(inner, ret);
            }
        }
    }

    private static bool Contains(ExPoly e, long x, long y)
    {
        var pt = new C1.IntPoint(x, y);
        int r = C1.Clipper.PointInPolygon(pt, e.Contour);
        if (r == 0)
        {
            return false;
        }

        foreach (Path hole in e.Holes)
        {
            if (C1.Clipper.PointInPolygon(pt, hole) == 1)
            {
                return false;
            }
        }

        return true;
    }

    internal (long X, long Y) ToPlate(Geo.Point2 bed) => (bed.X - RoundToLong(Scale(_plateOffsetX)), bed.Y - RoundToLong(Scale(_plateOffsetY)));

    // ---- 数值：原版宏与构造的逐位口径 ----

    private static double Scale(double v) => v / ScalingFactor;

    private static double Unscale(double v) => v * ScalingFactor;

    private static long RoundToLong(double v)
    {
        double t = Math.Truncate(v);
        if (Math.Abs(v - t) >= 0.5)
        {
            t += v < 0 ? -1.0 : 1.0;
        }

        return (long)t;
    }

    private static C1.IntPoint Pt(double x, double y) => new(RoundToLong(x), RoundToLong(y));

    private static C1.IntPoint Translate(C1.IntPoint p, long dx, long dy) => new(p.X + dx, p.Y + dy);

    private static double StdMax(double a, double b) => a < b ? b : a;

    private static bool RangeIntersect(int left1, int right1, int left2, int right2)
    {
        if (left1 <= left2 && left2 <= right1)
        {
            return true;
        }

        if (left2 <= left1 && left1 <= right2)
        {
            return true;
        }

        return false;
    }

    private static Path Rect(Box3 box) =>
    [
        Pt(Scale(box.MinX), Scale(box.MinY)),
        Pt(Scale(box.MaxX), Scale(box.MinY)),
        Pt(Scale(box.MaxX), Scale(box.MaxY)),
        Pt(Scale(box.MinX), Scale(box.MaxY)),
    ];

    private static (long MinX, long MinY, long MaxX, long MaxY) Extents(Path pts)
    {
        if (pts.Count == 0)
        {
            return (0, 0, 0, 0);
        }

        long minX = pts[0].X, minY = pts[0].Y, maxX = pts[0].X, maxY = pts[0].Y;
        foreach (C1.IntPoint p in pts)
        {
            minX = Math.Min(minX, p.X);
            minY = Math.Min(minY, p.Y);
            maxX = Math.Max(maxX, p.X);
            maxY = Math.Max(maxY, p.Y);
        }

        return (minX, minY, maxX, maxY);
    }
}
