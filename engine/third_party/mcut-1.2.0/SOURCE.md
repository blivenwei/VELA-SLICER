# mcut 1.2.0（DEP-019）

- 来源：Lix（Snapmaker Orca）提交 3bd21e04 的 `deps_src/mcut/` 副本（Lix 所带 mcut 1.2.0，作者 Floyd M. Chitalu）。与 Snapmaker-Orca、U1TCO RC1 源码中的副本逐字节相同；与 OrcaSlicer 当前副本只差 `include/mcut/internal/tpool.h` 一行（第 194 行 `data_cond.notify_one();`，OrcaSlicer 为 `disrupt_wait_for_data();`）。与上游 cutdigital/mcut 1.2.0 是否有差异无法从文件判断，按"Lix deps_src 副本"记录。
- 许可：GPL-3.0-or-later（`LICENSE.txt`、`LICENSE.GPL.txt` 原文）；`include/mcut/internal/cdt/LICENSE.txt` 为 CDT 部分的 MPL-2.0。
- 只取 `source/`、`include/`、`LICENSE.txt`、`LICENSE.GPL.txt`、`README.md`，**原样**（均为 LF、无 BOM），不改动；`SHA256SUMS` 为各文件哈希（不含本文件），构建脚本核对后才编译。不取 `CMakeLists.txt`、`cmake/`。
- 由 `native/snmcut/`（垫片）调用，构建见 `scripts/build-native-mcut.ps1`（Windows；macOS 用同名 `.sh`，不随开源快照发布）。
