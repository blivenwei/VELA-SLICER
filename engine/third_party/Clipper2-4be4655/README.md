# Clipper2 C#，上游 main 4be4655（DEP-004；D-GEO-008 1.1；D-GEO-009）

- 来源：原作者仓库 https://github.com/AngusJohnson/Clipper2 （已归档），分支 `main`，提交 `4be4655694d7e15e76ac6bfe9024fa534eed3428`（2026-10-28，"Update README.md"），
  在最后一个发布 tag `Clipper2_2.0.1`（2025-12-19）之后、未发布到任何 NuGet 包；取自 `https://github.com/AngusJohnson/Clipper2/archive/4be4655694d7e15e76ac6bfe9024fa534eed3428.zip`。
  含提交 `4da1564fb`（2026-02-22，"Fixed a bug in ClipperBase::FixSelfIntersects (#1067)"），修正 1.5.4 / 2.0.0 的差集错误（D-GEO-008）。
- 用途（D-GEO-009，负责人 2026-11-17“留着以防万一”）：**缺省不用**。全部 Clipper2 运算走原生 `snclipper`（C++ 源码为 `third_party/Clipper2-PolyClipping-884ba82/`）；
  只有显式开关 `SLICERNET_GEO_NATIVE=0`（或 AppContext `SlicerNet.Geo.Native=false`）时，精确管线与库直调后端改用本目录的托管实现；另作测试对照。
  托管与原生不是同一份源码，结果不逐位相同（D-GEO-009 第 1.2 节）。
- 许可：Boost Software License 1.0（`LICENSE` 原文）。`csharp/Clipper2Lib/HashCode.cs` 另带 MIT（.NET Foundation）与 BSD-2-Clause（xxHash，Yann Collet）声明，二进制分发须保留。
- 内容：`CSharp/Clipper2Lib/` 下全部 `.cs` 与 `Clipper2.snk` → `csharp/Clipper2Lib/`（上游原样，`SHA256SUMS`）。`csharp/Clipper2Lib.csproj` 为自写工程文件（不在 `SHA256SUMS` 内），
  编译设置照上游：netstandard2.0、LangVersion 8、以上游 `Clipper2.snk` 签名，程序集 `Clipper2Lib, Version=2.0.0.0, PublicKeyToken=ddeb3f68c442d6e4`。
  由 `src/SlicerNet.Core` 以项目引用使用（PrivateAssets 含 compile）；`ClipperState` 的路径容器（`Paths64`、`PolyTree64`）在原生路径上也用它。
- 本目录的 C++ 部分（D-GEO-008 1.1）已由 PolyClipping 取代并删去。上游文件逐字节保存（`.gitattributes` 设 `-text`）。
