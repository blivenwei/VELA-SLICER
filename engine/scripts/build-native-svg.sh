#!/usr/bin/env bash
# 构建原生 SVG 解析垫片（DEP-021：nanosvg，Lix 3bd21e04 deps_src 副本；ADR-053）。产物放 native/build/<rid>/，库、ABI 印记、build-*.txt 与 SHA256SUMS 提交进 git（.gitignore 只放行这几类）。
#   用法：scripts/build-native-svg.sh [rid]   （现只支持 osx-arm64，缺省即此；win-x64 见 Windows构建准备.md）
# 先按 third_party/nanosvg/SHA256SUMS 核对源码未被改动，再用本机 clang++ 编出：
#   libsnsvg.a      —— NativeAOT 发布时 DirectPInvoke 静态链接；
#   libsnsvg.dylib  —— 非 AOT 的 C# 调用方（runtimes/<rid>/native/）。
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
RID="${1:-osx-arm64}"
SRC="$ROOT/third_party/nanosvg"
OUT="$ROOT/native/build/$RID"

case "$RID" in
  osx-arm64) ARCH=(-arch arm64 -mmacosx-version-min=12.0) ;;
  *) echo "unsupported rid: $RID (osx-arm64 first; Windows at the end of the project)" >&2; exit 2 ;;
esac

(cd "$SRC" && shasum -a 256 -c SHA256SUMS --quiet) || { echo "third_party/nanosvg does not match SHA256SUMS" >&2; exit 3; }

OBJ="$OUT/obj-svg"
mkdir -p "$OBJ"
rm -f "$OBJ"/*.o
# -ffp-contract=off：同 build-native-clipper.sh（arm64 clang 默认合成 FMA，跨平台舍入不一致；与原版 macOS 构建的差别见 D-SVG-001 K-SVG-06）。
# nanosvg.h 为上游原样，其告警不改源码处理（-w 只加在垫片这一个编译单元上，垫片自身代码量小）。
clang++ -std=c++17 -O2 -DNDEBUG -ffp-contract=off -fPIC -fvisibility=hidden "${ARCH[@]}" -I"$SRC" -w -c "$ROOT/native/snsvg/snsvg.cpp" -o "$OBJ/snsvg.o"

rm -f "$OUT/libsnsvg.a"
ar rcs "$OUT/libsnsvg.a" "$OBJ/snsvg.o"
clang++ "${ARCH[@]}" -dynamiclib -o "$OUT/libsnsvg.dylib" "$OBJ/snsvg.o" -install_name @rpath/libsnsvg.dylib \
  -Wl,-exported_symbol,_snsvg_parse -Wl,-exported_symbol,_snsvg_free -Wl,-exported_symbol,_snsvg_version
# ABI 印记：SlicerNet.Cli 的 NativeAOT 发布据此判断静态库是否为当前版本。
# 与 src/SlicerNet.Cli/SlicerNet.Cli.csproj 的 SnSvgAbi 同一行，垫片接口或库版本改变时一起改。
NATIVE_ABI="snsvg 1: nanosvg lix-3bd21e04"
printf '%s\n' "$NATIVE_ABI" > "$OUT/snsvg-abi.txt"
# 构建记录（提交号、编译器、产物 SHA-256），格式同 Windows 的 build-snsvg.txt。
source "$ROOT/scripts/native-mac-record.sh"
write_native_record build-snsvg.txt "$OUT/libsnsvg.a" "$OUT/libsnsvg.dylib"
echo "built $OUT/libsnsvg.a and $OUT/libsnsvg.dylib"
