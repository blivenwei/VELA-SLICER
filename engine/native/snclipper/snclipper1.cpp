// snclipper1：Clipper 6.4.2 C++（DEP-018，构建时套自写补丁 clipper1.patch）的 C 接口垫片（ADR-049 第 3 步；D-GEO-007 第 4 节）。
// 只做库对象的两种运算（偏置、布尔执行），包装层的组合（外扩、内缩外框、安全外扩、简化、带孔多边形偏置）仍在托管侧 Clipper1Ops，两后端共用。
// 无全局状态，每次调用自建库对象，线程安全。
//
// 输入路径缓冲（int64 平铺）：[路径数 C, 第 1 条点数 N1, x, y, …, 第 2 条点数 N2, x, y, …]（同 snclipper.cpp）。
// 路径表输出缓冲：[总长 A, 路径数 C, 每条：点数 N, x, y, …]。
// 孔洞树输出缓冲：[总长 A, 节点数 K, 然后按前序每节点：深度 d（顶层为 0）, 点数 N, x, y, …]。
// 输出以 new[] 分配，调用方读完调 sn_free。返回值：0 成功；2 C++ 异常（库的坐标越界、扫描内部错误、内存不足等）。
// 枚举取值同 Clipper 6.4.2：ClipType {ctIntersection, ctUnion, ctDifference, ctXor}；PolyFillType {pftEvenOdd, pftNonZero, pftPositive, pftNegative}；
// JoinType {jtSquare, jtRound, jtMiter}；EndType {etClosedPolygon, etClosedLine, etOpenButt, etOpenSquare, etOpenRound}。

#include <algorithm>
#include <cstdint>
#include <vector>
#include "clipper.hpp"

#if defined(_WIN32)
#define SN_EXPORT
#else
#define SN_EXPORT __attribute__((visibility("default")))
#endif

namespace
{
    using ClipperLib::IntPoint;
    using ClipperLib::Path;
    using ClipperLib::Paths;

    Paths ReadPaths(const int64_t* b)
    {
        Paths paths;
        if (b == nullptr)
        {
            return paths;
        }

        const int64_t count = b[0];
        paths.reserve(static_cast<size_t>(count));
        size_t k = 1;
        for (int64_t i = 0; i < count; ++i)
        {
            const int64_t n = b[k++];
            Path p;
            p.reserve(static_cast<size_t>(n));
            for (int64_t j = 0; j < n; ++j)
            {
                p.push_back(IntPoint(b[k], b[k + 1]));
                k += 2;
            }

            paths.push_back(std::move(p));
        }

        return paths;
    }

    int64_t* Pack(std::vector<int64_t>& v, int64_t second)
    {
        v[0] = static_cast<int64_t>(v.size());
        v[1] = second;
        int64_t* r = new int64_t[v.size()];
        std::copy(v.begin(), v.end(), r);
        return r;
    }

    void Append(const Path& p, std::vector<int64_t>& v)
    {
        v.push_back(static_cast<int64_t>(p.size()));
        for (const IntPoint& q : p)
        {
            v.push_back(q.X);
            v.push_back(q.Y);
        }
    }

    int64_t* PackPaths(const Paths& paths)
    {
        std::vector<int64_t> v{0, 0};
        for (const Path& p : paths)
        {
            Append(p, v);
        }

        return Pack(v, static_cast<int64_t>(paths.size()));
    }

    void WriteNode(const ClipperLib::PolyNode& node, int64_t depth, std::vector<int64_t>& v, int64_t& count)
    {
        for (const ClipperLib::PolyNode* child : node.Childs)
        {
            v.push_back(depth);
            Append(child->Contour, v);
            ++count;
            WriteNode(*child, depth + 1, v, count);
        }
    }

    int64_t* PackTree(const ClipperLib::PolyTree& tree)
    {
        std::vector<int64_t> v{0, 0};
        int64_t count = 0;
        WriteNode(tree, 0, v, count);
        return Pack(v, count);
    }
}

extern "C"
{
    // 逐条偏置：每条路径各建一个偏置对象（原版 raw_offset 的单条做法），结果按输入次序拼接，不求并。
    // orient_by_path = 1 且为闭合多边形时按本条方向处理：逆时针用 delta；顺时针用 −delta，结果各环再反向（与托管 Clipper1Ops.RawOffset 相同）。
    // orient_by_path = 0 时一律用 delta（单环自定方向，托管 OffsetOne）。圆角时 limit 作弧容差，否则作斜接限；shortest_edge 即补丁 B-1 的阈值。
    SN_EXPORT int sn1_offset(int join_type, int end_type, int orient_by_path, double delta, double limit, double shortest_edge, const int64_t* subject, int64_t** out)
    {
        *out = nullptr;
        try
        {
            const ClipperLib::JoinType jt = static_cast<ClipperLib::JoinType>(join_type);
            const ClipperLib::EndType et = static_cast<ClipperLib::EndType>(end_type);
            Paths input = ReadPaths(subject);
            Paths result;
            Paths piece;
            for (const Path& path : input)
            {
                ClipperLib::ClipperOffset co;
                co.ShortestEdgeLength = shortest_edge;
                if (jt == ClipperLib::jtRound)
                {
                    co.ArcTolerance = limit;
                }
                else
                {
                    co.MiterLimit = limit;
                }

                co.AddPath(path, jt, et);
                const bool ccw = orient_by_path == 0 || et != ClipperLib::etClosedPolygon || ClipperLib::Orientation(path);
                piece.clear();
                co.Execute(piece, ccw ? delta : -delta);
                for (Path& p : piece)
                {
                    if (!ccw)
                    {
                        std::reverse(p.begin(), p.end());
                    }

                    result.push_back(std::move(p));
                }
            }

            *out = PackPaths(result);
            return 0;
        }
        catch (...)
        {
            return 2;
        }
    }

    // 布尔执行：主体（闭合）与可选裁剪体（闭合）交库执行一次。flags 第 0 位 StrictlySimple、第 1 位 ReverseSolution。
    // want_tree = 1 时输出孔洞树，否则输出路径表。
    SN_EXPORT int sn1_execute(int clip_type, int subject_fill, int clip_fill, int flags, const int64_t* subject, const int64_t* clip, int want_tree, int64_t** out)
    {
        *out = nullptr;
        try
        {
            ClipperLib::Clipper c;
            c.StrictlySimple((flags & 1) != 0);
            c.ReverseSolution((flags & 2) != 0);
            c.AddPaths(ReadPaths(subject), ClipperLib::ptSubject, true);
            if (clip != nullptr)
            {
                c.AddPaths(ReadPaths(clip), ClipperLib::ptClip, true);
            }

            const ClipperLib::ClipType ct = static_cast<ClipperLib::ClipType>(clip_type);
            const ClipperLib::PolyFillType fs = static_cast<ClipperLib::PolyFillType>(subject_fill);
            const ClipperLib::PolyFillType fc = static_cast<ClipperLib::PolyFillType>(clip_fill);
            if (want_tree != 0)
            {
                ClipperLib::PolyTree tree;
                c.Execute(ct, tree, fs, fc);
                *out = PackTree(tree);
            }
            else
            {
                Paths solution;
                c.Execute(ct, solution, fs, fc);
                *out = PackPaths(solution);
            }

            return 0;
        }
        catch (...)
        {
            return 2;
        }
    }

    // 版本自检：Clipper1 部分的版本串。
    SN_EXPORT const char* sn1_version()
    {
        return "6.4.2+sn1";
    }
}
