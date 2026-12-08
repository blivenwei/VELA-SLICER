using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Text;

internal static partial class SurfaceCutter
{
    private struct ProjectionDistance
    {
        public ProjectionDistance()
        {
        }

        public uint ModelIndex = uint.MaxValue;
        public uint AoiIndex = uint.MaxValue;
        public uint PatchIndex = uint.MaxValue;
        public float Distance = float.MaxValue;
    }

    private static float CalcDistance(Vec3d p, uint pi, CutMesh shapesMesh, float projectionRatio)
    {
        Vec3d start = shapesMesh.Point((int)(2 * pi));
        Vec3d end = shapesMesh.Point((int)((2 * pi) + 1));
        int maxI = 0;
        float maxVal = 0f;
        for (int i = 0; i < 3; i++)
        {
            float val = (float)(At(start, i) - At(end, i));
            if (val < 0f)
            {
                val *= -1f;
            }

            if (maxVal < val)
            {
                maxVal = val;
                maxI = i;
            }
        }

        float fromStart = (float)(At(p, maxI) - At(start, maxI));
        float bestDistance = (float)(projectionRatio * (At(end, maxI) - At(start, maxI)));
        return fromStart - bestDistance;
    }

    private static double At(Vec3d v, int i) => i switch
    {
        0 => v.X,
        1 => v.Y,
        _ => v.Z,
    };

    private static List<ProjectionDistance>[] CalcDistances(List<SurfacePatch> patches, List<ModelData> models, ShapeMesh shapesMesh, uint countShapesPoints, float projectionRatio)
    {
        var result = new List<ProjectionDistance>[countShapesPoints];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = [];
        }

        for (int patchIndex = 0; patchIndex < patches.Count; patchIndex++)
        {
            SurfacePatch patch = patches[patchIndex];
            IntersectingElement?[] vertShapeMap = models[patch.ModelId].VertShape;
            int[] cvt = patch.Cvt;
            foreach (List<int> loop in patch.Loops)
            {
                foreach (int viPatch in loop)
                {
                    int viModel = cvt[viPatch];
                    if (viModel < 0)
                    {
                        continue;
                    }

                    IntersectingElement? ie = vertShapeMap[viModel];
                    if (ie is null)
                    {
                        continue;
                    }

                    uint pi = ie.Value.ShapePointIndex;
                    Vec3d p = patch.Mesh.Point(viPatch);
                    float distance = CalcDistance(p, pi, shapesMesh.Mesh, projectionRatio);
                    result[pi].Add(new ProjectionDistance { ModelIndex = (uint)patch.ModelId, AoiIndex = (uint)patch.AoiId, PatchIndex = (uint)patchIndex, Distance = distance });
                }
            }
        }

        return result;
    }

    private static float CalcSizeSq(long x, long y) => ((float)x * x) + ((float)y * y);

    private struct ClosePoint
    {
        public ClosePoint()
        {
        }

        public uint Index = uint.MaxValue;
        public float DistSq = float.MaxValue;
    }

    private sealed class SearchData
    {
        public List<(double Ax, double Ay, double Bx, double By)> Lines { get; } = [];

        public List<uint> Cvt { get; } = [];
    }

    private static SearchData CreateSearchData(List<ExPolygon> shapes, bool[] mask)
    {
        var sd = new SearchData();
        uint index = 0;
        void AddLines(List<Point2> poly)
        {
            double prevX = poly[^1].X, prevY = poly[^1].Y;
            bool usePoint = mask[index + poly.Count - 1];
            foreach (Point2 p in poly)
            {
                if (!usePoint)
                {
                    usePoint = mask[index];
                    if (usePoint)
                    {
                        prevX = p.X;
                        prevY = p.Y;
                    }
                }
                else if (!mask[index])
                {
                    usePoint = false;
                }
                else
                {
                    sd.Lines.Add((prevX, prevY, p.X, p.Y));
                    sd.Cvt.Add(index);
                    prevX = p.X;
                    prevY = p.Y;
                }

                ++index;
            }
        }

        foreach (ExPolygon shape in shapes)
        {
            AddLines(shape.Contour);
            foreach (List<Point2> hole in shape.Holes)
            {
                AddLines(hole);
            }
        }

        return sd;
    }

    /// <summary>
    /// AABBTreeLines::squared_distance_to_indexed_lines：最近段与最近点；没有比 <paramref name="maxSqrDist"/> 更近者时返回 −1。
    /// 逐段比较，距离相同取段号小者（原版 AABB 树取遍历先到者）。段距离公式同 line_alg::distance_to_squared。
    /// </summary>
    private static double SquaredDistanceToLines(SearchData sd, double px, double py, out int lineIdx, out (double X, double Y) hit, double maxSqrDist = double.PositiveInfinity)
    {
        lineIdx = -1;
        hit = default;
        double best = maxSqrDist;
        for (int i = 0; i < sd.Lines.Count; i++)
        {
            (double ax, double ay, double bx, double by) = sd.Lines[i];
            double vx = bx - ax, vy = by - ay;
            double vax = px - ax, vay = py - ay;
            double l2 = (vx * vx) + (vy * vy);
            double d;
            (double X, double Y) nearest;
            if (l2 == 0.0)
            {
                nearest = (ax, ay);
                d = (vax * vax) + (vay * vay);
            }
            else
            {
                double t = ((vax * vx) + (vay * vy)) / l2;
                if (t <= 0.0)
                {
                    nearest = (ax, ay);
                    d = (vax * vax) + (vay * vay);
                }
                else if (t >= 1.0)
                {
                    nearest = (bx, by);
                    double wx = px - bx, wy = py - by;
                    d = (wx * wx) + (wy * wy);
                }
                else
                {
                    nearest = (ax + (t * vx), ay + (t * vy));
                    double wx = (t * vx) - vax, wy = (t * vy) - vay;
                    d = (wx * wx) + (wy * wy);
                }
            }

            if (d < best)
            {
                best = d;
                lineIdx = i;
                hit = nearest;
            }
        }

        return lineIdx < 0 ? -1 : best;
    }

    private static List<Point2> PolygonOf(ExPolygon shape, uint polygonIndex) => polygonIndex == 0 ? shape.Contour : shape.Holes[(int)polygonIndex - 1];

    private static uint GetClosestPointIndex(SearchData sd, int lineIdx, (double X, double Y) hitPoint, List<ExPolygon> shapes, ExPolygonsIndices s2i)
    {
        (double ax, double ay, double bx, double by) = sd.Lines[lineIdx];
        double dirX = Math.Abs(ax - bx), dirY = Math.Abs(ay - by);
        bool useX = dirX > dirY;
        double la = useX ? ax : ay, lb = useX ? bx : by, h = useX ? hitPoint.X : hitPoint.Y;
        bool useIndex = Math.Abs(la - h) > Math.Abs(lb - h);
        uint pointIndex = sd.Cvt[lineIdx];
        if (useIndex)
        {
            return pointIndex;
        }

        ExPolygonsIndex id = s2i.Cvt(pointIndex);
        if (id.PointIndex != 0)
        {
            return pointIndex - 1;
        }

        ExPolygon shape = shapes[(int)id.ExpolygonsIndex];
        uint countPolygonPoints = (uint)PolygonOf(shape, id.PolygonIndex).Count;
        return pointIndex + (countPolygonPoints - 1);
    }

    private static uint FindClosestPointIndex(Point2 p, List<ExPolygon> shapes, ExPolygonsIndices s2i, bool[] mask)
    {
        SearchData sd = CreateSearchData(shapes, mask);
        if (sd.Lines.Count == 0)
        {
            // no lines in expolygon, check whether exist point to start
            double closestSquareDistance = double.PositiveInfinity;
            uint closestId = uint.MaxValue;
            for (uint i = 0; i < mask.Length; i++)
            {
                if (!mask[i])
                {
                    continue;
                }

                ExPolygonsIndex ei = s2i.Cvt(i);
                Point2 sp = PolygonOf(shapes[(int)ei.ExpolygonsIndex], ei.PolygonIndex)[(int)ei.PointIndex];
                double dx = p.X - sp.X, dy = p.Y - sp.Y;
                double squareDistance = (dx * dx) + (dy * dy);
                if (closestId >= mask.Length || closestSquareDistance > squareDistance)
                {
                    closestId = i;
                    closestSquareDistance = squareDistance;
                }
            }

            return closestId;
        }

        SquaredDistanceToLines(sd, p.X, p.Y, out int lineIdx, out (double X, double Y) hitPoint);
        return GetClosestPointIndex(sd, lineIdx, hitPoint, shapes, s2i);
    }

    private static (uint Finished, uint Unfinished) FindClosestPointPair(List<ExPolygon> shapes, bool[] doneShapes, ExPolygonsIndices s2i, bool[] mask)
    {
        bool[] unfinishedMask = (bool[])mask.Clone();
        uint index = 0;
        for (int shapeIndex = 0; shapeIndex < shapes.Count; shapeIndex++)
        {
            uint count = CountPoints(shapes[shapeIndex]);
            if (doneShapes[shapeIndex])
            {
                for (uint i = 0; i < count; ++i, ++index)
                {
                    unfinishedMask[index] = false;
                }
            }
            else
            {
                index += count;
            }
        }

        SearchData sd = CreateSearchData(shapes, unfinishedMask);
        uint finishIdx = uint.MaxValue;
        int unfinishedLineIdx = -1;
        (double X, double Y) cpHit = default;
        double cpDistanceSq = double.MaxValue;
        index = 0;
        for (int shapeIndex = 0; shapeIndex < shapes.Count; shapeIndex++)
        {
            ExPolygon shape = shapes[shapeIndex];
            if (!doneShapes[shapeIndex])
            {
                index += CountPoints(shape);
                continue;
            }

            void SearchInPolygon(List<Point2> polygon)
            {
                for (int i = 0; i < polygon.Count; ++i, ++index)
                {
                    if (!mask[index])
                    {
                        continue;
                    }

                    double distanceSq = SquaredDistanceToLines(sd, polygon[i].X, polygon[i].Y, out int lineIdx, out (double X, double Y) hitPoint, cpDistanceSq);
                    if (distanceSq < 0 || distanceSq >= cpDistanceSq)
                    {
                        continue;
                    }

                    cpDistanceSq = distanceSq;
                    unfinishedLineIdx = lineIdx;
                    cpHit = hitPoint;
                    finishIdx = index;
                }
            }

            SearchInPolygon(shape.Contour);
            foreach (List<Point2> hole in shape.Holes)
            {
                SearchInPolygon(hole);
            }
        }

        if (finishIdx == uint.MaxValue)
        {
            return (uint.MaxValue, uint.MaxValue);
        }

        uint unfinishedIdx = GetClosestPointIndex(sd, unfinishedLineIdx, cpHit, shapes, s2i);
        return (finishIdx, unfinishedIdx);
    }

    private static uint CountPoints(ExPolygon shape)
    {
        uint n = (uint)shape.Contour.Count;
        foreach (List<Point2> h in shape.Holes)
        {
            n += (uint)h.Count;
        }

        return n;
    }

    private static int GetClosestProjection(List<ProjectionDistance> distance, float wantedDistance)
    {
        float minD = float.MaxValue;
        int minPd = -1;
        for (int i = 0; i < distance.Count; i++)
        {
            float d = MathF.Abs(distance[i].Distance - wantedDistance);
            if (minD > d)
            {
                minD = d;
                minPd = i;
            }
        }

        return minPd;
    }

    private static void FillPolygonDistances(ProjectionDistance pd, uint index, ExPolygonsIndex id, ProjectionDistance[] result, ExPolygon shape, List<ProjectionDistance>[] distances)
    {
        List<Point2> points = PolygonOf(shape, id.PolygonIndex);
        uint firstIndex = index - id.PointIndex;
        uint lastIndex = firstIndex + (uint)points.Count;
        uint actIndex = index;
        ProjectionDistance actPd = pd;
        result[actIndex] = pd;

        bool ExistNext(uint nxtIndex)
        {
            int nxt = GetClosestProjection(distances[nxtIndex], actPd.Distance);
            if (nxt < 0)
            {
                return false;
            }

            result[nxtIndex] = distances[nxtIndex][nxt];
            actIndex = nxtIndex;
            actPd = result[nxtIndex];
            return true;
        }

        // last index in circle
        uint finishIndex = (index == firstIndex) ? (lastIndex - 1) : (index - 1);

        // Positive iteration inside polygon
        do
        {
            uint nxtIndex = actIndex + 1;
            if (nxtIndex == lastIndex)
            {
                nxtIndex = firstIndex;
            }

            if (!ExistNext(nxtIndex))
            {
                break;
            }
        }
        while (actIndex != finishIndex);

        // when all results for polygon are set no neccessary to iterate negative
        if (actIndex == finishIndex)
        {
            return;
        }

        actIndex = index;
        actPd = pd;

        // Negative iteration inside polygon
        while (true)
        {
            uint nxtIndex = (actIndex == firstIndex) ? (lastIndex - 1) : (actIndex - 1);
            if (nxtIndex == index || !ExistNext(nxtIndex))
            {
                break; // 原版此处 assert(nxt_index != index)；防止环全部有值时死循环
            }
        }
    }

    private static void FillShapeDistances(uint startIndex, ProjectionDistance startPd, ProjectionDistance[] result, ExPolygonsIndices s2i, ExPolygon shape, List<ProjectionDistance>[] distances)
    {
        uint expolygonsIndex = s2i.Cvt(startIndex).ExpolygonsIndex;
        uint firstShapeIndex = s2i.Cvt(new ExPolygonsIndex(expolygonsIndex, 0, 0));
        do
        {
            FillPolygonDistances(startPd, startIndex, s2i.Cvt(startIndex), result, shape, distances);

            ClosePoint FindCloseFinishedPoint(Point2 p)
            {
                uint idx = firstShapeIndex;
                var cp = new ClosePoint();
                void CheckFinishedPoints(List<Point2> pts)
                {
                    foreach (Point2 q in pts)
                    {
                        if (result[idx].AoiIndex == uint.MaxValue)
                        {
                            ++idx;
                            continue;
                        }

                        float distance = CalcSizeSq(q.X - p.X, q.Y - p.Y);
                        if (cp.DistSq > distance)
                        {
                            cp.DistSq = distance;
                            cp.Index = idx;
                        }

                        ++idx;
                    }
                }

                CheckFinishedPoints(shape.Contour);
                foreach (List<Point2> h in shape.Holes)
                {
                    CheckFinishedPoints(h);
                }

                return cp;
            }

            // find next closest pair of points (finished + unfinished) in ExPolygon
            startIndex = uint.MaxValue;
            float distSq = float.MaxValue;
            uint index = firstShapeIndex;
            void CheckUnfinishedPoints(List<Point2> pts)
            {
                foreach (Point2 p in pts)
                {
                    if (result[index].AoiIndex != uint.MaxValue || distances[index].Count == 0)
                    {
                        ++index;
                        continue;
                    }

                    ClosePoint cp = FindCloseFinishedPoint(p);
                    if (distSq > cp.DistSq)
                    {
                        distSq = cp.DistSq;
                        startIndex = index;
                    }

                    ++index;
                }
            }

            CheckUnfinishedPoints(shape.Contour);
            foreach (List<Point2> h in shape.Holes)
            {
                CheckUnfinishedPoints(h);
            }


            // 原版 start_pd 不更新：下一轮仍以最初的 start_pd 起填
        }
        while (startIndex != uint.MaxValue);
    }

    private static ProjectionDistance[] ChooseBestDistance(List<ProjectionDistance>[] distances, List<ExPolygon> shapes, Point2 start, ExPolygonsIndices s2i, List<SurfacePatch> patches)
    {
        // vector of patches for shape
        var shapesPatches = new List<uint>[shapes.Count];
        for (int i = 0; i < shapesPatches.Length; i++)
        {
            shapesPatches[i] = [];
        }

        for (int p = 0; p < patches.Count; p++)
        {
            shapesPatches[patches[p].ShapeId].Add((uint)p);
        }

        // collect one closest projection for each outline point
        var result = new ProjectionDistance[distances.Length];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = new ProjectionDistance();
        }

        var finishedShapes = new bool[shapes.Count];
        float wantedDistance = 0f;
        var maskDistances = new bool[s2i.Count];
        for (int i = 0; i < distances.Length; i++)
        {
            maskDistances[i] = distances[i].Count != 0;
        }

        // Select point from shapes(text contour) which is closest to center (all in 2d)
        uint unfinishedIndex = FindClosestPointIndex(start, shapes, s2i, maskDistances);
        if (unfinishedIndex >= s2i.Count)
        {
            return result; // no point to select
        }

        while (true)
        {
            int pdi = GetClosestProjection(distances[unfinishedIndex], wantedDistance);
            if (pdi < 0)
            {
                break; // 原版 assert(pd != nullptr)
            }

            ProjectionDistance pd = distances[unfinishedIndex][pdi];
            uint expolygonsIndex = s2i.Cvt(unfinishedIndex).ExpolygonsIndex;
            ExPolygon shape = shapes[(int)expolygonsIndex];
            List<uint> shapePatches = shapesPatches[(int)expolygonsIndex];
            if (shapePatches.Count == 1)
            {
                // Speed up, only one patch so copy distance from patch
                uint firstShapeIndex = s2i.Cvt(new ExPolygonsIndex(expolygonsIndex, 0, 0));
                uint lastShapeIndex = firstShapeIndex + CountPoints(shape);
                for (uint i = firstShapeIndex; i < lastShapeIndex; ++i)
                {
                    List<ProjectionDistance> pds = distances[i];
                    if (pds.Count == 0)
                    {
                        continue;
                    }

                    result[i] = pds[0];
                    if (pds.Count == 1)
                    {
                        continue;
                    }

                    float relativeDistance = MathF.Abs(result[i].Distance - pd.Distance);

                    // patch could contain multiple value for one outline point so choose closest to start point
                    for (int k = 1; k < pds.Count; ++k)
                    {
                        float relativeDistance2 = MathF.Abs(pds[k].Distance - pd.Distance);
                        if (relativeDistance > relativeDistance2)
                        {
                            relativeDistance = relativeDistance2;
                            result[i] = pds[k];
                        }
                    }
                }
            }
            else
            {
                // multiple patches for expolygon
                FillShapeDistances(unfinishedIndex, pd, result, s2i, shape, distances);
            }

            finishedShapes[expolygonsIndex] = true;

            // The most close points between finished and unfinished shapes
            (uint finished, uint unfinished) = FindClosestPointPair(shapes, finishedShapes, s2i, maskDistances);

            // detection of end (best doesn't have value)
            if (finished == uint.MaxValue)
            {
                break;
            }

            wantedDistance = result[finished].Distance;
            unfinishedIndex = unfinished;
        }

        return result;
    }
}
