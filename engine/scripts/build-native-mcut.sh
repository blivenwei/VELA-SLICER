#!/usr/bin/env bash
# 构建原生 mcut 垫片（DEP-019：mcut 1.2.0，Lix deps_src 副本）。产物放 native/build/<rid>/，库、ABI 印记、build-*.txt 与 SHA256SUMS 提交进 git（.gitignore 只放行这几类）。
#   用法：scripts/build-native-mcut.sh [rid]   （现只支持 osx-arm64，缺省即此）
# 先按 third_party/mcut-1.2.0/SHA256SUMS 核对源码未被改动，再用本机 clang++ 编出：
#   libsnmcut.a      —— NativeAOT 发布时 DirectPInvoke 静态链接；
#   libsnmcut.dylib  —— 非 AOT 的 C# 调用方（runtimes/<rid>/native/）。
# 预处理宏同 Lix 的 mcut CMakeLists 静态库构建（MCUT_BUILD_AS_SHARED_LIB=OFF，MCUT_BUILD_WITH_COMPUTE_HELPER_THREADPOOL=ON）：
# 只有 MCUT_WITH_COMPUTE_HELPER_THREADPOOL=1；不定义 MCUT_SHARED_LIB / MCUT_EXPORT_SHARED_LIB_SYMBOLS（仅共享库用）。
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
RID="${1:-osx-arm64}"
SRC="$ROOT/third_party/mcut-1.2.0"
OUT="$ROOT/native/build/$RID"

case "$RID" in
  osx-arm64) ARCH=(-arch arm64 -mmacosx-version-min=12.0) ;;
  *) echo "unsupported rid: $RID (osx-arm64 first; Windows at the end of the project)" >&2; exit 2 ;;
esac

(cd "$SRC" && shasum -a 256 -c SHA256SUMS --quiet) || { echo "third_party/mcut-1.2.0 does not match SHA256SUMS" >&2; exit 3; }

OBJ="$OUT/obj-mcut"
mkdir -p "$OBJ"
rm -f "$OBJ"/*.o
# -ffp-contract=off：同 build-native-clipper.sh（arm64 clang 默认合成 FMA，跨平台舍入不一致）。
DEFS=(-DNDEBUG -DMCUT_WITH_COMPUTE_HELPER_THREADPOOL=1)
# snmcut_stdio.h：mcut 的 printf 改写到 stderr（Worker 的 stdout 只走协议）。只加在 mcut 源码上，垫片本身不用。
COMMON=(-O2 -ffp-contract=off -fPIC -fvisibility=hidden "${ARCH[@]}" "${DEFS[@]}" -I"$SRC/include")
REDIR=(-include "$ROOT/native/snmcut/snmcut_stdio.h")
CXXFLAGS=(-std=c++17 "${COMMON[@]}")
for f in mcut kernel hmesh math bvh frontend preproc; do
  clang++ "${CXXFLAGS[@]}" "${REDIR[@]}" -w -c "$SRC/source/$f.cpp" -o "$OBJ/$f.o"
done
clang -x c "${COMMON[@]}" "${REDIR[@]}" -w -c "$SRC/source/shewchuk.c" -o "$OBJ/shewchuk.o"
clang++ "${CXXFLAGS[@]}" -Wall -Wextra -c "$ROOT/native/snmcut/snmcut.cpp" -o "$OBJ/snmcut.o"

# 垫片的导出符号需要可见（-fvisibility=hidden 只隐藏库内部符号；动态库只导出 _snm_*）。
rm -f "$OUT/libsnmcut.a"
ar rcs "$OUT/libsnmcut.a" "$OBJ"/*.o
clang++ "${ARCH[@]}" -dynamiclib -o "$OUT/libsnmcut.dylib" "$OBJ"/*.o -install_name @rpath/libsnmcut.dylib \
  -Wl,-exported_symbol,_snm_boolean_single -Wl,-exported_symbol,_snm_free -Wl,-exported_symbol,_snm_version \
  -Wl,-exported_symbol,_snm_seam_corefine -Wl,-exported_symbol,_snm_clip_fragments -Wl,-exported_symbol,_snm_result_field -Wl,-exported_symbol,_snm_result_free
# ABI 印记：SlicerNet.Cli 的 NativeAOT 发布据此判断静态库是否为当前版本。
# 与 src/SlicerNet.Cli/SlicerNet.Cli.csproj 的 SnMcutAbi 同一行，垫片接口或库版本改变时一起改。
NATIVE_ABI="snmcut 2: mcut 1.2.0"
printf '%s\n' "$NATIVE_ABI" > "$OUT/snmcut-abi.txt"
# 构建记录（提交号、编译器、产物 SHA-256），格式同 Windows 的 build-snmcut.txt。
source "$ROOT/scripts/native-mac-record.sh"
write_native_record build-snmcut.txt "$OUT/libsnmcut.a" "$OUT/libsnmcut.dylib"
echo "built $OUT/libsnmcut.a and $OUT/libsnmcut.dylib"
