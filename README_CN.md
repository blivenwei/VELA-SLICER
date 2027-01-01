# Vela Slicer.NET

[English](README.md) | 简体中文

Vela Slicer.NET 是面向 Snapmaker U1 多头 FDM 3D 打印机的切片软件。桌面程序用 C#（.NET 10、Avalonia）编写；切片引擎 SliceCore 也是 .NET 实现，用来取代 C++ 的 libslic3r。

本软件是 OrcaSlicer、Snapmaker Orca、Bambu Studio、PrusaSlicer 和 Slic3r（均为 AGPL-3.0）的衍生作品，部分算法、界面、打印机预设和资源移植自它们，原作者的版权与署名予以保留。本仓库按 GNU Affero General Public License v3.0 发布，全文见 [LICENSE](LICENSE)；第三方组件的许可证放在各自目录中（`engine/third_party/`、`app/third_party/plugin-runtime/`、`app/src/Vela.Desktop/Assets/Fonts/*-OFL.txt`、`app/src/Vela.Desktop/Assets/HandyModels/NOTICE.txt`）。构建输出和两个发布包都带 `LICENSE.txt`、`THIRD-PARTY-NOTICES.txt` 和 `licenses\` 文件夹，含所有随附组件的许可证（由 `packaging/collect-licenses.ps1` 根据 NuGet 包信息和上述目录生成）。

## 下载

[Releases](https://github.com/blivenwei/VELA-SLICER/releases)：

- Windows x64：安装包和绿色包。两个包都带齐运行所需的一切（包括 Visual C++ 运行库）。电脑缺微软 WebView2 运行时的话，安装包会顺带装上，绿色版会提示一键安装。
- macOS，Apple 芯片（`.dmg`，测试版）：没有经过苹果公证，第一次打开要点"仍要打开"，见 [macOS 测试版](#macos-测试版)。

从 1.0.1 起可以在软件里直接更新到新版本。只针对 Snapmaker U1 开发和实测，其他机型不保证。

## 插件

Vela 支持在软件里运行的 Python 插件。每个插件在 [github.com/velaslicer-plugins](https://github.com/velaslicer-plugins) 下有自己的仓库和发布版本，和切片软件分开更新：

| 插件 | 作用 |
| --- | --- |
| [snapmaker.space](https://github.com/velaslicer-plugins/snapmaker.space) | 首页在线模型库：浏览、搜索、打开 Snapmaker Space 的模型，本地收藏夹 |
| [makerworld.library](https://github.com/velaslicer-plugins/makerworld.library) | 同上，来源是 MakerWorld |
| [makerworld.web](https://github.com/velaslicer-plugins/makerworld.web) | 在软件里打开 MakerWorld 网站，"用 Bambu Studio 打开"会在 Vela 里打开模型 |
| [bambu-lan](https://github.com/velaslicer-plugins/bambu-lan) | 局域网里的拓竹打印机，只读（状态、温度、进度、AMS） |
| [ai-assistant](https://github.com/velaslicer-plugins/ai-assistant) | 尝鲜版：用对话给模型上色（用 ChatGPT 账号登录）；不按 AGPL 授权，核心闭源 |

发布包和源码编出来的程序都不带插件。在软件里安装：**插件 → 在线插件**，点**安装**或**更新**。软件会下载发布的 zip、核对 SHA-256、告诉你要装什么，之后有新版本会提示更新；也可以用**从磁盘安装插件…**安装 zip。插件和软件有同样的权限，只装你信任的插件。

自己写插件：见[插件撰写指引](books/插件撰写指引.md)。

## 命令行（`slicer-cli`）

`slicer-cli.exe` 在 `Vela.Desktop.exe` 旁边，像用户一样操作正在运行的软件：打开工程、移动或缩放物体、改参数、切片、读回结果。每条回复都是一行 JSON（加 `--human` 输出易读文字），脚本和 AI 编程助手（Claude Code、Codex 等）都能直接用。它不会往打印机发送任何东西。

```
slicer-cli list                                  # 正在运行的软件支持的全部命令和参数
slicer-cli project open --path C:\models\model.3mf  # 在标签页里打开工程或模型（写完整路径）
slicer-cli param set --key layer_height --value 0.16
slicer-cli slice run                             # 立即回复一个操作编号
slicer-cli wait --op <操作编号>                   # 等切片结束
slicer-cli slice result                          # 当前盘的结果：G-code 文件、层数、警告
slicer-cli slice export --path C:\models\model.gcode
```

不加 `--data-dir` 时，它操作的是正在运行的软件。脚本最好另起一个带独立数据目录的实例，不影响你自己的窗口和设置：

```
slicer-cli instance start --data-dir D:\vela-script --idle-exit 30
slicer-cli --data-dir D:\vela-script project open --path C:\models\model.3mf
slicer-cli --data-dir D:\vela-script project close --discard   # 关掉最后一个标签页，这个实例就退出
```

退出码：0 成功，1 用法错误，2 忙或超时，3 没有运行中的软件，4 失败，5 被拒绝。软件默认接受命令，在偏好设置里勾选**禁用命令行控制**即可关闭。`slicecore\slicecore.exe` 是切片引擎自己的命令行（不开软件也能切片）。

全部命令、常用示例和回复格式见 [slicer-cli 参考文档](books/slicer-cli.md)（英文）。

## 从源码构建

### 目录

| 目录 | 内容 |
| --- | --- |
| `app/` | 桌面程序（`Vela.Desktop`）及其依赖的工程、命令行 `slicer-cli`、插件用的 Python 运行时、打印机预设与资源（`app/resources/`）、打印机校准表（`app/contracts/`） |
| `engine/` | 切片引擎：`SlicerNet.Core`（引擎库）、`SlicerNet.Cli`（引擎命令行 `slicecore`）、引擎用到的数据和第三方代码 |
| `engine/native/` | 引擎用的原生库（几何裁剪、网格布尔、Draco 解码、SVG 解析）。Windows x64 的 DLL 已预先编译好并随仓库提供，构建时直接复制，不需要 C++ 编译器；源码与编译脚本也在仓库中（`engine/native/`、`engine/third_party/`、`engine/scripts/build-native-*.ps1`），来源提交见 `engine/native/build/win-x64/PROVENANCE.txt`。DLL 旁的 `.lib` 只在引擎用 NativeAOT 发布时用到，普通构建和发布包都不用、也不带 |
| `bundle/` | 把编译结果组装成可直接运行的目录 |
| `images/` | 发布说明用的图片 |
| `packaging/` | 生成 Windows 发布包（绿色版压缩包和安装程序）和 macOS 测试版磁盘映像（`build-macos.sh`） |

### 环境要求

- Windows 10 / 11 x64
- .NET SDK 10.0.114 或更高的 10.0.1xx 补丁版本（见 `global.json`）
- 首次还原需要能访问 nuget.org
- 不需要 Visual Studio，也不需要 C++ 工具链
- 运行构建输出还需要 Microsoft Visual C++ 2015-2022 可再发行组件（x64）和 Microsoft Edge WebView2 运行时（多数 Windows 电脑已自带）；发布包自带 Visual C++ 运行库（见[发布包](#发布包)）

### 打开与构建

用 Visual Studio 2026 或支持 .NET 10 的 JetBrains Rider 打开 `Vela.sln`，或在命令行中：

```
dotnet build Vela.sln -c Release
```

构建完成后，可运行的程序在 `out\Vela-Slicer.NET\`：

- `Vela.Desktop.exe`：桌面程序，自动使用同目录下的切片引擎、预设和校准表（用户数据的位置见[用户数据](#用户数据)）
- `slicer-cli.exe`：命令行，可驱动正在运行的程序
- `slicecore\slicecore.exe`：切片引擎命令行

### 运行

双击 `out\Vela-Slicer.NET\Vela.Desktop.exe`。运行需要 .NET 10 运行时（安装 .NET SDK 时已包含）。

### 用户数据

与 OrcaSlicer 相同，设置、登录、日志、插件和下载的模型保存在：

1. 启动参数 `--datadir <目录>` 指定的目录，其次是环境变量 `VELA_DATA_DIR`；
2. 否则，`Vela.Desktop.exe` 旁边存在名为 `data_dir` 的文件夹时，保存在这里（绿色版用法：在程序旁新建一个空的 `data_dir` 文件夹；发布包里不带它）；
3. 否则，`Vela.Desktop.exe` 旁边存在名为 `user-data` 的文件夹时，保存在这里（旧版本放数据的位置，旧的绿色版数据因此保留）；
4. 否则保存在 `%APPDATA%\Vela Slicer.NET`（安装版和两个文件夹都没有的解压版共用）。

安装程序和卸载程序都不碰这些数据。

### 发布包

在仓库根目录、还原依赖后（PowerShell 7）：

```
pwsh packaging\build-packages.ps1 -Nsis <makensis.exe 所在目录>
```

脚本把桌面程序和引擎按 win-x64 自带运行时发布（目标电脑不用装 .NET 运行时；构建不需要 C++ 工具链），输出到 `out\packages\`：

- `Vela-Slicer.NET_Windows_<版本>_portable.zip`：绿色版，解压到任意位置后运行 `Vela.Desktop.exe`
- `Vela-Slicer.NET_Windows_Installer_<版本>.exe`：安装程序，同样的文件为当前用户装到 `%LOCALAPPDATA%\Programs\Vela Slicer.NET`（不需要管理员权限），带开始菜单文件夹、可选的桌面快捷方式和卸载程序（"应用和功能"里可卸载）；静默安装 `/S`，指定目录 `/D=<目录>`（放在最后）
- 每个文件各一个 `.sha256`

`<版本>` 取桌面程序的版本号。只有安装程序需要 [NSIS](https://nsis.sourceforge.io/) 3（只要绿色版时加 `-PortableOnly`）。不必安装 NSIS：官方压缩包 `nsis-3.13.zip` 解压到任意目录即可（OrcaSlicer 的发布构建用 SHA-256 `ba63dffc4410ee89193e1cb5a41989991bd77c61068da17e3156d136b7b0b3d8` 固定它）。和 OrcaSlicer 一样，发布包把 Microsoft Visual C++ 运行库的 DLL 放在程序旁，目标电脑不必安装 Visual C++ 可再发行组件：脚本从 Microsoft 下载 Visual Studio 组件 `Microsoft.VC.14.52.CRT.Redist.X64.base.vsix`（即再发行目录 `VC\Redist\MSVC\14.52.37025\x64\Microsoft.VC145.CRT`，脚本里用 SHA-256 固定；已下载的可用 `-VcRuntime <文件>` 指定），逐个核对 DLL 的哈希和 Microsoft 签名，把与 OrcaSlicer 相同的 8 个 DLL 放在 `Vela.Desktop.exe` 旁（`vcruntime140.dll`、`vcruntime140_1.dll`、`msvcp140.dll`、`msvcp140_1.dll`、`msvcp140_2.dll`、`msvcp140_atomic_wait.dll`、`msvcp140_codecvt_ids.dll`、`concrt140.dll`）；有程序文件需要这 8 个以外的运行库 DLL 时不出包。在线模型页面和登录窗口需要微软 WebView2 运行时（Windows 11 和多数 Windows 10 自带）：安装程序带微软的 WebView2 Evergreen Bootstrapper（脚本用 SHA-256 固定并核对微软签名；已下载的可用 `-WebView2Setup <文件>` 指定），缺时运行它装上；绿色版由软件提示一键下载安装，压缩包里另有 `WebView2-说明.txt`。发布包不带插件：用户在软件插件管理器的「在线插件」页安装（[velaslicer-plugins](https://github.com/velaslicer-plugins)）。构建输出和发布包只针对 Windows x64，其它平台的原生文件不带。

### macOS 测试版

在 Apple 芯片的 Mac 上（macOS 12 或更新；需要 Xcode 命令行工具、`global.json` 指定的 .NET SDK，生成许可说明需要 PowerShell 7）运行：

```
bash packaging/build-macos.sh
```

输出 `out/macos/Vela-Slicer.NET_macOS_arm64_<版本>.dmg`：里面是程序包 `Vela Slicer.NET.app`（软件和引擎按 osx-arm64 自带运行时发布，引擎的原生库取 `engine/native/build/osx-arm64/`，插件运行时在 `Contents/Resources/python`）、"应用程序"快捷方式和首次打开说明。网页用系统自带的 WKWebView。程序包只有临时（ad-hoc）签名、没有经过苹果公证（没有苹果开发者账号），所以从网上下载的副本第一次打开会被 macOS 拦下：先打开一次，再到"系统设置 → 隐私与安全性"点"仍要打开"（或在终端执行 `xattr -dr com.apple.quarantine "/Applications/Vela Slicer.NET.app"`）。软件第一次查找打印机时，系统会问是否允许它访问本地网络：请点"允许"，否则连不上打印机。
