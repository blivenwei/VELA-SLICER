# draco 1.5.7（DEP-020）

- 来源：上游 google/draco 标签 `1.5.7` 的压缩包 `https://github.com/google/draco/archive/refs/tags/1.5.7.zip`，SHA-256 `27b72ba2d5ff3d0a9814ad40d4cb88f8dc89a35491c0866d952473f8f9416b77`，与 Lix（Snapmaker Orca）3bd21e04、OrcaSlicer 的 `deps/Draco/Draco.cmake` 所记相同（2026-11-02 下载核对后解到空目录）。
- 许可：Apache-2.0（`LICENSE` 原文）。
- 只取解码所需的文件：上游 `CMakeLists.txt` 中 `draco_decoder` 目标所列各源组（去掉 JS 胶水）加上它们经 `clang++ -M` 实测引用到的头文件，共 206 个，另带 `LICENSE`、`AUTHORS`、`README.md`；**原样**（均为 LF、无 BOM），不改动。`SHA256SUMS` 为各文件哈希（不含本文件），构建脚本核对后才编译。不取 `CMakeLists.txt`、`cmake/`、编码器、读写器（`io/`）、工具与测试。
- 上游由 CMake 生成的 `draco/draco_features.h` 不在此目录：按 CMake 缺省选项手写在 `native/sndraco/draco/draco_features.h`（D-DRC-001 第 1 节第 7 条）。
- 由 `native/sndraco/`（垫片）调用，构建见 `scripts/build-native-draco.ps1`（Windows；macOS 用同名 `.sh`，不随开源快照发布）。
