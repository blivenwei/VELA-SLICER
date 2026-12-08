namespace SlicerNet.Core.Geo.Arcs;

/// <summary>折线上一段的拟合结果〔Lix 3bd21e04：ArcFitter.hpp <c>PathFittingData</c>〕：点下标闭区间 [Start, End]，类型为直线或圆弧；圆弧时 <see cref="ArcData"/>
/// 有效。值类型，存于 List 时按“取出—修改—写回”使用。下标原版为 size_t，此处用 int；原版空折线时的 <c>size() - 1</c> 回绕在这里为 −1。</summary>
internal struct PathFittingData
{
    public int StartPointIndex;

    public int EndPointIndex;

    public EMovePathType PathType;

    public ArcSegment ArcData;

    public PathFittingData(int startPointIndex, int endPointIndex, EMovePathType pathType, ArcSegment arcData)
    {
        StartPointIndex = startPointIndex;
        EndPointIndex = endPointIndex;
        PathType = pathType;
        ArcData = arcData;
    }

    public readonly bool IsLinearMove => PathType == EMovePathType.LinearMove;

    public readonly bool IsArcMove => PathType == EMovePathType.ArcMoveCcw || PathType == EMovePathType.ArcMoveCw;

    /// <summary>反转圆弧并按新方向改类型；非圆弧或弧无效时返回 false。</summary>
    public bool ReverseArcPath()
    {
        if (!IsArcMove || !ArcData.Reverse())
        {
            return false;
        }

        PathType = (ArcData.Direction == ArcDirection.Ccw) ? EMovePathType.ArcMoveCcw : EMovePathType.ArcMoveCw;
        return true;
    }

    public static PathFittingData Linear(int start, int end) => new(start, end, EMovePathType.LinearMove, default);
}
