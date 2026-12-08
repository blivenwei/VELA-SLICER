# 来源记录：Boost.Polygon Voronoi 1.92.0 及其 Boost 头文件依赖

依据：项目说明书 2.3（宽松许可源码的获取与存放、传递依赖）；ADR-003 v0.3 第 4 节与 W0；Q-0003 第 4 节；Q-0005 3-8。依赖许可清单编号 **DEP-015**。

| 项 | 内容 |
|---|---|
| 库 | Boost.Polygon（只使用其中的 Voronoi 部分）及其所需的 Boost.Config 头文件 |
| Boost 版本 | **1.92.0**（发布标签 `boost-1.92.0`；超级仓库标签提交日期 2026-08-05） |
| 许可 | Boost Software License 1.0（本目录 `LICENSE_1_0.txt`，取自超级仓库同一标签的 `LICENSE_1_0.txt`，SHA-256 `c9bff75738922193e67fa726fa225535870d2aa1059f91452c411736284ad566`）。本目录全部 Boost 头文件的文件头均为 Boost-1.0 声明 |
| 下载日期 | 2026-10-14 |
| 下载人 | 开发侧（Claude Code，claude-opus-5-5 会话，分支 m1/voronoi-w0） |
| 获取方式 | `git clone --depth 1 --branch boost-1.92.0` 官方仓库；再用超级仓库同一标签下 `libs/<库>` 子模块指针核对提交号（两者一致） |
| 是否修改 | **未修改**。每个文件与上游标签逐字节相同（`cmp` 核对）；只按 Boost 发布包的布局放在 `boost/` 下 |
| 用途 | (1) `tests/oracles/voronoi/` 预言机的编译依赖（测试用，不进入发布产物）；(2) 日后 C# 移植的阅读来源（移植待 D-GEO-003 批准） |
| 引用范围 | 不被 `src/`、`tools/` 下任何工程引用；不进入发布产物 |

## 仓库与提交

| 仓库 | 标签 | 提交号（标签所指） | 提交日期 | 超级仓库 `libs/` 指针 |
|---|---|---|---|---|
| https://github.com/boostorg/boost （超级仓库，只取 `LICENSE_1_0.txt` 与子模块指针） | `boost-1.92.0` | `afdfa32505af73e3d208144b3f623f0096cb62b6` | 2026-08-05 | — |
| https://github.com/boostorg/polygon | `boost-1.92.0`（轻量标签） | `8ba35b57c1436c4b36f7544aadd78c2b24acc7db` | 2021-06-10 | `libs/polygon` = 同一提交 |
| https://github.com/boostorg/config | `boost-1.92.0`（轻量标签） | `115e718e0fd72329e69fc776dac99811385d6f77` | 2026-04-23 | `libs/config` = 同一提交 |

只从 boostorg 官方组织获取，未使用任何其他来源的副本。

## 文件数与大小

| 部分 | 文件数 | 字节 |
|---|---|---|
| boostorg/polygon：`include/boost/polygon/` 整个目录 | 63 | 1 369 421 |
| boostorg/config：预言机实际包含的头文件 | 14 | 124 154 |
| boostorg/config：MSVC 编译 snvoronoi 补入的头文件（2026-11-08） | 4 | 27 991 |
| `LICENSE_1_0.txt` | 1 | 1 338 |
| **合计（不含本文件）** | **82** | **1 522 904**（约 1.45 MiB） |

最大的单个文件为 `boost/polygon/detail/scan_arbitrary.hpp`（144 925 字节），全部远小于 10 MB；不使用 Git LFS。

完整性核对（在本目录下执行，结果应为 `348aa3803386f70f0ead6edce407c4638a3954eb9be7f449f9eae1d5861cf226`；2026-11-08 补入 MSVC 头文件之前的 78 个文件为 `3620d5b2de43f7717e376c013905453f2250ad4133a0ac9f3adebe8a3e1ee0dd`；Git Bash 的 `sha256sum` 行内带 `*`，先 `sed 's/ \*/  /'` 再求总哈希）：

```sh
find . -type f ! -name SOURCE.md | LC_ALL=C sort | xargs shasum -a 256 | shasum -a 256
```

## 依赖的确定方法与每个文件的理由

预言机只包含 `boost/polygon/voronoi_builder.hpp` 与 `boost/polygon/voronoi_diagram.hpp`（不经过 `voronoi.hpp`，后者为便捷封装，会额外引入 Polygon 的几何概念层及 Boost.MPL、Boost.TypeTraits、Boost.Utility 等多个库）。

依赖集合用编译器实测：

```sh
clang++ -std=c++17 -M -I third_party/boost-polygon-1.92.0 tests/oracles/voronoi/voronoi_oracle.cpp
```

编译器为 Apple clang 13.1.6（clang-1316.0.21.2.5），macOS arm64，libc++。注意：`-MM` 会漏掉 2 个文件——`boost/config/detail/suffix.hpp` 以 `#pragma GCC system_header` 把自己标为系统头，它再包含的 `helper_macros.hpp`、`cxx_composite.hpp` 因此不出现在 `-MM` 的结果中；所以用 `-M` 并只保留 Boost 路径。实测结果为 21 个 Boost 头文件：7 个 Polygon Voronoi 头文件 + 14 个 Config 头文件，全部解析到本目录，没有用到系统中的其他 Boost。

**boostorg/polygon**（被移植与被调用的库本身）。整个 `include/boost/polygon/` 目录原样保存（63 个），预言机实际编译的是其中 7 个：

- `voronoi_builder.hpp`：构造器（扫描线算法），预言机调用的公开接口。
- `voronoi_diagram.hpp`：输出的半边结构，预言机遍历的公开接口。
- `voronoi_geometry_type.hpp`：`SourceCategory` 等类别定义。
- `detail/voronoi_ctypes.hpp`：坐标类型、扩展指数浮点、定宽大整数等数值类型。
- `detail/voronoi_predicates.hpp`：全部几何谓词与圆事件构造。
- `detail/voronoi_robust_fpt.hpp`：带误差界的浮点与平方根表达式求值。
- `detail/voronoi_structures.hpp`：站点事件、圆事件、扫描线节点等内部结构。

其余 56 个 Polygon 头文件（多边形集合、布尔运算等）不被预言机使用，也不在移植范围内；保留它们是为了让库目录与上游一致、便于核对。它们需要 Boost.MPL 等其他库，**在本目录中不能单独编译**，这是有意的：本目录只收录 Voronoi 用到的依赖。

**boostorg/config**（传递依赖，说明书 2.3 末条；14 个）。包含链为 `voronoi_ctypes.hpp → boost/cstdint.hpp → boost/config.hpp → …`：

| 文件 | 为什么需要 |
|---|---|
| `boost/cstdint.hpp` | `voronoi_ctypes.hpp` 直接包含，提供 `boost::int32_t`、`boost::int64_t`、`boost::uint32_t`、`boost::uint64_t`（Voronoi 的坐标与大整数肢类型） |
| `boost/config.hpp` | `cstdint.hpp` 包含；Boost 配置的总入口 |
| `boost/config/user.hpp` | `config.hpp` 包含；用户配置钩子（上游为全注释的空模板） |
| `boost/config/detail/select_compiler_config.hpp` | `config.hpp` 包含；按编译器选择配置 |
| `boost/config/compiler/clang.hpp` | 由上一项选中（clang） |
| `boost/config/compiler/clang_version.hpp` | `clang.hpp` 包含；Apple clang 版本映射 |
| `boost/config/detail/select_stdlib_config.hpp` | `config.hpp` 包含；按标准库选择配置 |
| `boost/config/stdlib/libcpp.hpp` | 由上一项选中（libc++） |
| `boost/config/detail/select_platform_config.hpp` | `config.hpp` 包含；按平台选择配置 |
| `boost/config/platform/macos.hpp` | 由上一项选中（macOS） |
| `boost/config/detail/posix_features.hpp` | `macos.hpp` 包含；POSIX 特性探测 |
| `boost/config/detail/suffix.hpp` | `config.hpp` 包含；在上述配置之后补全默认宏 |
| `boost/config/helper_macros.hpp` | `suffix.hpp` 包含；`BOOST_STRINGIZE`、`BOOST_JOIN` |
| `boost/config/detail/cxx_composite.hpp` | `suffix.hpp` 包含；C++ 标准版本的组合特性宏 |

只收录了 clang + libc++ + macOS 这一组配置。若日后要在其他平台（例如 Windows/MSVC 或 Linux/GCC）编译预言机，须从同一标签补入对应的 `compiler/`、`stdlib/`、`platform/` 头文件，并更新本记录。

**MSVC（2026-11-08 补入）**：Windows 上 `scripts/build-native-clipper.ps1` 编 `native/snclipper/snvoronoi.cpp`（经 `boost/polygon/voronoi.hpp`）。用 `cl /showIncludes`（MSVC 19.42.34436，VS 2022 v143，Windows SDK 10.0.22621.0）实测，比 clang 多需 4 个 Config 头文件，取自 boostorg/config 同一标签 `boost-1.92.0`（提交 `115e718e0fd72329e69fc776dac99811385d6f77`）的 git blob，逐字节未改（LF，未经 autocrlf 转换）：

| 文件 | 为什么需要 |
|---|---|
| `boost/config/compiler/visualc.hpp` | `select_compiler_config.hpp` 在 MSVC 下选中 |
| `boost/config/pragma_message.hpp` | `visualc.hpp` 包含 |
| `boost/config/stdlib/dinkumware.hpp` | `select_stdlib_config.hpp` 在 MSVC 标准库下选中 |
| `boost/config/platform/win32.hpp` | `select_platform_config.hpp` 在 Windows 下选中 |

四个文件的文件头均为 Boost-1.0 声明。

## 预言机的编译器与选项

`tests/oracles/voronoi/build.sh`：`clang++ -O2 -std=c++17 -ffp-contract=off -Wall -Wextra -pedantic -I third_party/boost-polygon-1.92.0`，不用 `-ffast-math`（ADR-003 第 4 节）。生成样例黄金文件所用的编译器：Apple clang 13.1.6（clang-1316.0.21.2.5），macOS arm64。

## 修订记录

| 日期 | 内容 |
|---|---|
| 2026-10-14 | 初版（W0）：Boost 1.92.0，polygon 63 个头文件 + config 14 个头文件 + 许可文本 |
| 2026-11-08 | Windows：补入 MSVC 所需的 4 个 boostorg/config 头文件（同一标签），合计 82 个文件，完整性哈希更新 |
