# nanosvg（DEP-021）

- 来源：Lix（Snapmaker Orca）`3bd21e04` 的 `deps_src/nanosvg/`（其 `README.txt` 记上游为 SoftFever/nanosvg，即 OrcaSlicer 维护的 memononen/nanosvg 分支）。只取 `nanosvg.h` 与 `README.txt`，**原样**（逐字节相同，不改动）；不取 `nanosvgrast.h`、`CMakeLists.txt`。
- 许可：zlib（`nanosvg.h` 文件头原文；文件头另记 Anti-Grain Geometry 2.4 SVG 示例与 canvg 的出处）。
- `SHA256SUMS` 为两个文件的哈希（不含本文件），构建脚本核对后才编译。
- 实现宏与原版相同：只定义 `NANOSVG_IMPLEMENTATION`（原版在 `src/slic3r/GUI/BitmapCache.cpp` 中定义），不定义 `NANOSVG_ALL_COLOR_KEYWORDS`。
- 由 `native/snsvg/`（垫片）调用，构建见 `scripts/build-native-svg.ps1`（Windows；macOS 用同名 `.sh`，不随开源快照发布）。
