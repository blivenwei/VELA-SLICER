// snmcut：mcut 1.2.0（DEP-019；Lix deps_src 副本，作者 Floyd M. Chitalu，GPL-3.0-or-later）的 C 接口垫片。
// 函数体照搬原版 do_boolean_single〔src/libslic3r/MeshBoolean.cpp:709-846〕：同样建上下文、同一张分派标志表、
// MC_DISPATCH_VERTEX_ARRAY_DOUBLE | MC_DISPATCH_ENFORCE_GENERAL_POSITION | 运算标志，逐连通分量取顶点与三角化面，
// 片段在 BELOW 且补丁在 OUTSIDE 时反转绕向，面索引加前序分量顶点数偏移。无全局状态，每次调用自建并释放上下文。
//
// 与原版的差别（只在接口层）：
//   - 输入只收三角网格，faceSizes（全为 3）在垫片内生成，与原版 triangle_mesh_to_mcut〔MeshBoolean.cpp:595-610〕相同。
//   - 原版开头"源网格为空且 UNION / B_NOT_A 时直接取切割网格"〔:737-741〕不在此处，由调用方处理。
//   - 原版的调试回调〔:712-719〕只写日志，不装。
//   - 原版 UNION 失败时调 merge_mcut_meshes(src, cut) 并返回 true〔:755-758、:767-770〕：此处返回 2，合并由调用方做。
//   - 原版 numConnComps 未初始化；此处初值 0（mcGetConnectedComponents 失败而未写入时按 0 计）。
//
// op：0 = A_NOT_B，1 = B_NOT_A，2 = UNION，3 = INTERSECTION。
// 顶点为 double x,y,z 平铺；面为 uint32 三元组平铺。计数单位：顶点数、三角形数。
// 返回值：0 成功，*outV / *outF 由 malloc 分配（结果为空时可为 NULL），调用方读完调 snm_free；
//         1 失败（原版返回 false，或 op 越界，或 C++ 异常）；2 UNION 回落（调用方把 src 与 cut 直接合并）。
//
// snmcut 2 另加表面切割（Lix CutSurface.cpp 的 CGAL corefine / clip 换成 mcut）用的 snm_seam_corefine、snm_clip_fragments，
// 结果经句柄取（snm_result_field / snm_result_free）；snm_version 改为 "snmcut 2: mcut 1.2.0"。

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <new>
#include <vector>
#include "mcut/mcut.h"

// Windows：导出由 .def 在链接 dll 时给出（与 snclipper 相同，暂未写）。其他平台用可见性属性。
#if defined(_WIN32)
#define SNM_EXPORT
#else
#define SNM_EXPORT __attribute__((visibility("default")))
#endif

namespace
{
    // 原版 booleanOpts 表〔MeshBoolean.cpp:724-729〕，按 op 编号排列。
    const McFlags kBooleanOpts[4] = {
        MC_DISPATCH_FILTER_FRAGMENT_SEALING_INSIDE | MC_DISPATCH_FILTER_FRAGMENT_LOCATION_ABOVE,  // A_NOT_B
        MC_DISPATCH_FILTER_FRAGMENT_SEALING_OUTSIDE | MC_DISPATCH_FILTER_FRAGMENT_LOCATION_BELOW, // B_NOT_A
        MC_DISPATCH_FILTER_FRAGMENT_SEALING_OUTSIDE | MC_DISPATCH_FILTER_FRAGMENT_LOCATION_ABOVE, // UNION
        MC_DISPATCH_FILTER_FRAGMENT_SEALING_INSIDE | MC_DISPATCH_FILTER_FRAGMENT_LOCATION_BELOW,  // INTERSECTION
    };

    const int kOpUnion = 2;

    int BooleanSingle(int op, const double* srcV, uint32_t nSrcV, const uint32_t* srcF, uint32_t nSrcF,
                      const double* cutV, uint32_t nCutV, const uint32_t* cutF, uint32_t nCutF,
                      std::vector<double>& outV, std::vector<uint32_t>& outF)
    {
        const McFlags boolOpFlags = kBooleanOpts[op];
        const std::vector<uint32_t> srcSizes(nSrcF, 3u);
        const std::vector<uint32_t> cutSizes(nCutF, 3u);

        // create context
        McContext context = MC_NULL_HANDLE;
        McResult err = mcCreateContext(&context, 0);
        if (err != MC_NO_ERROR)
        {
            return 1;
        }

        err = mcDispatch(context,
                         MC_DISPATCH_VERTEX_ARRAY_DOUBLE |          // vertices are in array of doubles
                             MC_DISPATCH_ENFORCE_GENERAL_POSITION | // perturb if necessary
                             boolOpFlags,                           // filter flags which specify the type of output we want
                         // source mesh
                         reinterpret_cast<const void*>(srcV), srcF, srcSizes.data(), nSrcV, nSrcF,
                         // cut mesh
                         reinterpret_cast<const void*>(cutV), cutF, cutSizes.data(), nCutV, nCutF);
        if (err != MC_NO_ERROR)
        {
            mcReleaseContext(context);
            return op == kOpUnion ? 2 : 1;
        }

        // query the number of available connected component
        uint32_t numConnComps = 0;
        err = mcGetConnectedComponents(context, MC_CONNECTED_COMPONENT_TYPE_FRAGMENT, 0, NULL, &numConnComps);
        if (err != MC_NO_ERROR || numConnComps == 0)
        {
            mcReleaseContext(context);
            if (numConnComps == 0 && op == kOpUnion)
            {
                return 2;
            }

            return 1;
        }

        std::vector<McConnectedComponent> connectedComponents(numConnComps, MC_NULL_HANDLE);
        err = mcGetConnectedComponents(context, MC_CONNECTED_COMPONENT_TYPE_FRAGMENT, (uint32_t)connectedComponents.size(), connectedComponents.data(), NULL);

        int N_vertices = 0;
        // traversal of all connected components
        for (int n = 0; n < (int)numConnComps; ++n)
        {
            // query the data of each connected component from MCUT
            McConnectedComponent connComp = connectedComponents[n];

            // query the vertices
            McSize numBytes = 0;
            err = mcGetConnectedComponentData(context, connComp, MC_CONNECTED_COMPONENT_DATA_VERTEX_DOUBLE, 0, NULL, &numBytes);
            uint32_t ccVertexCount = (uint32_t)(numBytes / (sizeof(double) * 3));
            std::vector<double> ccVertices((uint64_t)ccVertexCount * 3u, 0);
            err = mcGetConnectedComponentData(context, connComp, MC_CONNECTED_COMPONENT_DATA_VERTEX_DOUBLE, numBytes, (void*)ccVertices.data(), NULL);

            // query the faces
            numBytes = 0;
            err = mcGetConnectedComponentData(context, connComp, MC_CONNECTED_COMPONENT_DATA_FACE_TRIANGULATION, 0, NULL, &numBytes);
            std::vector<uint32_t> ccFaceIndices(numBytes / sizeof(uint32_t), 0);
            err = mcGetConnectedComponentData(context, connComp, MC_CONNECTED_COMPONENT_DATA_FACE_TRIANGULATION, numBytes, ccFaceIndices.data(), NULL);
            std::vector<uint32_t> faceSizes(ccFaceIndices.size() / 3, 3);

            const uint32_t ccFaceCount = static_cast<uint32_t>(faceSizes.size());

            McPatchLocation patchLocation = (McPatchLocation)0;
            err = mcGetConnectedComponentData(context, connComp, MC_CONNECTED_COMPONENT_DATA_PATCH_LOCATION, sizeof(McPatchLocation), &patchLocation, NULL);

            McFragmentLocation fragmentLocation = (McFragmentLocation)0;
            err = mcGetConnectedComponentData(context, connComp, MC_CONNECTED_COMPONENT_DATA_FRAGMENT_LOCATION, sizeof(McFragmentLocation), &fragmentLocation, NULL);

            outV.insert(outV.end(), ccVertices.begin(), ccVertices.end());

            // add offset to face index
            for (size_t i = 0; i < ccFaceIndices.size(); i++)
            {
                ccFaceIndices[i] += N_vertices;
            }

            int faceVertexOffsetBase = 0;

            // for each face in CC
            for (uint32_t f = 0; f < ccFaceCount; ++f)
            {
                bool reverseWindingOrder = (fragmentLocation == MC_FRAGMENT_LOCATION_BELOW) && (patchLocation == MC_PATCH_LOCATION_OUTSIDE);
                int faceSize = faceSizes.at(f);
                if (reverseWindingOrder)
                {
                    std::vector<uint32_t> faceIndex(faceSize);
                    // for each vertex in face（原版此处按 v 从大到小逐个同位复制，faceIndex 与原序相同，实际不反转；照抄）
                    for (int v = faceSize - 1; v >= 0; v--)
                    {
                        faceIndex[v] = ccFaceIndices[(uint64_t)faceVertexOffsetBase + v];
                    }

                    std::copy(faceIndex.begin(), faceIndex.end(), ccFaceIndices.begin() + faceVertexOffsetBase);
                }

                faceVertexOffsetBase += faceSize;
            }

            outF.insert(outF.end(), ccFaceIndices.begin(), ccFaceIndices.end());

            N_vertices += ccVertexCount;
        }

        // free connected component data
        err = mcReleaseConnectedComponents(context, 0, NULL);
        // destroy context
        err = mcReleaseContext(context);
        (void)err;
        return 0;
    }

    template <typename T>
    T* CopyOut(const std::vector<T>& v)
    {
        if (v.empty())
        {
            return nullptr;
        }

        T* p = static_cast<T*>(std::malloc(v.size() * sizeof(T)));
        if (p == nullptr)
        {
            throw std::bad_alloc();
        }

        std::memcpy(p, v.data(), v.size() * sizeof(T));
        return p;
    }

    // ---- snmcut 2：表面切割（CutSurface）用的两个分派 -------------------------------------------------------------
    // 结果放在不透明句柄里，C# 逐字段取（snm_result_field），读完调 snm_result_free。

    struct SnmResult
    {
        std::vector<double> vertices;        // 0：顶点 xyz
        std::vector<uint32_t> vertexMap;     // 1：每顶点的输入顶点号（MC_UNDEFINED_VALUE = 交点或分割新点）
        std::vector<uint32_t> seamVertices;  // 2：交线顶点（结果内下标）
        std::vector<uint32_t> faceSizes;     // 3：多边形面的边数
        std::vector<uint32_t> faces;         // 4：多边形面的顶点
        std::vector<uint32_t> faceMap;       // 5：每多边形面的输入面号
        std::vector<uint32_t> triangles;     // 6：三角化（结果内下标）
        std::vector<uint32_t> triangleMap;   // 7：每三角形的输入面号
        std::vector<uint32_t> ccVertexCount; // 8：每连通分量顶点数
        std::vector<uint32_t> ccTriangleCount; // 9：每连通分量三角形数
        std::vector<uint32_t> ccLocation;    // 10：每连通分量的 McFragmentLocation（接缝为 0）
        std::vector<double> perturbation;    // 11：施加在切割网格上的平移（3 个 double，未扰动为 0）
    };

    template <typename T>
    std::vector<T> QueryArray(McContext ctx, McConnectedComponent cc, McFlags what)
    {
        McSize numBytes = 0;
        if (mcGetConnectedComponentData(ctx, cc, what, 0, NULL, &numBytes) != MC_NO_ERROR || numBytes == 0)
        {
            return {};
        }

        std::vector<T> out(numBytes / sizeof(T));
        if (mcGetConnectedComponentData(ctx, cc, what, numBytes, out.data(), NULL) != MC_NO_ERROR)
        {
            return {};
        }

        return out;
    }

    // 把一个连通分量追加到结果（下标加前序顶点数偏移；映射表原样）。
    void AppendComponent(McContext ctx, McConnectedComponent cc, bool withPolygons, bool withSeam, uint32_t location, SnmResult& r)
    {
        const uint32_t base = static_cast<uint32_t>(r.vertices.size() / 3);
        std::vector<double> v = QueryArray<double>(ctx, cc, MC_CONNECTED_COMPONENT_DATA_VERTEX_DOUBLE);
        const uint32_t nv = static_cast<uint32_t>(v.size() / 3);
        std::vector<uint32_t> vmap = QueryArray<uint32_t>(ctx, cc, MC_CONNECTED_COMPONENT_DATA_VERTEX_MAP);
        vmap.resize(nv, MC_UNDEFINED_VALUE);
        r.vertices.insert(r.vertices.end(), v.begin(), v.end());
        r.vertexMap.insert(r.vertexMap.end(), vmap.begin(), vmap.end());
        if (withSeam)
        {
            for (uint32_t s : QueryArray<uint32_t>(ctx, cc, MC_CONNECTED_COMPONENT_DATA_SEAM_VERTEX))
            {
                r.seamVertices.push_back(s + base);
            }
        }

        if (withPolygons)
        {
            std::vector<uint32_t> sizes = QueryArray<uint32_t>(ctx, cc, MC_CONNECTED_COMPONENT_DATA_FACE_SIZE);
            std::vector<uint32_t> f = QueryArray<uint32_t>(ctx, cc, MC_CONNECTED_COMPONENT_DATA_FACE);
            std::vector<uint32_t> fmap = QueryArray<uint32_t>(ctx, cc, MC_CONNECTED_COMPONENT_DATA_FACE_MAP);
            fmap.resize(sizes.size(), MC_UNDEFINED_VALUE);
            for (uint32_t& i : f)
            {
                i += base;
            }

            r.faceSizes.insert(r.faceSizes.end(), sizes.begin(), sizes.end());
            r.faces.insert(r.faces.end(), f.begin(), f.end());
            r.faceMap.insert(r.faceMap.end(), fmap.begin(), fmap.end());
        }

        std::vector<uint32_t> t = QueryArray<uint32_t>(ctx, cc, MC_CONNECTED_COMPONENT_DATA_FACE_TRIANGULATION);
        std::vector<uint32_t> tmap = QueryArray<uint32_t>(ctx, cc, MC_CONNECTED_COMPONENT_DATA_FACE_TRIANGULATION_MAP);
        tmap.resize(t.size() / 3, MC_UNDEFINED_VALUE);
        for (uint32_t& i : t)
        {
            i += base;
        }

        r.triangles.insert(r.triangles.end(), t.begin(), t.end());
        r.triangleMap.insert(r.triangleMap.end(), tmap.begin(), tmap.end());
        r.ccVertexCount.push_back(nv);
        r.ccTriangleCount.push_back(static_cast<uint32_t>(t.size() / 3));
        r.ccLocation.push_back(location);
    }

    // 定序伪随机（splitmix64），各平台相同；取 [-1, 1)。mcut 自带的扰动用 std::uniform_real_distribution，结果随标准库实现而变。
    double NextUnit(uint64_t& state)
    {
        uint64_t z = (state += 0x9E3779B97F4A7C15ull);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9ull;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBull;
        z ^= z >> 31;
        return (static_cast<double>(z >> 11) * (1.0 / 9007199254740992.0)) * 2.0 - 1.0;
    }

    const uint32_t kSeamAttempts = 16;

    // 一次接缝分派（源网格须为单个连通分量，mcut 1.2.0 preproc.cpp:384-391）。返回 0 成功（r 可为空 = 无接缝），
    // 2 分派失败（一般位置不满足等，可换平移重试），1 失败。
    int SeamDispatch(const double* srcV, uint32_t nSrcV, const uint32_t* srcF, uint32_t nSrcF,
                     const double* cutV, uint32_t nCutV, const uint32_t* cutF, uint32_t nCutF, SnmResult& r)
    {
        const std::vector<uint32_t> srcSizes(nSrcF, 3u);
        const std::vector<uint32_t> cutSizes(nCutF, 3u);
        McContext context = MC_NULL_HANDLE;
        if (mcCreateContext(&context, 0) != MC_NO_ERROR)
        {
            return 1;
        }

        McResult err = mcDispatch(context,
                                  MC_DISPATCH_VERTEX_ARRAY_DOUBLE | MC_DISPATCH_INCLUDE_VERTEX_MAP | MC_DISPATCH_INCLUDE_FACE_MAP | MC_DISPATCH_FILTER_SEAM_SRCMESH,
                                  reinterpret_cast<const void*>(srcV), srcF, srcSizes.data(), nSrcV, nSrcF,
                                  reinterpret_cast<const void*>(cutV), cutF, cutSizes.data(), nCutV, nCutF);
        if (err != MC_NO_ERROR)
        {
            mcReleaseContext(context);
            return 2;
        }

        uint32_t num = 0;
        err = mcGetConnectedComponents(context, MC_CONNECTED_COMPONENT_TYPE_SEAM, 0, NULL, &num);
        std::vector<McConnectedComponent> ccs(num, MC_NULL_HANDLE);
        if (err == MC_NO_ERROR && num > 0)
        {
            err = mcGetConnectedComponents(context, MC_CONNECTED_COMPONENT_TYPE_SEAM, num, ccs.data(), NULL);
        }

        if (err == MC_NO_ERROR)
        {
            for (McConnectedComponent cc : ccs)
            {
                McSeamOrigin origin = (McSeamOrigin)0;
                if (mcGetConnectedComponentData(context, cc, MC_CONNECTED_COMPONENT_DATA_ORIGIN, sizeof(McSeamOrigin), &origin, NULL) != MC_NO_ERROR ||
                    origin != MC_SEAM_ORIGIN_SRCMESH)
                {
                    continue;
                }

                AppendComponent(context, cc, true, true, 0, r);
            }
        }

        mcReleaseConnectedComponents(context, 0, NULL);
        mcReleaseContext(context);
        return err == MC_NO_ERROR ? 0 : 1;
    }

    // 局部映射换成全局号：局部号 < n 的查表，其余（交点、切割网格元素）一律 MC_UNDEFINED_VALUE。
    void Remap(std::vector<uint32_t>& map, size_t from, const std::vector<uint32_t>& global)
    {
        for (size_t i = from; i < map.size(); ++i)
        {
            map[i] = map[i] < global.size() ? global[map[i]] : MC_UNDEFINED_VALUE;
        }
    }

    // 源网格的接缝（MC_DISPATCH_FILTER_SEAM_SRCMESH：源网格加上沿交线插入的边与点）。
    // mcut 1.2.0 拒收多连通分量的源网格，故按连通分量（共用顶点）拆开逐个分派，结果拼接：映射换回全局号，
    // 无接缝的分量原样带入（顶点、三角形不变，映射为自身），使结果仍覆盖整个源网格。
    // 先不扰动分派；任一分量因一般位置不满足而失败时，把切割网格整体平移一个定序的小向量后全部重来（幅度同 mcut：
    // 1e-4 × 切割网格包围盒对角线），最多 kSeamAttempts 次；各分量用同一平移。平移量写进结果，调用方据此在扰动后的切割网格上判定交点来源。
    // 返回 0 成功（有接缝），3 无接缝（不相交，或只是部分切割而 mcut 不给接缝），1 失败。
    int SeamCorefine(const double* srcV, uint32_t nSrcV, const uint32_t* srcF, uint32_t nSrcF,
                     const double* cutV, uint32_t nCutV, const uint32_t* cutF, uint32_t nCutF, SnmResult& r)
    {
        // 源网格连通分量（并查集，按共用顶点）；分量内顶点与面保持原相对次序。
        std::vector<uint32_t> parent(nSrcV);
        for (uint32_t i = 0; i < nSrcV; ++i)
        {
            parent[i] = i;
        }

        auto find = [&](uint32_t x) {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        };
        for (uint32_t f = 0; f < nSrcF; ++f)
        {
            for (int k = 1; k < 3; ++k)
            {
                const uint32_t a = srcF[(size_t)f * 3], b = srcF[(size_t)f * 3 + k];
                if (a >= nSrcV || b >= nSrcV)
                {
                    return 1;
                }

                const uint32_t ra = find(a), rb = find(b);
                if (ra != rb)
                {
                    parent[std::max(ra, rb)] = std::min(ra, rb);
                }
            }
        }

        struct Part
        {
            std::vector<uint32_t> verts; // 局部 → 全局顶点号
            std::vector<uint32_t> faces; // 局部 → 全局面号
            std::vector<double> v;
            std::vector<uint32_t> f;
        };
        std::vector<int> partOfRoot(nSrcV, -1);
        std::vector<uint32_t> localIndex(nSrcV, 0);
        std::vector<Part> parts;
        for (uint32_t f = 0; f < nSrcF; ++f)
        {
            const uint32_t root = find(srcF[(size_t)f * 3]);
            if (partOfRoot[root] < 0)
            {
                partOfRoot[root] = static_cast<int>(parts.size());
                parts.emplace_back();
            }

            parts[partOfRoot[root]].faces.push_back(f);
        }

        // 顶点按全局序号分入各分量（只收被面用到的顶点）。
        std::vector<char> used(nSrcV, 0);
        for (uint32_t i = 0; i < nSrcF * 3; ++i)
        {
            used[srcF[i]] = 1;
        }

        for (uint32_t i = 0; i < nSrcV; ++i)
        {
            if (!used[i])
            {
                continue;
            }

            Part& part = parts[partOfRoot[find(i)]];
            localIndex[i] = static_cast<uint32_t>(part.verts.size());
            part.verts.push_back(i);
            part.v.insert(part.v.end(), srcV + (size_t)i * 3, srcV + (size_t)i * 3 + 3);
        }

        for (Part& part : parts)
        {
            for (uint32_t f : part.faces)
            {
                for (int k = 0; k < 3; ++k)
                {
                    part.f.push_back(localIndex[srcF[(size_t)f * 3 + k]]);
                }
            }
        }

        double lo[3] = {0, 0, 0};
        double hi[3] = {0, 0, 0};
        for (uint32_t i = 0; i < nCutV; ++i)
        {
            for (int k = 0; k < 3; ++k)
            {
                const double c = cutV[(size_t)i * 3 + k];
                if (i == 0 || c < lo[k]) lo[k] = c;
                if (i == 0 || c > hi[k]) hi[k] = c;
            }
        }

        const double diag = std::sqrt((hi[0] - lo[0]) * (hi[0] - lo[0]) + (hi[1] - lo[1]) * (hi[1] - lo[1]) + (hi[2] - lo[2]) * (hi[2] - lo[2]));
        const double scale = 1e-4 * diag;
        uint64_t state = 0x5EEDull;
        std::vector<double> moved(cutV, cutV + (size_t)nCutV * 3);
        double delta[3] = {0, 0, 0};
        for (uint32_t attempt = 0; attempt < kSeamAttempts; ++attempt)
        {
            if (attempt > 0)
            {
                for (int k = 0; k < 3; ++k)
                {
                    delta[k] = NextUnit(state) * scale;
                }

                for (uint32_t i = 0; i < nCutV; ++i)
                {
                    for (int k = 0; k < 3; ++k)
                    {
                        moved[(size_t)i * 3 + k] = cutV[(size_t)i * 3 + k] + delta[k];
                    }
                }
            }

            SnmResult out;
            bool retry = false;
            bool anySeam = false;
            for (const Part& part : parts)
            {
                const size_t v0 = out.vertexMap.size(), f0 = out.faceMap.size(), t0 = out.triangleMap.size(), c0 = out.ccVertexCount.size();
                const int rc = SeamDispatch(part.v.data(), static_cast<uint32_t>(part.verts.size()), part.f.data(), static_cast<uint32_t>(part.faces.size()),
                                            moved.data(), nCutV, cutF, nCutF, out);
                if (rc == 1)
                {
                    return 1;
                }

                if (rc == 2)
                {
                    retry = true;
                    break;
                }

                if (out.ccVertexCount.size() > c0)
                {
                    anySeam = true;
                    Remap(out.vertexMap, v0, part.verts);
                    Remap(out.faceMap, f0, part.faces);
                    Remap(out.triangleMap, t0, part.faces);
                    continue;
                }

                // 无接缝：分量原样带入。
                const uint32_t base = static_cast<uint32_t>(out.vertices.size() / 3);
                out.vertices.insert(out.vertices.end(), part.v.begin(), part.v.end());
                out.vertexMap.insert(out.vertexMap.end(), part.verts.begin(), part.verts.end());
                for (size_t i = 0; i < part.faces.size(); ++i)
                {
                    out.faceSizes.push_back(3u);
                    out.faceMap.push_back(part.faces[i]);
                    out.triangleMap.push_back(part.faces[i]);
                    for (int k = 0; k < 3; ++k)
                    {
                        out.faces.push_back(part.f[i * 3 + k] + base);
                        out.triangles.push_back(part.f[i * 3 + k] + base);
                    }
                }

                out.ccVertexCount.push_back(static_cast<uint32_t>(part.verts.size()));
                out.ccTriangleCount.push_back(static_cast<uint32_t>(part.faces.size()));
                out.ccLocation.push_back(0u);
            }

            if (retry)
            {
                continue;
            }

            if (!anySeam)
            {
                return 3;
            }

            out.perturbation.assign(delta, delta + 3);
            r = std::move(out);
            return 0;
        }

        return 1;
    }

    // 源网格被切割网格分开的不封口碎片（SEALING_NONE，ABOVE / BELOW / UNDEFINED 全取），带位置与顶点映射。
    // 分派标志同 do_boolean_single 的 VERTEX_ARRAY_DOUBLE | ENFORCE_GENERAL_POSITION。无交时结果为零个分量。返回 0 成功，1 失败。
    int ClipFragments(const double* srcV, uint32_t nSrcV, const uint32_t* srcF, uint32_t nSrcF,
                      const double* cutV, uint32_t nCutV, const uint32_t* cutF, uint32_t nCutF, SnmResult& r)
    {
        const std::vector<uint32_t> srcSizes(nSrcF, 3u);
        const std::vector<uint32_t> cutSizes(nCutF, 3u);
        McContext context = MC_NULL_HANDLE;
        if (mcCreateContext(&context, 0) != MC_NO_ERROR)
        {
            return 1;
        }

        McResult err = mcDispatch(context,
                                  MC_DISPATCH_VERTEX_ARRAY_DOUBLE | MC_DISPATCH_ENFORCE_GENERAL_POSITION | MC_DISPATCH_INCLUDE_VERTEX_MAP | MC_DISPATCH_INCLUDE_FACE_MAP |
                                      MC_DISPATCH_FILTER_FRAGMENT_SEALING_NONE | MC_DISPATCH_FILTER_FRAGMENT_LOCATION_ABOVE |
                                      MC_DISPATCH_FILTER_FRAGMENT_LOCATION_BELOW | MC_DISPATCH_FILTER_FRAGMENT_LOCATION_UNDEFINED,
                                  reinterpret_cast<const void*>(srcV), srcF, srcSizes.data(), nSrcV, nSrcF,
                                  reinterpret_cast<const void*>(cutV), cutF, cutSizes.data(), nCutV, nCutF);
        if (err != MC_NO_ERROR)
        {
            mcReleaseContext(context);
            return 1;
        }

        uint32_t num = 0;
        err = mcGetConnectedComponents(context, MC_CONNECTED_COMPONENT_TYPE_FRAGMENT, 0, NULL, &num);
        std::vector<McConnectedComponent> ccs(num, MC_NULL_HANDLE);
        if (err == MC_NO_ERROR && num > 0)
        {
            err = mcGetConnectedComponents(context, MC_CONNECTED_COMPONENT_TYPE_FRAGMENT, num, ccs.data(), NULL);
        }

        if (err == MC_NO_ERROR)
        {
            for (McConnectedComponent cc : ccs)
            {
                McFragmentLocation location = (McFragmentLocation)0;
                mcGetConnectedComponentData(context, cc, MC_CONNECTED_COMPONENT_DATA_FRAGMENT_LOCATION, sizeof(McFragmentLocation), &location, NULL);
                AppendComponent(context, cc, false, false, static_cast<uint32_t>(location), r);
            }
        }

        mcReleaseConnectedComponents(context, 0, NULL);
        mcReleaseContext(context);
        return err == MC_NO_ERROR ? 0 : 1;
    }

    template <typename Fn>
    int RunToHandle(Fn fn, void** outResult)
    {
        if (outResult == nullptr)
        {
            return 1;
        }

        *outResult = nullptr;
        SnmResult* r = nullptr;
        try
        {
            r = new SnmResult();
            const int rc = fn(*r);
            if (rc != 0)
            {
                delete r;
                return rc;
            }

            *outResult = r;
            return 0;
        }
        catch (...)
        {
            delete r;
            return 1;
        }
    }
}

extern "C"
{
    SNM_EXPORT int snm_boolean_single(int op, const double* srcV, uint32_t nSrcV, const uint32_t* srcF, uint32_t nSrcF,
                                      const double* cutV, uint32_t nCutV, const uint32_t* cutF, uint32_t nCutF,
                                      double** outV, uint32_t* nOutV, uint32_t** outF, uint32_t* nOutF)
    {
        if (outV == nullptr || nOutV == nullptr || outF == nullptr || nOutF == nullptr)
        {
            return 1;
        }

        *outV = nullptr;
        *outF = nullptr;
        *nOutV = 0;
        *nOutF = 0;
        if (op < 0 || op > 3)
        {
            return 1;
        }

        double* v = nullptr;
        try
        {
            std::vector<double> rv;
            std::vector<uint32_t> rf;
            const int rc = BooleanSingle(op, srcV, nSrcV, srcF, nSrcF, cutV, nCutV, cutF, nCutF, rv, rf);
            if (rc != 0)
            {
                return rc;
            }

            v = CopyOut(rv);
            uint32_t* f = CopyOut(rf);
            *outV = v;
            *outF = f;
            *nOutV = static_cast<uint32_t>(rv.size() / 3);
            *nOutF = static_cast<uint32_t>(rf.size() / 3);
            return 0;
        }
        catch (...)
        {
            std::free(v);
            *outV = nullptr;
            *outF = nullptr;
            *nOutV = 0;
            *nOutF = 0;
            return 1;
        }
    }

    // snmcut 2：源网格接缝（见 SeamCorefine）。返回 0 / 1 / 3；0 时 *outResult 为句柄。
    SNM_EXPORT int snm_seam_corefine(const double* srcV, uint32_t nSrcV, const uint32_t* srcF, uint32_t nSrcF,
                                     const double* cutV, uint32_t nCutV, const uint32_t* cutF, uint32_t nCutF, void** outResult)
    {
        return RunToHandle([&](SnmResult& r) { return SeamCorefine(srcV, nSrcV, srcF, nSrcF, cutV, nCutV, cutF, nCutF, r); }, outResult);
    }

    // snmcut 2：不封口碎片（见 ClipFragments）。返回 0 / 1；0 时 *outResult 为句柄。
    SNM_EXPORT int snm_clip_fragments(const double* srcV, uint32_t nSrcV, const uint32_t* srcF, uint32_t nSrcF,
                                      const double* cutV, uint32_t nCutV, const uint32_t* cutF, uint32_t nCutF, void** outResult)
    {
        return RunToHandle([&](SnmResult& r) { return ClipFragments(srcV, nSrcV, srcF, nSrcF, cutV, nCutV, cutF, nCutF, r); }, outResult);
    }

    // 取结果字段（编号见 SnmResult）：*data 指向句柄内部数组（句柄释放前有效），*count 为元素个数。字段号越界返回 1。
    SNM_EXPORT int snm_result_field(void* result, int field, const void** data, uint32_t* count)
    {
        if (result == nullptr || data == nullptr || count == nullptr)
        {
            return 1;
        }

        SnmResult& r = *static_cast<SnmResult*>(result);
        auto put = [&](const auto& v) {
            *data = v.empty() ? nullptr : static_cast<const void*>(v.data());
            *count = static_cast<uint32_t>(v.size());
            return 0;
        };
        switch (field)
        {
        case 0: return put(r.vertices);
        case 1: return put(r.vertexMap);
        case 2: return put(r.seamVertices);
        case 3: return put(r.faceSizes);
        case 4: return put(r.faces);
        case 5: return put(r.faceMap);
        case 6: return put(r.triangles);
        case 7: return put(r.triangleMap);
        case 8: return put(r.ccVertexCount);
        case 9: return put(r.ccTriangleCount);
        case 10: return put(r.ccLocation);
        case 11: return put(r.perturbation);
        default: return 1;
        }
    }

    SNM_EXPORT void snm_result_free(void* result)
    {
        delete static_cast<SnmResult*>(result);
    }

    SNM_EXPORT void snm_free(void* buffer)
    {
        std::free(buffer);
    }

    SNM_EXPORT const char* snm_version()
    {
        return "snmcut 2: mcut 1.2.0";
    }
}
