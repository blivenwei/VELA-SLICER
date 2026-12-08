// Draco 解码垫片（DEP-020 draco 1.5.7，ADR-052，D-DRC-001）：照 Lix 3bd21e04 src/libslic3r/Format/DRC.cpp 26–92 load_drc 的判定逐条移植，只解码，不写文件。
// 与原版的接口层差别：原版内存映射整文件，这里由调用方交入字节；顶点、下标改由返回码与输出数组交回，TriangleMesh 的构造与体积翻转在 C# 侧（DrcImporter）。
// 返回 0 成功；1 不是三角网格（含头部无法识别）；2 解码失败；3 无 POSITION 属性；4 顶点位置无法转为 float；5 面的顶点号非法。
// 成功时 *xyz（3 × *nv 个 float）与 *tri（3 × *nf 个 uint32）由 sndraco_free 释放。
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <new>

#include "draco/compression/decode.h"
#include "draco/mesh/mesh.h"

// Windows：导出由 .def 在链接 dll 时给出（与 snclipper / snmcut 相同，暂未写）。其他平台用可见性属性。
#if defined(_WIN32)
#define SN_EXPORT extern "C"
#else
#define SN_EXPORT extern "C" __attribute__((visibility("default")))
#endif

using namespace draco;

SN_EXPORT int sndraco_decode(const uint8_t* data, int64_t len, float** xyz, int64_t* nv, uint32_t** tri, int64_t* nf)
{
    *xyz = nullptr;
    *tri = nullptr;
    *nv = 0;
    *nf = 0;
    try {
        DecoderBuffer buffer;
        buffer.Init(reinterpret_cast<const char*>(data), static_cast<size_t>(len));

        auto geotype = Decoder::GetEncodedGeometryType(&buffer);
        if ((!geotype.ok()) || geotype.value() != TRIANGULAR_MESH) {
            return 1;
        }

        Decoder decoder;
        Mesh dracoMesh;
        Status status = decoder.DecodeBufferToGeometry(&buffer, &dracoMesh);
        if (!status.ok()) {
            return 2;
        }

        const PointAttribute* const positions = dracoMesh.GetNamedAttribute(GeometryAttribute::POSITION);
        if (positions == nullptr) {
            return 3;
        }

        size_t num_vertices = positions->size();
        size_t num_faces = dracoMesh.num_faces();
        float* v = static_cast<float*>(std::malloc(sizeof(float) * 3 * (num_vertices > 0 ? num_vertices : 1)));
        uint32_t* f = static_cast<uint32_t*>(std::malloc(sizeof(uint32_t) * 3 * (num_faces > 0 ? num_faces : 1)));
        if (v == nullptr || f == nullptr) {
            std::free(v);
            std::free(f);
            return 2;
        }

        for (AttributeValueIndex i(0); i < num_vertices; ++i) {
            float pos[3];
            if (!positions->ConvertValue<float>(i, 3, pos)) {
                std::free(v);
                std::free(f);
                return 4;
            }
            std::memcpy(v + 3 * i.value(), pos, sizeof(pos));
        }

        // The Draco decoder does not check face indices against the point count.
        const uint32_t num_points = dracoMesh.num_points();
        for (FaceIndex i(0); i < num_faces; ++i) {
            const Mesh::Face& face = dracoMesh.face(i);
            for (int k = 0; k < 3; ++k) {
                const size_t vertex_idx = face[k].value() < num_points ? positions->mapped_index(face[k]).value() : num_vertices;
                if (vertex_idx >= num_vertices) {
                    std::free(v);
                    std::free(f);
                    return 5;
                }
                f[3 * i.value() + k] = static_cast<uint32_t>(vertex_idx);
            }
        }

        *xyz = v;
        *tri = f;
        *nv = static_cast<int64_t>(num_vertices);
        *nf = static_cast<int64_t>(num_faces);
        return 0;
    } catch (...) {
        return 2;
    }
}

SN_EXPORT const char* sndraco_version()
{
    // 与 scripts/build-native-draco.sh 的 ABI 印记、SlicerNet.Cli 的 SnDracoAbi 同一行。
    return "sndraco 1: draco 1.5.7";
}

SN_EXPORT void sndraco_free(void* p)
{
    std::free(p);
}
