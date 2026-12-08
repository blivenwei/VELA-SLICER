# Clipper 6.4.2（Clipper1；DEP-018；ADR-049）

- 来源：原作者 Angus Johnson 在 SourceForge polyclipping 项目发布的 `clipper_ver6.4.2.zip`（https://sourceforge.net/projects/polyclipping/files/clipper_ver6.4.2.zip ，2017-02-27），压缩包 SHA-256 `a14320d82194807c4480ce59c98aa71cd4175a5156645c4e2b3edd330b930627`。
- 许可：Boost Software License 1.0（`License.txt` 原文）。
- 只取以下文件，**原样**，逐字节同发布包（保留 CRLF 与 BOM；`.gitattributes` 对本目录关闭换行转换），不改动；`SHA256SUMS` 为各文件哈希，生成与构建脚本核对后才读：
  - `cpp/clipper.cpp`、`cpp/clipper.hpp`（发布包 `cpp/`）
  - `csharp/clipper.cs`（发布包 `C#/clipper_library/clipper.cs`）
  - `License.txt`
- 不取自任何切片软件的仓库或内嵌副本。参照实现所带改动（PrusaSlicer）中影响输出的几项按行为说明自写成补丁（D-GEO-007 2.2），与本目录分开存放：
  - C#：`scripts/gen-clipper1.py` 读 `csharp/clipper.cs`，套用 `src/SlicerNet.Core/Geo/Region/Clipper/Clipper1/clipper1-cs.patch`，产出同目录 `Clipper1.g.cs`（`--check` 校验最新）。
  - C++：原生后端（ADR-049 第 3 步）由构建脚本套用自写补丁后编译。
