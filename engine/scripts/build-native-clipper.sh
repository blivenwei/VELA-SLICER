#!/usr/bin/env bash
# 构建原生 Clipper 垫片（ADR-047；DEP-017。ADR-049 第 3 步加 Clipper1：DEP-018 + 自写补丁。ADR-054加 Boost.Polygon 线段 Voronoi：DEP-015）。产物放 native/build/<rid>/，库、ABI 印记、build-*.txt 与 SHA256SUMS 提交进 git（.gitignore 只放行这几类）。
#   用法：scripts/build-native-clipper.sh [rid]   （现只支持 osx-arm64，缺省即此）
# 先按 third_party/Clipper2-PolyClipping-884ba82/SHA256SUMS、third_party/Clipper1-6.4.2/SHA256SUMS 核对源码未被改动；
# Clipper1 的 C++ 源码去掉 CR 后复制到 native/build/<rid>/clipper1-src/，套用 native/snclipper/clipper1.patch（仓库内不存改过的全文）；
# 再用本机 clang++ 编出：
#   libsnclipper.a      —— NativeAOT 发布时 DirectPInvoke 静态链接；
#   libsnclipper.dylib  —— 非 AOT 的 C# 调用方（runtimes/<rid>/native/）。
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
RID="${1:-osx-arm64}"
SRC="$ROOT/third_party/Clipper2-PolyClipping-884ba82"
OUT="$ROOT/native/build/$RID"

case "$RID" in
  osx-arm64) ARCH=(-arch arm64 -mmacosx-version-min=12.0) ;;
  *) echo "unsupported rid: $RID (ADR-047: osx-arm64 first)" >&2; exit 2 ;;
esac

(cd "$SRC" && shasum -a 256 -c SHA256SUMS --quiet) || { echo "third_party/Clipper2-PolyClipping-884ba82 does not match SHA256SUMS" >&2; exit 3; }
SRC1="$ROOT/third_party/Clipper1-6.4.2"
(cd "$SRC1" && shasum -a 256 -c SHA256SUMS --quiet) || { echo "third_party/Clipper1-6.4.2 does not match SHA256SUMS" >&2; exit 3; }
C1="$OUT/clipper1-src"
rm -rf "$C1"; mkdir -p "$C1"
for f in clipper.cpp clipper.hpp; do LC_ALL=C tr -d '\r' < "$SRC1/cpp/$f" > "$C1/$f"; done
(cd "$ROOT" && git apply -p1 --directory="${C1#"$ROOT"/}" native/snclipper/clipper1.patch) || { echo "native/snclipper/clipper1.patch does not apply" >&2; exit 4; }

mkdir -p "$OUT/obj"
# -ffp-contract=off：arm64 上 clang 默认把乘加合成 FMA，舍入与 Windows MSVC /fp:precise 不同，G-code 会跨平台不一致（2026-10-26 win-x64 验收时发现）。
# Clipper2（PolyClipping，D-GEO-009 第 4 节，取自其 CPP/CMakeLists.txt）：C++17、CLIPPER2_MAX_DECIMAL_PRECISION=8、不定义 HI_PRECISION / USINGZ；
# clang 由头文件 pragma 关 FP 收缩，-ffp-contract=off 保留；库源文件照上游 -Wall -Wextra -Wpedantic -Werror。
CXXFLAGS=(-std=c++17 -O2 -DNDEBUG -ffp-contract=off -fPIC -fvisibility=hidden "${ARCH[@]}" -DCLIPPER2_MAX_DECIMAL_PRECISION=8 -I"$SRC/include")
rm -f "$OUT"/obj/*.o
for f in "$SRC/src/clipper.engine.cpp" "$SRC/src/clipper.offset.cpp" "$SRC/src/clipper.rectclip.cpp"; do
  clang++ "${CXXFLAGS[@]}" -Wall -Wextra -Wpedantic -Werror -c "$f" -o "$OUT/obj/$(basename "${f%.cpp}").o"
done
clang++ "${CXXFLAGS[@]}" -c "$ROOT/native/snclipper/snclipper.cpp" -o "$OUT/obj/snclipper.o"
# Clipper1（命名空间 ClipperLib，与 Clipper2Lib 不冲突）；目标文件名加前缀，免与 Clipper2 的同名。
CXXFLAGS1=(-std=c++17 -O2 -DNDEBUG -ffp-contract=off -fPIC -fvisibility=hidden "${ARCH[@]}" -I"$C1")
clang++ "${CXXFLAGS1[@]}" -c "$C1/clipper.cpp" -o "$OUT/obj/c1_clipper.o"
clang++ "${CXXFLAGS1[@]}" -c "$ROOT/native/snclipper/snclipper1.cpp" -o "$OUT/obj/snclipper1.o"
# Boost.Polygon 线段 Voronoi（DEP-015，头文件库）：原版 VoronoiDiagram 所用的同一构造器；sn_voronoi_repaired 另含原版的检出与旋转修复（ADR-054 第 7 条，不引入 CGAL）。
CXXFLAGSV=(-std=c++17 -O2 -DNDEBUG -ffp-contract=off -fPIC -fvisibility=hidden "${ARCH[@]}" -I"$ROOT/third_party/boost-polygon-1.92.0")
clang++ "${CXXFLAGSV[@]}" -c "$ROOT/native/snclipper/snvoronoi.cpp" -o "$OUT/obj/snvoronoi.o"

# 垫片的导出符号需要可见（-fvisibility=hidden 只隐藏库内部符号）。
rm -f "$OUT/libsnclipper.a"
ar rcs "$OUT/libsnclipper.a" "$OUT"/obj/*.o
clang++ "${ARCH[@]}" -dynamiclib -o "$OUT/libsnclipper.dylib" "$OUT"/obj/*.o -install_name @rpath/libsnclipper.dylib \
  -Wl,-exported_symbol,_sn_boolean_tree -Wl,-exported_symbol,_sn_boolean_paths -Wl,-exported_symbol,_sn_offset_tree -Wl,-exported_symbol,_sn_clip_open \
  -Wl,-exported_symbol,_sn_free -Wl,-exported_symbol,_sn_version \
  -Wl,-exported_symbol,_sn1_offset -Wl,-exported_symbol,_sn1_execute -Wl,-exported_symbol,_sn1_version \
  -Wl,-exported_symbol,_sn_voronoi -Wl,-exported_symbol,_sn_voronoi_repaired -Wl,-exported_symbol,_sn_voronoi_version
# ABI 印记：SlicerNet.Cli 的 NativeAOT 发布据此判断静态库是否为当前版本（缺 Clipper1 sn1_* 的旧库不链接，报错提示重编）。
# 与 src/SlicerNet.Cli/SlicerNet.Cli.csproj 的 SnClipperAbi、build-native-clipper.ps1 同一行，垫片接口或库版本改变时三处一起改。
NATIVE_ABI="snclipper 5: clipper2 2.0.1+pc884ba82; clipper1 6.4.2+sn1; voronoi boost.polygon 1.92.0+repair"
printf '%s\n' "$NATIVE_ABI" > "$OUT/snclipper-abi.txt"
# 构建记录（提交号、编译器、产物 SHA-256），格式同 Windows 的 build-native.txt。
source "$ROOT/scripts/native-mac-record.sh"
write_native_record build-native.txt "$OUT/libsnclipper.a" "$OUT/libsnclipper.dylib"
echo "built $OUT/libsnclipper.a and $OUT/libsnclipper.dylib"
