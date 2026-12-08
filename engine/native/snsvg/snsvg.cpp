// SVG 解析垫片（DEP-021 nanosvg，ADR-053，D-SVG-001）：照 Lix 3bd21e04 src/libslic3r/Format/svg.cpp get_svg_profile 的解析入口
// nsvgParseFromFile(path, "mm", 96.0f)：原版读入整份文件后调 nsvgParse，这里由调用方交入字节，同样补一个 NUL 后调 nsvgParse。
// 只交回原版后续用到的字段（逐图形：是否"填充"、strokeWidth；逐路径：点数与 pts），采样、偏置、成体在 C# 侧（SvgImporter）。
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <new>
#include <vector>

#define NANOSVG_IMPLEMENTATION
#include "nanosvg.h"

// Windows：导出由 .def 在链接 dll 时给出（与 snclipper / snmcut / sndraco 相同，暂未写）。其他平台用可见性属性。
#if defined(_WIN32)
#define SN_EXPORT extern "C"
#else
#define SN_EXPORT extern "C" __attribute__((visibility("default")))
#endif

namespace
{
    void put_i32(std::vector<uint8_t>& out, int32_t v)
    {
        uint8_t b[4];
        std::memcpy(b, &v, 4);
        out.insert(out.end(), b, b + 4);
    }

    void put_f32(std::vector<uint8_t>& out, float v)
    {
        uint8_t b[4];
        std::memcpy(b, &v, 4);
        out.insert(out.end(), b, b + 4);
    }
}

// 返回 0 成功，1 nsvgParse 返回空（原版 "could not open svg"），2 没有图形（原版 "could not parse imported svg data"），3 内存不足或其他异常。
// 成功时 *blob 为垫片分配的缓冲（snsvg_free 释放），*blob_len 为字节数。布局（小端，4 字节对齐）：
//   int32 图形数；逐图形：int32 填充（0/1），float strokeWidth，int32 路径数；逐路径：int32 点数 npts，float pts[2·npts]。
SN_EXPORT int snsvg_parse(const uint8_t* data, int64_t len, uint8_t** blob, int64_t* blob_len)
{
    *blob = nullptr;
    *blob_len = 0;
    try
    {
        char* text = static_cast<char*>(std::malloc(static_cast<size_t>(len) + 1));
        if (text == nullptr) {
            return 3;
        }
        std::memcpy(text, data, static_cast<size_t>(len));
        text[len] = '\0';
        NSVGimage* svg_data = nsvgParse(text, "mm", 96.0f);
        std::free(text);
        if (svg_data == nullptr) {
            return 1;
        }
        if (svg_data->shapes == nullptr) {
            nsvgDelete(svg_data);
            return 2;
        }

        std::vector<uint8_t> out;
        int32_t count = 0;
        put_i32(out, 0);
        for (NSVGshape* shape = svg_data->shapes; shape; shape = shape->next) {
            // 原版的"填充"判定照写：shape->fill.gradient != nullptr（与 color 同一联合体，D-SVG-001 第 1 节第 3.3 条）。
            put_i32(out, shape->fill.gradient != nullptr ? 1 : 0);
            put_f32(out, shape->strokeWidth);
            size_t at = out.size();
            put_i32(out, 0);
            int32_t paths = 0;
            for (NSVGpath* path = shape->paths; path; path = path->next) {
                put_i32(out, path->npts);
                for (int i = 0; i < 2 * path->npts; ++i) {
                    put_f32(out, path->pts[i]);
                }
                paths++;
            }
            std::memcpy(out.data() + at, &paths, 4);
            count++;
        }
        std::memcpy(out.data(), &count, 4);
        nsvgDelete(svg_data);

        uint8_t* buffer = static_cast<uint8_t*>(std::malloc(out.size()));
        if (buffer == nullptr) {
            return 3;
        }
        std::memcpy(buffer, out.data(), out.size());
        *blob = buffer;
        *blob_len = static_cast<int64_t>(out.size());
        return 0;
    }
    catch (...)
    {
        return 3;
    }
}

SN_EXPORT const char* snsvg_version()
{
    // 与 scripts/build-native-svg.sh 的 ABI 印记、SlicerNet.Cli 的 SnSvgAbi 同一行。
    return "snsvg 1: nanosvg lix-3bd21e04";
}

SN_EXPORT void snsvg_free(void* p)
{
    std::free(p);
}
