# Clipper2 C++，PolyClipping 884ba82（DEP-017；ADR-047；D-GEO-009）

- 来源：PolyClipping/Clipper2（AngusJohnson/Clipper2 归档后的 C++ 接续维护，维护人 Seth Hillbrand）https://github.com/PolyClipping/Clipper2 ，
  分支 `main`，提交 `884ba821abc002d895ce72dcc21fe139c207229f`（2026-11-12，"Add Y-stripe point-in-polygon accelerator"）。
  按 D-GEO-009 第 2 节“实现时取最新 main 并钉住”：2026-11-17 重新拉取时 main 即此提交。取自
  `https://codeload.github.com/PolyClipping/Clipper2/zip/884ba821abc002d895ce72dcc21fe139c207229f`。
- 取用原因（负责人 2026-11-17，D-GEO-009 第 1 节）：全部 Clipper2 运算只走一套原生实现；本提交含
  `f97d65d`（循环拆分输入的无限递归 / 栈溢出）、`f774daf`（交点取整与稳定排序，MSVC / GCC / Clang 结果一致）、`872bfa0`（库算术不做 FP 收缩），
  以及上游 AngusJohnson main 的 `4da1564fb`（FixSelfIntersects #1067，D-GEO-008 的差集错误）。
- 许可：Boost Software License 1.0（`LICENSE` 原文，与 Clipper2 1.5.4 逐字节相同）。
- 内容（上游原样，不改动；`SHA256SUMS` 为各文件哈希，原生构建脚本核对后才编译）：`CPP/Clipper2Lib/include/clipper2/` 下除 `clipper.export.h` 以外的头文件 → `include/clipper2/`；
  `CPP/Clipper2Lib/src/` 下 `clipper.engine.cpp`、`clipper.offset.cpp`、`clipper.rectclip.cpp` → `src/`。无三角剖分。
- 编译要求（取自上游 `CPP/CMakeLists.txt` 与 `clipper.core.h`）：C++17；不做 FP 收缩（MSVC `/fp:precise`、不加 `/fp:contract` / `/fp:fast`；clang 由头文件 pragma；GCC `-ffp-contract=off`）；
  公开宏 `CLIPPER2_MAX_DECIMAL_PRECISION=8`；不定义 `CLIPPER2_HI_PRECISION`、`USINGZ`；上游对库用 `/W4 /WX`。见 `scripts/build-native-clipper.ps1` / `.sh`。
- 由 `native/snclipper/`（自写垫片）调用。上游版本串 `CLIPPER2_VERSION` 为 "2.0.1"（与 tag 2.0.1 分不出），垫片 `sn_version()` 返回 "2.0.1+pc884ba82"，
  `NativeClipper` 只接受这一串。
- 已知未关问题：上游 #15（近乎重合的边相接时孔洞树把一个多边形当作另一个的孔），见 D-GEO-009 第 7 节；`LibraryBackend` 计数报告，不纠正。
- 升级按 D-GEO-009 第 8 节的关口。本目录逐字节保存（`.gitattributes` 设 `-text`）。
