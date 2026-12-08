# Vela Slicer.NET

[English](README.md) | 简体中文

Vela Slicer.NET 是面向 Snapmaker U1 多头 FDM 3D 打印机的切片软件。桌面程序用 C#（.NET 10、Avalonia）编写；切片引擎 SliceCore 也是 .NET 实现，用来取代 C++ 的 libslic3r。

本软件是 OrcaSlicer、Bambu Studio 和 PrusaSlicer（均为 AGPL-3.0）的衍生作品，部分算法、界面、打印机预设和资源移植自它们，原作者的版权与署名予以保留。本仓库按 GNU Affero General Public License v3.0 发布，全文见 [LICENSE](LICENSE)；第三方组件的许可证放在各自目录中（`engine/third_party/`、`app/third_party/plugin-runtime/`、`app/src/Vela.Desktop/Assets/Fonts/OFL.txt`、`app/src/Vela.Desktop/Assets/HandyModels/NOTICE.txt`）。

## 目录

| 目录 | 内容 |
| --- | --- |
| `app/` | 桌面程序（`Vela.Desktop`）及其依赖的工程、命令行 `slicer-cli`、内置插件与插件用的 Python 运行时、打印机预设与资源（`app/resources/`）、打印机校准表（`app/contracts/`） |
| `engine/` | 切片引擎：`SlicerNet.Core`（引擎库）、`SlicerNet.Cli`（引擎命令行 `slicecore`）、引擎用到的数据和第三方代码 |
| `engine/native/` | 引擎用的原生库（几何裁剪、网格布尔、Draco 解码、SVG 解析）。Windows x64 的 DLL 已预先编译好并随仓库提供，构建时直接复制，不需要 C++ 编译器；源码与编译脚本也在仓库中（`engine/native/`、`engine/third_party/`、`engine/scripts/build-native-*.ps1`），来源提交见 `engine/native/build/win-x64/PROVENANCE.txt` |
| `bundle/` | 把编译结果组装成可直接运行的目录 |

## 环境要求

- Windows 10 / 11 x64
- .NET SDK 10.0.114 或更高的 10.0.1xx 补丁版本（见 `global.json`）
- 首次还原需要能访问 nuget.org
- 不需要 Visual Studio，也不需要 C++ 工具链
- 运行时还需要 Microsoft Visual C++ 2015-2022 可再发行组件（x64）和 Microsoft Edge WebView2 运行时（多数 Windows 电脑已自带）

## 打开与构建

用 Visual Studio 2026 或支持 .NET 10 的 JetBrains Rider 打开 `Vela.sln`，或在命令行中：

```
dotnet build Vela.sln -c Release
```

构建完成后，可运行的程序在 `out\Vela-Slicer.NET\`：

- `Vela.cmd`：启动程序（使用同目录下的切片引擎和预设，用户数据保存在同目录的 `user-data\`；设置环境变量 `VELA_DATA_DIR` 可改到别处）
- `Vela.Desktop.exe`：桌面程序本体（请通过 `Vela.cmd` 启动）
- `slicer-cli.exe`：命令行，可驱动正在运行的程序
- `slicecore\slicecore.exe`：切片引擎命令行

## 运行

双击 `out\Vela-Slicer.NET\Vela.cmd`。运行需要 .NET 10 运行时（安装 .NET SDK 时已包含）。
