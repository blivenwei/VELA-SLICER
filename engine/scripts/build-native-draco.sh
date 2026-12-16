#!/usr/bin/env bash
# 构建原生 Draco 解码垫片（DEP-020：draco 1.5.7，上游标签压缩包；ADR-052）。产物放 native/build/<rid>/，库、ABI 印记、build-*.txt 与 SHA256SUMS 提交进 git（.gitignore 只放行这几类）。
#   用法：scripts/build-native-draco.sh [rid]   （现只支持 osx-arm64，缺省即此；win-x64 见 Windows构建准备.md）
# 先按 third_party/draco-1.5.7/SHA256SUMS 核对源码未被改动，再用本机 clang++ 编出：
#   libsndraco.a      —— NativeAOT 发布时 DirectPInvoke 静态链接；
#   libsndraco.dylib  —— 非 AOT 的 C# 调用方（runtimes/<rid>/native/）。
# 特性宏取 native/sndraco/draco/draco_features.h（上游 CMake 缺省选项，同 Lix / Orca deps 构建）。
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
RID="${1:-osx-arm64}"
SRC="$ROOT/third_party/draco-1.5.7"
OUT="$ROOT/native/build/$RID"

case "$RID" in
  osx-arm64) ARCH=(-arch arm64 -mmacosx-version-min=12.0) ;;
  *) echo "unsupported rid: $RID (osx-arm64 first; Windows at the end of the project)" >&2; exit 2 ;;
esac

(cd "$SRC" && shasum -a 256 -c SHA256SUMS --quiet) || { echo "third_party/draco-1.5.7 does not match SHA256SUMS" >&2; exit 3; }

OBJ="$OUT/obj-draco"
mkdir -p "$OBJ"
rm -f "$OBJ"/*.o
# -ffp-contract=off：同 build-native-clipper.sh（arm64 clang 默认合成 FMA，跨平台舍入不一致）。
CXXFLAGS=(-std=c++17 -O2 -DNDEBUG -ffp-contract=off -fPIC -fvisibility=hidden "${ARCH[@]}" -I"$ROOT/native/sndraco" -I"$SRC/src")
while IFS= read -r f; do
  o="$OBJ/$(printf '%s' "${f#src/draco/}" | tr '/' '_')"
  clang++ "${CXXFLAGS[@]}" -w -c "$SRC/$f" -o "${o%.cc}.o"
done < <(cd "$SRC" && find src -name '*.cc' | LC_ALL=C sort)
clang++ "${CXXFLAGS[@]}" -Wall -Wextra -c "$ROOT/native/sndraco/sndraco.cpp" -o "$OBJ/sndraco.o"

# 垫片的导出符号需要可见（-fvisibility=hidden 只隐藏库内部符号；动态库只导出 _sndraco_*）。
rm -f "$OUT/libsndraco.a"
ar rcs "$OUT/libsndraco.a" "$OBJ"/*.o
clang++ "${ARCH[@]}" -dynamiclib -o "$OUT/libsndraco.dylib" "$OBJ"/*.o -install_name @rpath/libsndraco.dylib \
  -Wl,-exported_symbol,_sndraco_decode -Wl,-exported_symbol,_sndraco_free -Wl,-exported_symbol,_sndraco_version
# ABI 印记：SlicerNet.Cli 的 NativeAOT 发布据此判断静态库是否为当前版本。
# 与 src/SlicerNet.Cli/SlicerNet.Cli.csproj 的 SnDracoAbi 同一行，垫片接口或库版本改变时一起改。
NATIVE_ABI="sndraco 1: draco 1.5.7"
printf '%s\n' "$NATIVE_ABI" > "$OUT/sndraco-abi.txt"
# 构建记录（提交号、编译器、产物 SHA-256），格式同 Windows 的 build-sndraco.txt。
source "$ROOT/scripts/native-mac-record.sh"
write_native_record build-sndraco.txt "$OUT/libsndraco.a" "$OUT/libsndraco.dylib"
echo "built $OUT/libsndraco.a and $OUT/libsndraco.dylib"
