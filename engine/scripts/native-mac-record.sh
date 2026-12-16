#!/usr/bin/env bash
# Mac 原生库构建记录（与 scripts/native-win-common.ps1 的 Write-NativeRecord 同格式）：由 build-native-*.sh 在末尾 source。
#   write_native_record <info-file> <output>...   —— 写 native/build/<rid>/<info-file>（提交号、编译器、SDK、各产物 SHA-256、ABI 印记），
#   并按目录里现有的 lib*.a / lib*.dylib 重写 SHA256SUMS。调用前须已设 $ROOT、$OUT、$NATIVE_ABI（与 <name>-abi.txt 同一行）。
write_native_record() {
  local info="$1"; shift
  {
    echo "commit: $(git -C "$ROOT" rev-parse HEAD 2>/dev/null || echo unknown)"
    echo "clang: $(clang++ --version | head -n 1)"
    echo "macos sdk: $(xcrun --show-sdk-version 2>/dev/null || echo unknown)"
    local o
    for o in "$@"; do echo "$(basename "$o") sha256: $(shasum -a 256 "$o" | cut -d' ' -f1)"; done
    echo "abi: $NATIVE_ABI"
  } > "$OUT/$info"
  (cd "$OUT" && shasum -a 256 lib*.dylib lib*.a > SHA256SUMS)
  cat "$OUT/$info"
}
