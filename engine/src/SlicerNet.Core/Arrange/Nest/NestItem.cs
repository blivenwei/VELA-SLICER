using System;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Arrange.Nest;

/// <summary>
/// 待排的件（libnest2d <c>_Item&lt;ExPolygon&gt;</c>）。保存原形状与平移 / 旋转 / 膨胀，惰性缓存变换结果。
/// 原版以 reference_wrapper 共享同一个件；本类为引用类型，语义相同；原版"按值复制"处一律调用 <see cref="Clone"/>。
/// </summary>
internal sealed class NItem
{
    private readonly NShape _sh;
    private Point2 _translation;
    private double _rotation;
    private long _inflation;
    private bool _hasRotation;
    private bool _hasTranslation;
    private bool _hasInflation;

    private NShape? _trCache;
    private bool _trCacheValid;
    private double _areaCache;
    private bool _areaCacheValid;
    private NShape? _inflateCache;
    private bool _inflateCacheValid;
    private Point2 _rmt;
    private Point2 _lmb;
    private bool _rmtValid;
    private bool _lmbValid;
    private NBox _bb;
    private bool _bbValid;
    private NShape? _spacingCache;

    private int _binId = -1;
    private int _priority;
    private bool _fixed;

    internal int ItemIdValue;
    internal int[] ExtrudeIds = [];

    internal int[] ExtruderSet = [];
    internal string[] MaterialSet = [];
    internal int FilamentTempType = -1;
    internal double Height;
    internal double PrintTemp;
    internal double BedTemp;
    internal double VitrifyTemp;
    internal string Name = string.Empty;
    internal bool IsVirtObject;
    internal bool IsWipeTower;
    internal bool IsExtrusionCaliObject;

    /// <summary>已在清掉校准件的空盘上再试过一次。</summary>
    internal bool HasTriedWithoutCali;

    /// <summary>依次试的（角度增量，外扩）。外扩可以小于件本来的外扩：离盘边近的件减小外扩才放得进盘。</summary>
    internal (double Angle, long Inflation)[] AllowedRotations = [(0.0, 0)];

    /// <summary>本移植附加：输入 ArrangePolygon 的下标（原版按 items[i] ↔ arrangables[i] 对位，见类型注释的已知差异）。</summary>
    internal int SourceIndex = -1;

    internal NItem(NShape sh) => _sh = sh;

    internal NItem Clone() => (NItem)MemberwiseClone();

    internal bool IsFixed => _fixed;

    internal void MarkAsFixedInBin(int binid)
    {
        _fixed = binid >= 0;
        _binId = binid;
    }

    internal int BinId
    {
        get => _binId;
        set => _binId = value;
    }

    internal int Priority
    {
        get => _priority;
        set => _priority = value;
    }

    internal NShape RawShape => _sh;

    /// <summary>形状面积（膨胀后），缓存。</summary>
    internal double Area()
    {
        if (!_areaCacheValid)
        {
            _areaCache = NestGeo.ShapeArea(InflatedShape());
            _areaCacheValid = true;
        }

        return _areaCache;
    }

    internal void Translate(Point2 d) => SetTranslation(NestGeo.Add(_translation, d));

    internal void Rotate(double rads) => SetRotation(_rotation + rads);

    internal void SetInflation(long distance)
    {
        _inflation = distance;
        _hasInflation = true;
        InvalidateCache();
    }

    internal long Inflation => _inflation;

    internal void Inflate(long distance) => SetInflation(unchecked(_inflation + distance));

    /// <summary>外扩减到了 0：件自己贴着盘边放，与别的件的间距仍按 <see cref="ExpectedInflation"/> 算（<see cref="SpacingShape"/>）。</summary>
    internal bool UseRawShape { get; private set; }

    /// <summary>件本来的外扩（<see cref="UseRawShape"/> 时有效）。</summary>
    internal long ExpectedInflation { get; private set; }

    internal void SetRawShape(bool use, long expectedInflation)
    {
        UseRawShape = use;
        ExpectedInflation = expectedInflation;
        _spacingCache = null;
    }

    /// <summary>与别的件算间距用的形状：平常即 <see cref="TransformedShape"/>，<see cref="UseRawShape"/> 时按本来的外扩。</summary>
    internal NShape SpacingShape()
    {
        if (!UseRawShape)
        {
            return TransformedShape();
        }

        return _spacingCache ??= NestGeo.Translate(NestGeo.Rotate(NestGeo.Offset(_sh, ExpectedInflation), _rotation), _translation);
    }

    internal double Rotation => _rotation;

    internal Point2 Translation => _translation;

    internal void SetRotation(double rot)
    {
        if (_rotation != rot)
        {
            _rotation = rot;
            _hasRotation = true;
            _trCacheValid = false;
            _rmtValid = false;
            _lmbValid = false;
            _bbValid = false;
            _spacingCache = null;
        }
    }

    internal void SetTranslation(Point2 tr)
    {
        if (_translation != tr)
        {
            _translation = tr;
            _hasTranslation = true;
            _trCacheValid = false;
            _spacingCache = null;
        }
    }

    /// <summary>膨胀 → 旋转 → 平移后的形状（缓存）。</summary>
    internal NShape TransformedShape()
    {
        if (_trCacheValid)
        {
            return _trCache!;
        }

        NShape cpy = InflatedShape();
        if (_hasRotation)
        {
            cpy = NestGeo.Rotate(cpy, _rotation);
        }

        if (_hasTranslation)
        {
            cpy = NestGeo.Translate(cpy, _translation);
        }

        _trCache = cpy;
        _trCacheValid = true;
        _rmtValid = false;
        _lmbValid = false;
        return cpy;
    }

    internal NBox BoundingBox()
    {
        if (!_bbValid)
        {
            NShape s = _hasRotation ? NestGeo.Rotate(InflatedShape(), _rotation) : InflatedShape();
            _bb = NestGeo.Envelope(s.Contour);
            _bbValid = true;
        }

        return NBox.Of(NestGeo.Add(_bb.Min, _translation), NestGeo.Add(_bb.Max, _translation));
    }

    internal Point2 ReferenceVertex() => RightmostTopVertex();

    /// <summary>最上（同高取最右）的顶点：max_element 按 (y, x)，并列取第一个。</summary>
    internal Point2 RightmostTopVertex()
    {
        if (!_rmtValid || !_trCacheValid)
        {
            NShape tsh = TransformedShape();
            _rmt = MaxVsort(tsh.Contour);
            _rmtValid = true;
        }

        return _rmt;
    }

    /// <summary>最下（同高取最左）的顶点：min_element 按 (y, x)，并列取第一个。</summary>
    internal Point2 LeftmostBottomVertex()
    {
        if (!_lmbValid || !_trCacheValid)
        {
            NShape tsh = TransformedShape();
            _lmb = MinVsort(tsh.Contour);
            _lmbValid = true;
        }

        return _lmb;
    }

    internal void WarmCaches()
    {
        TransformedShape();
        SpacingShape();
        RightmostTopVertex();
        LeftmostBottomVertex();
        Area();
        BoundingBox();
    }

    internal static bool Vsort(Point2 v1, Point2 v2) => v1.Y == v2.Y ? v1.X < v2.X : v1.Y < v2.Y;

    internal static Point2 MaxVsort(ReadOnlySpan<Point2> pts)
    {
        if (pts.Length == 0)
        {
            return default;
        }

        Point2 best = pts[0];
        for (int i = 1; i < pts.Length; i++)
        {
            if (Vsort(best, pts[i]))
            {
                best = pts[i];
            }
        }

        return best;
    }

    internal static Point2 MinVsort(ReadOnlySpan<Point2> pts)
    {
        if (pts.Length == 0)
        {
            return default;
        }

        Point2 best = pts[0];
        for (int i = 1; i < pts.Length; i++)
        {
            if (Vsort(pts[i], best))
            {
                best = pts[i];
            }
        }

        return best;
    }

    private NShape InflatedShape()
    {
        if (_hasInflation)
        {
            if (_inflateCacheValid)
            {
                return _inflateCache!;
            }

            _inflateCache = NestGeo.Offset(_sh, _inflation);
            _inflateCacheValid = true;
            return _inflateCache;
        }

        return _sh;
    }

    private void InvalidateCache()
    {
        _trCacheValid = false;
        _lmbValid = false;
        _rmtValid = false;
        _areaCacheValid = false;
        _inflateCacheValid = false;
        _bbValid = false;
    }
}
