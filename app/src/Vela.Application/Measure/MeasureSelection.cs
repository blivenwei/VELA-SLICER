using System.Globalization;

namespace Vela.Application.Measure;

/// <summary>The part a measured feature lies on (scene summary indices).</summary>
public readonly record struct MeasureVolume(int Object, int Instance, int Volume);

/// <summary>One selected (or hovered) feature. <see cref="Source"/> is the feature the cursor was on, <see cref="Feature"/> what is
/// measured: the same feature, a point on it (Shift) or its centre (<see cref="IsCenter"/>, the centre sphere). All coordinates
/// are world millimetres.</summary>
public sealed class MeasureItem
{
    public bool IsCenter { get; }
    public MeasureFeature Source { get; }
    public MeasureFeature Feature { get; }
    public MeasureVolume Volume { get; }
    public bool Updated { get; }

    public MeasureItem(bool isCenter, MeasureFeature source, MeasureFeature feature, MeasureVolume volume, bool updated = false)
    { IsCenter = isCenter; Source = source; Feature = feature; Volume = volume; Updated = updated; }

    /// <summary>The same item marked as recomputed (<see cref="Updated"/>).</summary>
    public MeasureItem AsUpdated() => new(IsCenter, Source, Feature, Volume, true);

    public static MeasureItem Of(MeasureFeature feature, MeasureVolume volume) => new(false, feature, feature, volume);

    public static MeasureItem PointOn(MeasureFeature source, Vec3d point, MeasureVolume volume) => new(false, source, MeasureFeature.Point(point), volume);

    /// <summary>Item equality over feature equality; the part is compared too.</summary>
    public bool SameAs(MeasureItem? other) => other is not null && IsCenter == other.IsCenter && Volume == other.Volume
        && MeasureSelection.SameFeature(Source, other.Source) && MeasureSelection.SameFeature(Feature, other.Feature);

    /// <summary>The feature as the cursor found it (source == feature).</summary>
    public bool IsWholeFeature => MeasureSelection.SameFeature(Source, Feature);
}

/// <summary>What a click did to the selection (for the status text and tests).</summary>
public enum MeasureClick { SelectedFirst, SelectedSecond, ReplacedSecond, DeselectedSecond, DeselectedFirst, PromotedSecond, SwitchedFirst, SwitchedSecond }

public readonly record struct MeasureRow(string Label, string Value, string Unit);

/// <summary>The measure tool's selection state machine, without rendering. Scene changes (<see cref="SceneChanged"/>) clear the
/// selection except while the tool's own scale is on its way (<see cref="NoteOwnScale"/> .. <see cref="EndOwnScale"/>).</summary>
public sealed class MeasureSelection
{
    public MeasureItem? First { get; private set; }
    public MeasureItem? Second { get; private set; }
    /// <summary>"Feature 1 has been reset, feature 2 has been feature 1" while only one is selected.</summary>
    public bool ShowResetFirstTip { get; private set; }
    private bool pendingOwnScale;
    /// <summary>Bumped by every change of the selection: a feature picked asynchronously is only applied when the selection
    /// is still the one the pick started on (<see cref="ClickIfCurrent"/>).</summary>
    public int Version { get; private set; }

    /// <summary><see cref="Click"/> when the selection has not changed since <paramref name="version"/> (Delete, Esc, a reset
    /// or another click meanwhile make the late result stale); null when stale.</summary>
    public MeasureClick? ClickIfCurrent(int version, MeasureItem item) => version == Version ? Click(item) : null;

    public MeasureClick Click(MeasureItem item)
    {
        Version++;
        if (First is not { } first)
        {
            First = item; ShowResetFirstTip = false;
            return MeasureClick.SelectedFirst;
        }
        if (first.SameAs(item))
        {
            var promote = Second is not null;
            ResetFirst();
            return promote ? MeasureClick.PromotedSecond : MeasureClick.DeselectedFirst;
        }
        if (item.IsCenter)
        {
            if (SameSource(item.Source, item.Volume, first.Feature, first.Volume)) { First = item; return MeasureClick.SwitchedFirst; }
            if (Second is { } s && SameSource(item.Source, item.Volume, s.Feature, s.Volume)) { Second = item; return MeasureClick.SwitchedSecond; }
        }
        else if (HasCenter(item.Feature))
        {
            if (first.IsCenter && SameSource(first.Source, first.Volume, item.Feature, item.Volume)) { First = item; return MeasureClick.SwitchedFirst; }
            if (Second is { IsCenter: true } s && SameSource(s.Source, s.Volume, item.Feature, item.Volume)) { Second = item; return MeasureClick.SwitchedSecond; }
        }
        if (Second is { } second && second.SameAs(item)) { ResetSecond(); return MeasureClick.DeselectedSecond; }
        var replaced = Second is not null;
        Second = item; ShowResetFirstTip = false;
        return replaced ? MeasureClick.ReplacedSecond : MeasureClick.SelectedSecond;
    }

    private static bool SameSource(MeasureFeature a, MeasureVolume va, MeasureFeature b, MeasureVolume vb) => va == vb && SameFeature(a, b);

    /// <summary>With a second selection it becomes the first (and the tip shows).</summary>
    public void ResetFirst()
    {
        Version++;
        if (Second is { } second) { First = second; Second = null; ShowResetFirstTip = true; }
        else { First = null; ShowResetFirstTip = false; }
    }

    public void ResetSecond() { Version++; Second = null; ShowResetFirstTip = false; }

    public void Clear() { Version++; Second = null; First = null; ShowResetFirstTip = false; }

    public bool Escape()
    {
        if (First is null) return false;
        if (Second is not null) ResetSecond(); else ResetFirst();
        return true;
    }

    /// <summary>The tool is about to change the scene itself (edit to scale): scene changes keep the selection until
    /// <see cref="EndOwnScale"/>. The scale arrives as a sequence (local apply, synchronisation, engine scene) which the caller ends
    /// at the last.</summary>
    public void NoteOwnScale() => pendingOwnScale = true;
    /// <summary>The tool's own scale is through (or went back): the next scene change clears again.</summary>
    public void EndOwnScale() => pendingOwnScale = false;
    public bool OwnScalePending => pendingOwnScale;

    public bool SceneChanged()
    {
        Version++;
        if (pendingOwnScale) return true;
        Clear();
        return false;
    }

    public void Replace(MeasureItem? first, MeasureItem? second)
    {
        Version++;
        First = first; Second = first is null ? null : second;
    }

    public bool CanEditToScale => First is { } a && (Second is not { } b ? a.Feature.Type == MeasureFeatureType.Circle : a.Volume == b.Volume);

    public MeasurementResult? DimensionResult()
    {
        if (Second is not null) return Result();
        if (First is { Feature.Type: MeasureFeatureType.Circle } circle)
            return MeasureCompute.GetMeasurement(circle.Feature, MeasureFeature.Point(circle.Feature.GetCircle().Center));
        return null;
    }

    public MeasureItem? SphereItem(int which)
    {
        var selected = which == 1 ? First : Second;
        if (selected is null || SpherePosition(selected) is null) return null;
        if (selected.IsCenter) return new(true, selected.Source, MeasureFeature.Point(FeatureOffset(selected.Source)), selected.Volume);
        if (HasCenter(selected.Feature)) return new(true, selected.Feature, MeasureFeature.Point(FeatureOffset(selected.Feature)), selected.Volume);
        return selected;
    }

    public static Vec3d? SpherePosition(MeasureItem item) =>
        item.Feature.Type == MeasureFeatureType.Point ? item.Feature.GetPoint() : HasCenter(item.Feature) ? FeatureOffset(item.Feature) : null;

    /// <summary>Circles and polygon edges carry a centre.</summary>
    public static bool HasCenter(MeasureFeature f) => f.Type == MeasureFeatureType.Circle || f.Type == MeasureFeatureType.Edge && f.Pt3.HasValue;

    public static Vec3d FeatureOffset(MeasureFeature f) => f.Type switch
    {
        MeasureFeatureType.Circle => f.GetCircle().Center,
        MeasureFeatureType.Edge => f.Pt3 ?? throw new InvalidOperationException("The edge has no centre."),
        MeasureFeatureType.Point => f.GetPoint(),
        _ => throw new InvalidOperationException("The feature has no centre."),
    };

    /// <summary>Eigen isApprox on the points, edges either way round.</summary>
    public static bool SameFeature(MeasureFeature a, MeasureFeature b)
    {
        if (a.Type != b.Type) return false;
        return a.Type switch
        {
            MeasureFeatureType.Point => a.Pt1.IsApproxEigen(b.Pt1),
            MeasureFeatureType.Edge => a.Pt1.IsApproxEigen(b.Pt1) && a.Pt2.IsApproxEigen(b.Pt2) || a.Pt1.IsApproxEigen(b.Pt2) && a.Pt2.IsApproxEigen(b.Pt1),
            MeasureFeatureType.Plane or MeasureFeatureType.Circle => a.Pt1.IsApproxEigen(b.Pt1) && a.Pt2.IsApproxEigen(b.Pt2) && Math.Abs(a.Value - b.Value) < MeasureCompute.Epsilon,
            _ => false,
        };
    }

    public MeasurementResult? Result() => First is { } a && Second is { } b
        ? MeasureCompute.GetMeasurement(a.Feature, b.Feature, dealCircleResult: true, segmentClosestPoints: true) : null;

    public static IReadOnlyList<MeasureRow> Rows(MeasurementResult m)
    {
        var rows = new List<MeasureRow>();
        if (m.Angle is { } angle) rows.Add(new("Angle", Format(angle.Angle * 180 / Math.PI), "°"));
        var showStrict = m.DistanceStrict is { } strict && (m.DistanceInfinite is not { } inf || Math.Abs(strict.Dist - inf.Dist) > MeasureCompute.Epsilon);
        if (m.DistanceInfinite is { } infinite) rows.Add(new(showStrict ? "Perpendicular distance" : "Distance", Format(infinite.Dist), " mm"));
        if (showStrict) rows.Add(new("Direct distance", Format(m.DistanceStrict!.Value.Dist), " mm"));
        if (m.DistanceXyz is { } xyz && xyz.Norm() > MeasureCompute.Epsilon)
            rows.Add(new("Distance XYZ", "X: " + Format(xyz.X) + ", Y: " + Format(xyz.Y) + ", Z: " + Format(xyz.Z), " mm"));
        return rows;
    }

    /// <summary>Three decimals ("%.3f").</summary>
    public static string Format(double value) => value.ToString("0.000", CultureInfo.InvariantCulture);

    public static string Describe(MeasureItem? item, Func<string, string> text)
    {
        if (item is null) return text("None");
        var name = item.IsWholeFeature && !item.Updated ? item.Feature.Type switch
            {
                MeasureFeatureType.Point => "Vertex", MeasureFeatureType.Edge => "Edge", MeasureFeatureType.Circle => "Circle", MeasureFeatureType.Plane => "Plane", _ => "No feature",
            }
            : item.IsCenter ? item.Source.Type == MeasureFeatureType.Edge ? "Center of edge" : "Center of circle"
            : item.Source.Type switch
            {
                MeasureFeatureType.Edge => "Point on edge", MeasureFeatureType.Circle => "Point on circle", MeasureFeatureType.Plane => "Point on plane", _ => "Vertex",
            };
        var result = text(name);
        if (item.Feature.Type == MeasureFeatureType.Circle)
        {
            var (center, radius, normal) = item.Feature.GetCircle();
            radius = (center + radius * MeasureCompute.GetOrthogonal(normal, true) - center).Norm();
            result += " (" + text("Diameter") + ": " + Format(2 * radius) + " mm)";
        }
        else if (item.Feature.Type == MeasureFeatureType.Edge)
        {
            var (start, end) = item.Feature.GetEdge();
            result += " (" + text("Length") + ": " + Format((end - start).Norm()) + " mm)";
        }
        return result;
    }
}

/// <summary>A selected feature moved by a similarity (the tool's own uniform scale and the bed drop after it): points by
/// <c>point</c>, directions by <c>direction</c> (renormalised), lengths times <c>scale</c>.</summary>
public static class MeasureTransform
{
    public static MeasureFeature Apply(MeasureFeature f, Func<Vec3d, Vec3d> point, Func<Vec3d, Vec3d> direction, double scale) => f.Type switch
    {
        MeasureFeatureType.Point => MeasureFeature.Point(point(f.Pt1)),
        MeasureFeatureType.Edge => MeasureFeature.Edge(point(f.Pt1), point(f.Pt2), f.Pt3 is { } c ? point(c) : null),
        MeasureFeatureType.Circle => MeasureFeature.Circle(point(f.Pt1), f.Value * scale, direction(f.Pt2).Normalized()),
        MeasureFeatureType.Plane => f with { Pt1 = direction(f.Pt1).Normalized(), Pt2 = point(f.Pt2),
            PlaneFeatures = f.PlaneFeatures?.Select(x => Apply(x, point, direction, scale)).ToArray() },
        _ => f,
    };

    public static MeasureItem Apply(MeasureItem item, Func<Vec3d, Vec3d> point, Func<Vec3d, Vec3d> direction, double scale) =>
        new(item.IsCenter, Apply(item.Source, point, direction, scale), Apply(item.Feature, point, direction, scale), item.Volume, item.Updated);
}
