# Vela Slicer.NET

[English](README.md) | 简体中文

Vela Slicer.NET 是面向 Snapmaker U1 多头 FDM 3D 打印机的切片软件。桌面程序用 C#（.NET 10、Avalonia）编写；切片引擎 SliceCore 也是 .NET 实现，用来取代 C++ 的 libslic3r。

本软件是 OrcaSlicer、Snapmaker Orca、Bambu Studio、PrusaSlicer 和 Slic3r（均为 AGPL-3.0）的衍生作品，部分算法、界面、打印机预设和资源移植自它们，原作者的版权与署名予以保留。本仓库按 GNU Affero General Public License v3.0 发布，全文见 [LICENSE](LICENSE)；第三方组件的许可证放在各自目录中（`engine/third_party/`、`app/third_party/plugin-runtime/`、`app/src/Vela.Desktop/Assets/Fonts/*-OFL.txt`、`app/src/Vela.Desktop/Assets/HandyModels/NOTICE.txt`）。构建输出和两个发布包都带 `LICENSE.txt`、`THIRD-PARTY-NOTICES.txt` 和 `licenses\` 文件夹，含所有随附组件的许可证（由 `packaging/collect-licenses.ps1` 根据 NuGet 包信息和上述目录生成）。

## 目录

| 目录 | 内容 |
| --- | --- |
| `app/` | 桌面程序（`Vela.Desktop`）及其依赖的工程、命令行 `slicer-cli`、内置插件与插件用的 Python 运行时、打印机预设与资源（`app/resources/`）、打印机校准表（`app/contracts/`） |
| `engine/` | 切片引擎：`SlicerNet.Core`（引擎库）、`SlicerNet.Cli`（引擎命令行 `slicecore`）、引擎用到的数据和第三方代码 |
| `engine/native/` | 引擎用的原生库（几何裁剪、网格布尔、Draco 解码、SVG 解析）。Windows x64 的 DLL 已预先编译好并随仓库提供，构建时直接复制，不需要 C++ 编译器；源码与编译脚本也在仓库中（`engine/native/`、`engine/third_party/`、`engine/scripts/build-native-*.ps1`），来源提交见 `engine/native/build/win-x64/PROVENANCE.txt`。DLL 旁的 `.lib` 只在引擎用 NativeAOT 发布时用到，普通构建和发布包都不用、也不带 |
| `bundle/` | 把编译结果组装成可直接运行的目录 |
| `packaging/` | 生成 Windows 发布包：绿色版压缩包和安装程序 |

## 环境要求

- Windows 10 / 11 x64
- .NET SDK 10.0.114 或更高的 10.0.1xx 补丁版本（见 `global.json`）
- 首次还原需要能访问 nuget.org
- 不需要 Visual Studio，也不需要 C++ 工具链
- 运行构建输出还需要 Microsoft Visual C++ 2015-2022 可再发行组件（x64）和 Microsoft Edge WebView2 运行时（多数 Windows 电脑已自带）；发布包自带 Visual C++ 运行库（见[发布包](#发布包)）

## 打开与构建

用 Visual Studio 2026 或支持 .NET 10 的 JetBrains Rider 打开 `Vela.sln`，或在命令行中：

```
dotnet build Vela.sln -c Release
```

构建完成后，可运行的程序在 `out\Vela-Slicer.NET\`：

- `Vela.Desktop.exe`：桌面程序，自动使用同目录下的切片引擎、预设和校准表（用户数据的位置见[用户数据](#用户数据)）
- `slicer-cli.exe`：命令行，可驱动正在运行的程序
- `slicecore\slicecore.exe`：切片引擎命令行

## 运行

双击 `out\Vela-Slicer.NET\Vela.Desktop.exe`。运行需要 .NET 10 运行时（安装 .NET SDK 时已包含）。

## 用户数据

与 OrcaSlicer 相同，设置、登录、日志、插件和下载的模型保存在：

1. 启动参数 `--datadir <目录>` 指定的目录，其次是环境变量 `VELA_DATA_DIR`；
2. 否则，`Vela.Desktop.exe` 旁边存在名为 `data_dir` 的文件夹时，保存在这里（绿色版用法：在程序旁新建一个空的 `data_dir` 文件夹；发布包里不带它）；
3. 否则，`Vela.Desktop.exe` 旁边存在名为 `user-data` 的文件夹时，保存在这里（旧版本放数据的位置，旧的绿色版数据因此保留）；
4. 否则保存在 `%APPDATA%\Vela Slicer.NET`（安装版和两个文件夹都没有的解压版共用）。

安装程序和卸载程序都不碰这些数据。

## 发布包

在仓库根目录、还原依赖后（PowerShell 7）：

```
pwsh packaging\build-packages.ps1 -Nsis <makensis.exe 所在目录>
```

脚本把桌面程序和引擎按 win-x64 自带运行时发布（目标电脑不用装 .NET 运行时；构建不需要 C++ 工具链），输出到 `out\packages\`：

- `Vela-Slicer.NET_Windows_<版本>_portable.zip`：绿色版，解压到任意位置后运行 `Vela.Desktop.exe`
- `Vela-Slicer.NET_Windows_Installer_<版本>.exe`：安装程序，同样的文件为所有用户装到 `C:\Program Files\Vela Slicer.NET`，带开始菜单文件夹、可选的桌面快捷方式和卸载程序（"应用和功能"里可卸载）；静默安装 `/S`，指定目录 `/D=<目录>`（放在最后）
- 每个文件各一个 `.sha256`

`<版本>` 取桌面程序的版本号。只有安装程序需要 [NSIS](https://nsis.sourceforge.io/) 3（只要绿色版时加 `-PortableOnly`）。不必安装 NSIS：官方压缩包 `nsis-3.13.zip` 解压到任意目录即可（OrcaSlicer 的发布构建用 SHA-256 `ba63dffc4410ee89193e1cb5a41989991bd77c61068da17e3156d136b7b0b3d8` 固定它）。和 OrcaSlicer 一样，发布包把 Microsoft Visual C++ 运行库的 DLL 放在程序旁，目标电脑不必安装 Visual C++ 可再发行组件：脚本从 Microsoft 下载 Visual Studio 组件 `Microsoft.VC.14.52.CRT.Redist.X64.base.vsix`（即再发行目录 `VC\Redist\MSVC\14.52.37025\x64\Microsoft.VC145.CRT`，脚本里用 SHA-256 固定；已下载的可用 `-VcRuntime <文件>` 指定），逐个核对 DLL 的哈希和 Microsoft 签名，把与 OrcaSlicer 相同的 8 个 DLL 放在 `Vela.Desktop.exe` 旁（`vcruntime140.dll`、`vcruntime140_1.dll`、`msvcp140.dll`、`msvcp140_1.dll`、`msvcp140_2.dll`、`msvcp140_atomic_wait.dll`、`msvcp140_codecvt_ids.dll`、`concrt140.dll`）；有程序文件需要这 8 个以外的运行库 DLL 时不出包。在线模型页面和登录窗口需要微软 WebView2 运行时（Windows 11 和多数 Windows 10 自带）：安装程序带微软的 WebView2 Evergreen Bootstrapper（脚本用 SHA-256 固定并核对微软签名；已下载的可用 `-WebView2Setup <文件>` 指定），缺时运行它装上；绿色版由软件提示一键下载安装，压缩包里另有 `WebView2-说明.txt`。`-ExtraPlugins <目录>` 把更多插件放进发布包的预装插件（`<目录>\plugins\<插件 id>\`，每个顶层有 `plugin.json`；`<目录>\notices\<组件>\` 放 `notice.json` 和许可证全文，写进 `THIRD-PARTY-NOTICES.txt`）；不给时发布包只带本仓库的插件。正式发布包另带 MakerWorld 插件、拓竹局域网打印机插件和 AI 助手，它们发布在 https://github.com/velaslicer-plugins，一个插件一个仓库（AI 助手不按 AGPL 授权，核心闭源）。构建输出和发布包只针对 Windows x64，其它平台的原生文件不带。
