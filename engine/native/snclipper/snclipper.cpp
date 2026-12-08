// snclipper：Clipper2 C++ PolyClipping 884ba82（版本串 2.0.1；DEP-017，D-GEO-009）的 C 接口垫片（ADR-047 决定第 2 条）。
// 只调 Clipper2 公开 API，参数与托管路径（Geo/Region/Clipper/LibraryBackend、ClipperAdapter）一一对应；无全局状态，每次调用自建库对象，线程安全。
//
// 输入路径缓冲（int64 平铺）：[路径数 C, 第 1 条点数 N1, x, y, …, 第 2 条点数 N2, x, y, …]。
// 孔洞树输出缓冲：[总长 A, 节点数 K, 然后按前序每节点：深度 d（顶层为 0）, 点数 N, x, y, …]。
// 开放路径与平面闭合路径输出缓冲：[总长 A, 路径数 C, 每条：点数 N, x, y, …]。
// 输出由垫片以 new[] 分配，调用方读完调 sn_free。返回值：0 成功；1 库执行返回失败；2 C++ 异常（含内存不足）。
// 枚举取值同 Clipper2 C++：ClipType {NoClip, Intersection, Union, Difference, Xor}；FillRule {EvenOdd, NonZero, Positive, Negative}；
// JoinType {Square, Bevel, Round, Miter}；EndType {Polygon, Joined, Butt, Square, Round}。

#include <cstdint>
#include <vector>
#include "clipper2/clipper.h"

using namespace Clipper2Lib;

// Windows（win-x64，MSVC）：导出由 snclipper.def 在链接 dll 时给出，同一批目标文件也打进 NativeAOT 静态链接用的 snclipper.lib，
// 不用 __declspec(dllexport)（否则静态链接后可执行文件也会带这些导出）。其他平台用可见性属性。
#if defined(_WIN32)
#define SN_EXPORT
#else
#define SN_EXPORT __attribute__((visibility("default")))
#endif

namespace
{
    Paths64 ReadPaths(const int64_t* b)
    {
        Paths64 paths;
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
            Path64 p;
            p.reserve(static_cast<size_t>(n));
            for (int64_t j = 0; j < n; ++j)
            {
                p.emplace_back(b[k], b[k + 1]);
                k += 2;
            }

            paths.push_back(std::move(p));
        }

        return paths;
    }

    void WriteNode(const PolyPath64& node, int64_t depth, std::vector<int64_t>& out, int64_t& count)
    {
        for (const auto& child : node)
        {
            const Path64& poly = child->Polygon();
            out.push_back(depth);
            out.push_back(static_cast<int64_t>(poly.size()));
            for (const Point64& q : poly)
            {
                out.push_back(q.x);
                out.push_back(q.y);
            }

            ++count;
            WriteNode(*child, depth + 1, out, count);
        }
    }

    int64_t* Pack(std::vector<int64_t>& v, int64_t second)
    {
        v[0] = static_cast<int64_t>(v.size());
        v[1] = second;
        int64_t* r = new int64_t[v.size()];
        std::copy(v.begin(), v.end(), r);
        return r;
    }

    int64_t* PackTree(const PolyTree64& tree)
    {
        std::vector<int64_t> v{0, 0};
        int64_t count = 0;
        WriteNode(tree, 0, v, count);
        return Pack(v, count);
    }

    int64_t* PackPaths(const Paths64& paths)
    {
        std::vector<int64_t> v{0, 0};
        for (const Path64& p : paths)
        {
            v.push_back(static_cast<int64_t>(p.size()));
            for (const Point64& q : p)
            {
                v.push_back(q.x);
                v.push_back(q.y);
            }
        }

        return Pack(v, static_cast<int64_t>(paths.size()));
    }
}

extern "C"
{
    // 布尔到孔洞树（Clipper64，PreserveCollinear = false，ReverseSolution = false）。clip 可为空指针。
    SN_EXPORT int sn_boolean_tree(int clip_type, int fill_rule, const int64_t* subject, const int64_t* clip, int64_t** out)
    {
        *out = nullptr;
        try
        {
            Clipper64 c;
            c.PreserveCollinear(false);
            c.ReverseSolution(false);
            c.AddSubject(ReadPaths(subject));
            if (clip != nullptr)
            {
                c.AddClip(ReadPaths(clip));
            }

            PolyTree64 tree;
            if (!c.Execute(static_cast<ClipType>(clip_type), static_cast<FillRule>(fill_rule), tree))
            {
                return 1;
            }

            *out = PackTree(tree);
            return 0;
        }
        catch (...)
        {
            return 2;
        }
    }

    // 布尔到平面闭合路径（D-GEO-009 3.2，精确管线 ClipperAdapter.Boolean 用）：Clipper64，PreserveCollinear 由参数给，ReverseSolution = false；
    // clip 可为空指针（单组并集）。输出次序与方向照库（同托管 Execute(…, Paths64)）。
    SN_EXPORT int sn_boolean_paths(int clip_type, int fill_rule, int preserve_collinear, const int64_t* subject, const int64_t* clip, int64_t** out)
    {
        *out = nullptr;
        try
        {
            Clipper64 c;
            c.PreserveCollinear(preserve_collinear != 0);
            c.ReverseSolution(false);
            c.AddSubject(ReadPaths(subject));
            if (clip != nullptr)
            {
                c.AddClip(ReadPaths(clip));
            }

            Paths64 closed;
            if (!c.Execute(static_cast<ClipType>(clip_type), static_cast<FillRule>(fill_rule), closed))
            {
                return 1;
            }

            *out = PackPaths(closed);
            return 0;
        }
        catch (...)
        {
            return 2;
        }
    }

    // 偏置到孔洞树（ClipperOffset，PreserveCollinear = false，ReverseSolution = false；各组合并）。闭合与开放折线共用，由 end_type 区分。
    SN_EXPORT int sn_offset_tree(int join_type, int end_type, double delta, double miter_limit, double arc_tolerance, const int64_t* subject, int64_t** out)
    {
        *out = nullptr;
        try
        {
            ClipperOffset o(miter_limit, arc_tolerance, false, false);
            o.AddPaths(ReadPaths(subject), static_cast<JoinType>(join_type), static_cast<EndType>(end_type));
            PolyTree64 tree;
            o.Execute(delta, tree);
            if (o.ErrorCode() != 0)
            {
                return 1;
            }

            *out = PackTree(tree);
            return 0;
        }
        catch (...)
        {
            return 2;
        }
    }

    // 开放主体裁剪（主体按开放路径、裁剪体按闭合路径），输出开放结果。
    SN_EXPORT int sn_clip_open(int clip_type, int fill_rule, const int64_t* open_subject, const int64_t* clip, int64_t** out_open)
    {
        *out_open = nullptr;
        try
        {
            Clipper64 c;
            c.PreserveCollinear(false);
            c.ReverseSolution(false);
            c.AddOpenSubject(ReadPaths(open_subject));
            c.AddClip(ReadPaths(clip));
            Paths64 closed, open;
            if (!c.Execute(static_cast<ClipType>(clip_type), static_cast<FillRule>(fill_rule), closed, open))
            {
                return 1;
            }

            *out_open = PackPaths(open);
            return 0;
        }
        catch (...)
        {
            return 2;
        }
    }

    SN_EXPORT void sn_free(int64_t* buffer)
    {
        delete[] buffer;
    }

    // 版本自检：返回编译进来的 Clipper2 版本（D-GEO-009 5.3）。PolyClipping 884ba82 的 CLIPPER2_VERSION 与 tag 2.0.1 同为 "2.0.1"、分不出，
    // 故垫片另加提交标记 "+pc884ba82"，NativeClipper 只接受这一串；换上游版本时这里、third_party 目录与三处 ABI 印记一起改（D-GEO-009 第 8 节）。
    static_assert(CLIPPER2_VERSION[0] == '2' && CLIPPER2_VERSION[1] == '.' && CLIPPER2_VERSION[2] == '0' && CLIPPER2_VERSION[3] == '.'
        && CLIPPER2_VERSION[4] == '1' && CLIPPER2_VERSION[5] == '\0', "vendored Clipper2 is not the 2.0.1-line PolyClipping 884ba82");
    SN_EXPORT const char* sn_version()
    {
        return "2.0.1+pc884ba82";
    }
}
