// snvoronoi：Boost.Polygon 1.92.0 线段 Voronoi（DEP-015）的 C 接口垫片。原版中轴线、Arachne、涂色图都经 Slic3r::Geometry::VoronoiDiagram
// 调 boost::polygon::construct_voronoi〔Lix Geometry/MedialAxis.cpp 460；Arachne/SkeletalTrapezoidation.cpp 378；MultiMaterialSegmentation.cpp 1880；
// Geometry/Voronoi.cpp 28–29〕，边、顶点、单元的次序与走向随之而定；这里原样导出，托管侧按下标重建图。
//
// 两个入口：
//   sn_voronoi           —— 只构造（ADR-054 第 1 条，不检出不修复）；
//   sn_voronoi_repaired  —— 构造后照原版 VoronoiDiagram::construct_voronoi(…, try_to_repair_if_needed = true) 检出已知问题，
//                           有问题时把输入旋转 π/6、π/5、π/7、π/11 重算、把顶点转回（线段端点处的顶点按单元范围对回输入端点）
//                           〔Lix 3bd21e04 Geometry/Voronoi.cpp 23–73、161–362；VoronoiUtils.cpp 230–275、338–347；VoronoiUtilsCgal.cpp 35–332〕。
//                           CGAL 的两个抛物线切向谓词（Filtered_predicate：区间滤波 + MP_Float 精确回退，结果即精确符号）
//                           这里用"带误差界的 double 滤波 + Shewchuk 展开式精确回退"求同一多项式的精确符号，判定与 CGAL 相同（ADR-054 第 7 条）；
//                           其余 CGAL::orientation 在原版是 Simple_cartesian<double>（不滤波），这里同样用 double 比较。
//
// 输入：线段数 n，坐标 int32 平铺 [x0, y0, x1, y1, …]（坐标须在 int32 内）。
// 输出缓冲（int64，new[] 分配，读完调 sn_free）：
//   [V, E, C, 顶点 V×2（double 按位存）, edgeV0[E], edgeCell[E], edgeNext[E], edgePrev[E], pairFlags[E/2], cellSource[C], cellCategory[C], cellIncident[C]]
//   无穷远顶点 / 无入射边为 −1；pairFlags 位 0 主边、位 1 曲边；cellCategory：1 线段起点、2 线段终点、3 线段（单点 0 不出现）。
// sn_voronoi_repaired 另写 *state、*issue（原版 VoronoiDiagram::State / IssueType 的枚举值：
//   state 0 无需修复、1 修复成功、2 修复失败；issue 0 无问题、1 有限边接非有限顶点、2 缺顶点、3 非平面、4 边穿过输入线段、5 无焦点的抛物线边）。
// 返回值：0 成功；2 C++ 异常。

#include <cmath>
#include <cstdint>
#include <cstring>
#include <stdexcept>
#include <utility>
#include <vector>
#include "boost/polygon/voronoi.hpp"

#if defined(_WIN32)
#define SN_EXPORT
#else
#define SN_EXPORT __attribute__((visibility("default")))
#endif

namespace
{
    struct Pt
    {
        int32_t x;
        int32_t y;
    };

    struct Seg
    {
        Pt a;
        Pt b;
    };
}

namespace boost
{
    namespace polygon
    {
        template <>
        struct geometry_concept<Pt>
        {
            typedef point_concept type;
        };

        template <>
        struct point_traits<Pt>
        {
            typedef int32_t coordinate_type;
            static inline coordinate_type get(const Pt& p, orientation_2d o) { return o == HORIZONTAL ? p.x : p.y; }
        };

        template <>
        struct geometry_concept<Seg>
        {
            typedef segment_concept type;
        };

        template <>
        struct segment_traits<Seg>
        {
            typedef int32_t coordinate_type;
            typedef Pt point_type;
            static inline point_type get(const Seg& s, direction_1d d) { return d.to_int() ? s.b : s.a; }
        };
    }
}

namespace
{
    using VD = boost::polygon::voronoi_diagram<double>;
    using Edge = VD::edge_type;
    using Cell = VD::cell_type;
    using Vertex = VD::vertex_type;

    // 原版 VoronoiDiagram::IssueType / State 的枚举值〔Voronoi.hpp 54–69〕。
    enum Issue
    {
        NO_ISSUE_DETECTED = 0,
        FINITE_EDGE_WITH_NON_FINITE_VERTEX = 1,
        MISSING_VORONOI_VERTEX = 2,
        NON_PLANAR_VORONOI_DIAGRAM = 3,
        VORONOI_EDGE_INTERSECTING_INPUT_SEGMENT = 4,
        PARABOLIC_VORONOI_EDGE_WITHOUT_FOCUS_POINT = 5,
    };

    enum RepairState
    {
        REPAIR_NOT_NEEDED = 0,
        REPAIR_SUCCESSFUL = 1,
        REPAIR_UNSUCCESSFUL = 2,
    };

    // ------------------------------------------------------------------ 精确符号（代替 CGAL Filtered_predicate）
    // 带误差界的 double：|真值 − v| ≤ e。每步把误差界放大 (1 + 8u) 并加极小绝对量，抵消误差界自身计算的舍入与下溢。
    struct FVal
    {
        double v;
        double e;
    };

    constexpr double kU = 1.1102230246251565e-16; // 2^-53
    constexpr double kInflate = 1.0 + (8.0 * kU);
    constexpr double kTiny = 1e-300;

    inline FVal operator+(FVal a, FVal b)
    {
        double v = a.v + b.v;
        return FVal{ v, ((a.e + b.e + (std::fabs(v) * kU)) * kInflate) + kTiny };
    }

    inline FVal operator-(FVal a, FVal b)
    {
        double v = a.v - b.v;
        return FVal{ v, ((a.e + b.e + (std::fabs(v) * kU)) * kInflate) + kTiny };
    }

    inline FVal operator-(FVal a) { return FVal{ -a.v, a.e }; }

    inline FVal operator*(FVal a, FVal b)
    {
        double v = a.v * b.v;
        return FVal{ v, (((std::fabs(a.v) * b.e) + (std::fabs(b.v) * a.e) + (a.e * b.e) + (std::fabs(v) * kU)) * kInflate) + kTiny };
    }

    // 滤波成功返回 ±1 / 0 以外的确定值；不确定返回 2。
    inline int filtered_sign(FVal a)
    {
        if (a.v > a.e)
        {
            return 1;
        }

        if (-a.v > a.e)
        {
            return -1;
        }

        return 2;
    }

    // Shewchuk 展开式（非重叠、按量级递增、去零）。std::fma 给出乘积的精确余项（不受 -ffp-contract=off 影响）。
    struct Expansion
    {
        std::vector<double> c;
    };

    inline void two_sum(double a, double b, double& x, double& y)
    {
        x = a + b;
        double bv = x - a;
        double av = x - bv;
        double br = b - bv;
        double ar = a - av;
        y = ar + br;
    }

    inline void grow(std::vector<double>& e, double b)
    {
        std::vector<double> h;
        h.reserve(e.size() + 1);
        double q = b;
        for (double ei : e)
        {
            double x;
            double y;
            two_sum(q, ei, x, y);
            if (y != 0.0)
            {
                h.push_back(y);
            }

            q = x;
        }

        if (q != 0.0)
        {
            h.push_back(q);
        }

        e.swap(h);
    }

    inline Expansion ex(double x)
    {
        Expansion r;
        if (x != 0.0)
        {
            r.c.push_back(x);
        }

        return r;
    }

    inline Expansion operator+(const Expansion& a, const Expansion& b)
    {
        Expansion r = a;
        for (double bi : b.c)
        {
            grow(r.c, bi);
        }

        return r;
    }

    inline Expansion operator-(const Expansion& a)
    {
        Expansion r = a;
        for (double& x : r.c)
        {
            x = -x;
        }

        return r;
    }

    inline Expansion operator-(const Expansion& a, const Expansion& b) { return a + (-b); }

    inline Expansion operator*(const Expansion& a, const Expansion& b)
    {
        Expansion r;
        for (double ai : a.c)
        {
            for (double bj : b.c)
            {
                double p = ai * bj;
                double err = std::fma(ai, bj, -p);
                grow(r.c, err);
                grow(r.c, p);
            }
        }

        return r;
    }

    inline int exact_sign(const Expansion& a)
    {
        if (a.c.empty())
        {
            return 0;
        }

        return a.c.back() > 0.0 ? 1 : -1;
    }

    // CGAL Vector_2::perpendicular(o)：o == COUNTERCLOCKWISE 得 (−y, x)，否则 (y, −x)。
    template <class T>
    inline void parabolic_tangent(const T& px, const T& py, const T& fx, const T& fy, const T& ux, const T& uy, const T& vx, const T& vy, int orient,
        T& tx, T& ty)
    {
        // 〔VoronoiUtilsCgal.cpp 44–63 calculate_parabolic_tangent_vector〕
        T dx = vx - ux;
        T dy = vy - uy;
        T len = (dx * dx) + (dy * dy);
        T s = (dx * (px - ux)) + (dy * (py - uy));
        T fvx = ((fx - ux) * len) - (dx * s);
        T fvy = ((fy - uy) * len) - (dy * s);
        if (orient == 1)
        {
            tx = -fvy;
            ty = fvx;
        }
        else
        {
            tx = fvy;
            ty = -fvx;
        }
    }

    template <class T>
    inline T tangent_to_segment(const double* in, int orient)
    {
        // in：p, q, f, u, v（各 2 个）。〔VoronoiUtilsCgal.cpp 65–91〕
        T px = T(in[0]), py = T(in[1]), qx = T(in[2]), qy = T(in[3]);
        T tx, ty;
        parabolic_tangent<T>(px, py, T(in[4]), T(in[5]), T(in[6]), T(in[7]), T(in[8]), T(in[9]), orient, tx, ty);
        T lx = qx - px;
        T ly = qy - py;
        return (tx * ly) - (ty * lx);
    }

    template <class T>
    inline T tangent_to_tangent(const double* in, int orient0, int orient1)
    {
        // in：p, f0, u0, v0, f1, u1, v1。〔VoronoiUtilsCgal.cpp 93–126〕
        T px = T(in[0]), py = T(in[1]);
        T t0x, t0y, t1x, t1y;
        parabolic_tangent<T>(px, py, T(in[2]), T(in[3]), T(in[4]), T(in[5]), T(in[6]), T(in[7]), orient0, t0x, t0y);
        parabolic_tangent<T>(px, py, T(in[8]), T(in[9]), T(in[10]), T(in[11]), T(in[12]), T(in[13]), orient1, t1x, t1y);
        return (t0x * t1y) - (t0y * t1x);
    }

    // 让模板里的 T(double) 对 FVal / Expansion 都可用。
    struct FNum : FVal
    {
        FNum() : FVal{ 0.0, 0.0 } {}
        explicit FNum(double x) : FVal{ x, 0.0 } {}
        FNum(FVal f) : FVal(f) {}
    };

    inline FNum operator+(const FNum& a, const FNum& b) { return FNum(static_cast<const FVal&>(a) + static_cast<const FVal&>(b)); }
    inline FNum operator-(const FNum& a, const FNum& b) { return FNum(static_cast<const FVal&>(a) - static_cast<const FVal&>(b)); }
    inline FNum operator-(const FNum& a) { return FNum(-static_cast<const FVal&>(a)); }
    inline FNum operator*(const FNum& a, const FNum& b) { return FNum(static_cast<const FVal&>(a) * static_cast<const FVal&>(b)); }

    struct ENum : Expansion
    {
        ENum() = default;
        explicit ENum(double x) : Expansion(ex(x)) {}
        ENum(Expansion e) : Expansion(std::move(e)) {}
    };

    inline ENum operator+(const ENum& a, const ENum& b) { return ENum(static_cast<const Expansion&>(a) + static_cast<const Expansion&>(b)); }
    inline ENum operator-(const ENum& a, const ENum& b) { return ENum(static_cast<const Expansion&>(a) - static_cast<const Expansion&>(b)); }
    inline ENum operator-(const ENum& a) { return ENum(-static_cast<const Expansion&>(a)); }
    inline ENum operator*(const ENum& a, const ENum& b) { return ENum(static_cast<const Expansion&>(a) * static_cast<const Expansion&>(b)); }

    int sign_tangent_to_segment(const double* in, int orient)
    {
        int s = filtered_sign(tangent_to_segment<FNum>(in, orient));
        return s != 2 ? s : exact_sign(tangent_to_segment<ENum>(in, orient));
    }

    int sign_tangent_to_tangent(const double* in, int orient0, int orient1)
    {
        int s = filtered_sign(tangent_to_tangent<FNum>(in, orient0, orient1));
        return s != 2 ? s : exact_sign(tangent_to_tangent<ENum>(in, orient0, orient1));
    }

    // CGAL::orientation，Simple_cartesian<double>：compare((qx−px)(ry−py), (rx−px)(qy−py))〔CGAL predicates/kernel_ftC2.h orientationC2；sign_of_determinant.h〕。
    inline int orientation_d(double px, double py, double qx, double qy, double rx, double ry)
    {
        double a = (qx - px) * (ry - py);
        double b = (rx - px) * (qy - py);
        return a < b ? -1 : (a > b ? 1 : 0);
    }

    // ------------------------------------------------------------------ 原版 VoronoiDiagram 的检出
    struct Ctx
    {
        const VD& vd;
        const std::vector<Seg>& segs;
    };

    inline bool vertex_finite(const Vertex& v) { return std::isfinite(v.x()) && std::isfinite(v.y()); }

    inline const Seg& source_segment(const Ctx& c, const Cell& cell) { return c.segs.at(cell.source_index()); }

    inline Pt source_point(const Ctx& c, const Cell& cell)
    {
        const Seg& s = c.segs.at(cell.source_index());
        return cell.source_category() == boost::polygon::SOURCE_CATEGORY_SEGMENT_END_POINT ? s.b : s.a;
    }

    // 〔VoronoiUtils.cpp 338–347 to_point：llround〕
    inline void to_point(const Vertex* v, long long& x, long long& y)
    {
        x = std::llround(v->x());
        y = std::llround(v->y());
    }

    // 〔VoronoiUtils.cpp 230–275 compute_segment_cell_range〕
    void segment_cell_range(const Ctx& c, const Cell& cell, const Edge*& edge_begin, const Edge*& edge_end)
    {
        const Seg& s = source_segment(c, cell);
        const long long fx = s.a.x, fy = s.a.y, tx = s.b.x, ty = s.b.y;
        edge_begin = nullptr;
        edge_end = nullptr;
        bool seen_possible_start = false;
        bool after_start = false;
        bool ending_edge_is_set_before_start = false;
        const Edge* edge = cell.incident_edge();
        do
        {
            if (edge->is_infinite())
            {
                continue;
            }

            long long v0x, v0y, v1x, v1y;
            to_point(edge->vertex0(), v0x, v0y);
            to_point(edge->vertex1(), v1x, v1y);
            if (v0x == tx && v0y == ty && !after_start)
            {
                edge_begin = edge;
                seen_possible_start = true;
            }
            else if (seen_possible_start)
            {
                after_start = true;
            }

            if (v1x == fx && v1y == fy && (!edge_end || ending_edge_is_set_before_start))
            {
                ending_edge_is_set_before_start = !after_start;
                edge_end = edge;
            }
        } while (edge = edge->next(), edge != cell.incident_edge());
    }

    inline bool range_valid(const Edge* b, const Edge* e) { return b && e && b != e; }

    // 〔Voronoi.cpp 225–240 detect_known_voronoi_edge_issues〕
    int edge_issues(const VD& vd)
    {
        for (const Edge& edge : vd.edges())
        {
            if (edge.is_finite())
            {
                if (edge.vertex0() == nullptr || edge.vertex1() == nullptr || !vertex_finite(*edge.vertex0()) || !vertex_finite(*edge.vertex1()))
                {
                    return FINITE_EDGE_WITH_NON_FINITE_VERTEX;
                }

                if (edge.is_curved() && !edge.cell()->contains_point() && !edge.twin()->cell()->contains_point())
                {
                    return PARABOLIC_VORONOI_EDGE_WITHOUT_FOCUS_POINT;
                }
            }
        }

        return NO_ISSUE_DETECTED;
    }

    // 〔Voronoi.cpp 179–223 detect_known_voronoi_cell_issues〕
    int cell_issues(const Ctx& c)
    {
        for (const Cell& cell : c.vd.cells())
        {
            if (cell.is_degenerate() || !cell.contains_segment())
            {
                continue;
            }

            const Edge* eb;
            const Edge* ee;
            segment_cell_range(c, cell, eb, ee);
            if (range_valid(eb, ee))
            {
                const Seg& s = source_segment(c, cell);
                const double fx = s.a.x, fy = s.a.y;
                const double vx = double(s.b.x) - fx, vy = double(s.b.y) - fy;
                for (const Edge* edge = eb; edge != ee; edge = edge->next())
                {
                    if (edge->is_infinite())
                    {
                        return MISSING_VORONOI_VERTEX;
                    }

                    const double wx = edge->vertex1()->x() - fx;
                    const double wy = edge->vertex1()->y() - fy;
                    if ((vx * wy) - (vy * wx) < 0)
                    {
                        return VORONOI_EDGE_INTERSECTING_INPUT_SEGMENT;
                    }
                }
            }
            else
            {
                return MISSING_VORONOI_VERTEX;
            }
        }

        return NO_ISSUE_DETECTED;
    }

    struct Parabolic
    {
        Pt focus;
        Pt da;
        Pt db;
        double ax;
        double ay;
        int focus_side;
    };

    // 〔VoronoiUtilsCgal.cpp 193–213 get_parabolic_segment〕
    Parabolic parabolic_segment(const Ctx& c, const Edge& edge)
    {
        const Cell* left = edge.cell();
        const Cell* right = edge.twin()->cell();
        Pt f = source_point(c, *(left->contains_point() ? left : right));
        const Seg& d = source_segment(c, *(left->contains_point() ? right : left));
        if (!(left->contains_point() ? right : left)->contains_segment())
        {
            throw std::runtime_error("Voronoi cell doesn't contain a source segment!");
        }

        int side = -orientation_d(edge.vertex0()->x(), edge.vertex0()->y(), edge.vertex1()->x(), edge.vertex1()->y(), double(f.x), double(f.y));
        return Parabolic{ f, d.a, d.b, edge.vertex0()->x(), edge.vertex0()->y(), side };
    }

    // 〔VoronoiUtilsCgal.cpp 215–259 orientation_of_two_edges〕
    int orientation_of_two_edges(const Ctx& c, const Edge& a, const Edge& b)
    {
        if (a.is_linear() && b.is_linear())
        {
            return orientation_d(a.vertex0()->x(), a.vertex0()->y(), a.vertex1()->x(), a.vertex1()->y(), b.vertex1()->x(), b.vertex1()->y());
        }

        if (a.is_curved() && b.is_curved())
        {
            Parabolic pa = parabolic_segment(c, a);
            Parabolic pb = parabolic_segment(c, b);
            const double in[14] = { pa.ax, pa.ay, double(pa.focus.x), double(pa.focus.y), double(pa.da.x), double(pa.da.y), double(pa.db.x), double(pa.db.y),
                double(pb.focus.x), double(pb.focus.y), double(pb.da.x), double(pb.da.y), double(pb.db.x), double(pb.db.y) };
            return sign_tangent_to_tangent(in, pa.focus_side, pb.focus_side);
        }

        const Edge& linear = a.is_curved() ? b : a;
        const Edge& curved = a.is_curved() ? a : b;
        Parabolic p = parabolic_segment(c, curved);
        const double in[10] = { p.ax, p.ay, linear.vertex1()->x(), linear.vertex1()->y(), double(p.focus.x), double(p.focus.y), double(p.da.x), double(p.da.y),
            double(p.db.x), double(p.db.y) };
        int o = sign_tangent_to_segment(in, p.focus_side);
        if (b.is_curved())
        {
            o = -o;
        }

        return o;
    }

    // 〔VoronoiUtilsCgal.cpp 261–295 check_if_three_edges_are_ccw〕
    bool three_edges_ccw(const Ctx& c, const Edge& first, const Edge& second, const Edge& third)
    {
        int o = orientation_of_two_edges(c, first, second);
        if (o == 0)
        {
            return orientation_of_two_edges(c, first, third) == -1;
        }

        int o1 = orientation_of_two_edges(c, first, third);
        int o2 = orientation_of_two_edges(c, second, third);
        if (o == 1)
        {
            return o1 != 1 || o2 != -1;
        }

        return o1 == -1 || o2 == 1;
    }

    // 〔VoronoiUtilsCgal.cpp 297–330 is_voronoi_diagram_planar_angle〕
    bool planar_angle(const Ctx& c)
    {
        std::vector<const Edge*> edges;
        for (const Vertex& vertex : c.vd.vertices())
        {
            edges.clear();
            const Edge* edge = vertex.incident_edge();
            do
            {
                if (edge->is_finite() && edge->vertex0() != nullptr && edge->vertex1() != nullptr && vertex_finite(*edge->vertex0()) && vertex_finite(*edge->vertex1()))
                {
                    edges.push_back(edge);
                }

                edge = edge->rot_next();
            } while (edge != vertex.incident_edge());

            if (edges.size() > 2)
            {
                const size_t n = edges.size();
                for (size_t i = 0; i < n; ++i)
                {
                    const Edge* prev_edge = edges[i == 0 ? n - 1 : i - 1];
                    const Edge* curr_edge = edges[i];
                    const Edge* next_edge = edges[i + 1 == n ? 0 : i + 1];
                    if (!three_edges_ccw(c, *prev_edge, *curr_edge, *next_edge))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    // 〔Voronoi.cpp 161–177 detect_known_issues〕
    int detect_known_issues(const VD& vd, const std::vector<Seg>& segs)
    {
        Ctx c{ vd, segs };
        if (int e = edge_issues(vd); e != NO_ISSUE_DETECTED)
        {
            return e;
        }

        if (int ci = cell_issues(c); ci != NO_ISSUE_DETECTED)
        {
            return ci;
        }

        if (!planar_angle(c))
        {
            return NON_PLANAR_VORONOI_DIAGRAM;
        }

        return NO_ISSUE_DETECTED;
    }

    // ------------------------------------------------------------------ 输出
    int64_t* write_output(const VD& vd, const std::vector<double>* vx, const std::vector<double>* vy)
    {
        const size_t nv = vd.vertices().size();
        const size_t ne = vd.edges().size();
        const size_t nc = vd.cells().size();
        const size_t total = 3 + 2 * nv + 4 * ne + ne / 2 + 3 * nc;
        int64_t* out = new int64_t[total];
        out[0] = static_cast<int64_t>(nv);
        out[1] = static_cast<int64_t>(ne);
        out[2] = static_cast<int64_t>(nc);
        size_t k = 3;
        const auto* v0 = nv ? &vd.vertices()[0] : nullptr;
        const auto* e0 = ne ? &vd.edges()[0] : nullptr;
        const auto* c0 = nc ? &vd.cells()[0] : nullptr;
        for (size_t i = 0; i < nv; ++i)
        {
            double x = vx ? (*vx)[i] : vd.vertices()[i].x();
            double y = vy ? (*vy)[i] : vd.vertices()[i].y();
            std::memcpy(&out[k++], &x, sizeof(double));
            std::memcpy(&out[k++], &y, sizeof(double));
        }

        for (const auto& e : vd.edges())
        {
            out[k++] = e.vertex0() ? static_cast<int64_t>(e.vertex0() - v0) : -1;
        }

        for (const auto& e : vd.edges())
        {
            out[k++] = static_cast<int64_t>(e.cell() - c0);
        }

        for (const auto& e : vd.edges())
        {
            out[k++] = static_cast<int64_t>(e.next() - e0);
        }

        for (const auto& e : vd.edges())
        {
            out[k++] = static_cast<int64_t>(e.prev() - e0);
        }

        for (size_t i = 0; i < ne; i += 2)
        {
            const auto& e = vd.edges()[i];
            out[k++] = (e.is_primary() ? 1 : 0) | (e.is_curved() ? 2 : 0);
        }

        for (const auto& c : vd.cells())
        {
            out[k++] = static_cast<int64_t>(c.source_index());
        }

        for (const auto& c : vd.cells())
        {
            out[k++] = c.contains_segment() ? 3 : (c.source_category() == boost::polygon::SOURCE_CATEGORY_SEGMENT_END_POINT ? 2 : 1);
        }

        for (const auto& c : vd.cells())
        {
            out[k++] = c.incident_edge() ? static_cast<int64_t>(c.incident_edge() - e0) : -1;
        }

        return out;
    }

    std::vector<Seg> read_segments(const int32_t* coords, int32_t n)
    {
        std::vector<Seg> segs(static_cast<size_t>(n));
        for (int32_t i = 0; i < n; ++i)
        {
            segs[i] = Seg{ Pt{ coords[4 * i], coords[4 * i + 1] }, Pt{ coords[4 * i + 2], coords[4 * i + 3] } };
        }

        return segs;
    }

    // 〔Point.hpp 243–249 Point::rotate(angle)：cos / sin 后 (coord_t) round〕
    inline Pt rotated(Pt p, double cos_a, double sin_a)
    {
        double x = double(p.x);
        double y = double(p.y);
        int64_t rx = static_cast<int64_t>(std::round((cos_a * x) - (sin_a * y)));
        int64_t ry = static_cast<int64_t>(std::round((cos_a * y) + (sin_a * x)));
        // boost voronoi_builder 以 int32 收坐标（insert_segment 的隐式转换），同原版。
        return Pt{ static_cast<int32_t>(rx), static_cast<int32_t>(ry) };
    }

    // 〔Voronoi.cpp 277–360 try_to_repair_degenerated_voronoi_diagram_by_rotation〕：旋转构造、在旋转后的图上检出、端点顶点着色、其余顶点转回。
    int repair_by_rotation(const std::vector<Seg>& segs, double fix_angle, VD& vd, std::vector<double>& vx, std::vector<double>& vy)
    {
        const double ca = std::cos(fix_angle);
        const double sa = std::sin(fix_angle);
        std::vector<Seg> rot(segs.size());
        for (size_t i = 0; i < segs.size(); ++i)
        {
            rot[i] = Seg{ rotated(segs[i].a, ca, sa), rotated(segs[i].b, ca, sa) };
        }

        vd.clear();
        boost::polygon::construct_voronoi(rot.begin(), rot.end(), &vd);
        const int issue = detect_known_issues(vd, rot);

        const size_t nv = vd.vertices().size();
        const Vertex* v0 = nv ? &vd.vertices()[0] : nullptr;
        std::vector<uint64_t> color(nv, 0);
        Ctx c{ vd, rot };
        for (const Cell& cell : vd.cells())
        {
            if (cell.is_degenerate())
            {
                continue;
            }

            if (cell.contains_segment())
            {
                const Edge* eb;
                const Edge* ee;
                segment_cell_range(c, cell, eb, ee);
                if (range_valid(eb, ee))
                {
                    // encode_input_segment_endpoint：(source_index + 1) << 1 | dir（LOW 0、HIGH 1）。
                    size_t i1 = static_cast<size_t>(ee->vertex1() - v0);
                    if (color[i1] == 0)
                    {
                        color[i1] = (static_cast<uint64_t>(cell.source_index()) + 1) << 1;
                    }

                    size_t i0 = static_cast<size_t>(eb->vertex0() - v0);
                    if (color[i0] == 0)
                    {
                        color[i0] = ((static_cast<uint64_t>(cell.source_index()) + 1) << 1) | 1;
                    }
                }
            }
        }

        // make_rotated_vertex(vertex, −fix_angle)〔VoronoiUtils.cpp 349–362〕；着色的顶点换成输入端点。
        const double cb = std::cos(-fix_angle);
        const double sb = std::sin(-fix_angle);
        vx.assign(nv, 0.0);
        vy.assign(nv, 0.0);
        for (size_t i = 0; i < nv; ++i)
        {
            const Vertex& v = vd.vertices()[i];
            if (color[i] == 0)
            {
                vx[i] = (cb * v.x()) - (sb * v.y());
                vy[i] = (cb * v.y()) + (sb * v.x());
            }
            else
            {
                const Seg& s = segs[(color[i] >> 1) - 1];
                const Pt p = (color[i] & 1) ? s.b : s.a;
                vx[i] = double(p.x);
                vy[i] = double(p.y);
            }
        }

        return issue;
    }
}

extern "C"
{
    SN_EXPORT int sn_voronoi(const int32_t* coords, int32_t n, int64_t** result)
    {
        *result = nullptr;
        try
        {
            std::vector<Seg> segs = read_segments(coords, n);
            VD vd;
            boost::polygon::construct_voronoi(segs.begin(), segs.end(), &vd);
            *result = write_output(vd, nullptr, nullptr);
            return 0;
        }
        catch (...)
        {
            return 2;
        }
    }

    // 〔Voronoi.cpp 23–73 VoronoiDiagram::construct_voronoi(…, true)〕
    SN_EXPORT int sn_voronoi_repaired(const int32_t* coords, int32_t n, int64_t** result, int32_t* state, int32_t* issue)
    {
        *result = nullptr;
        *state = REPAIR_NOT_NEEDED;
        *issue = NO_ISSUE_DETECTED;
        try
        {
            std::vector<Seg> segs = read_segments(coords, n);
            VD vd;
            boost::polygon::construct_voronoi(segs.begin(), segs.end(), &vd);
            int found = detect_known_issues(vd, segs);
            if (found == NO_ISSUE_DETECTED)
            {
                *result = write_output(vd, nullptr, nullptr);
                return 0;
            }

            // 〔Voronoi.cpp 242–257〕PI 取 libslic3r 的 3.141592653589793238。
            constexpr double kPi = 3.141592653589793238;
            const double angles[4] = { kPi / 6, kPi / 5, kPi / 7, kPi / 11 };
            std::vector<double> vx;
            std::vector<double> vy;
            for (double a : angles)
            {
                found = repair_by_rotation(segs, a, vd, vx, vy);
                if (found == NO_ISSUE_DETECTED)
                {
                    break;
                }
            }

            *state = found == NO_ISSUE_DETECTED ? REPAIR_SUCCESSFUL : REPAIR_UNSUCCESSFUL;
            *issue = found;
            *result = write_output(vd, &vx, &vy);
            return 0;
        }
        catch (...)
        {
            return 2;
        }
    }

    SN_EXPORT const char* sn_voronoi_version()
    {
        return "boost.polygon 1.92.0+repair";
    }
}
