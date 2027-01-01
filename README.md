# Vela Slicer.NET

English | [简体中文](README_CN.md)

Vela Slicer.NET is a slicer for the Snapmaker U1 multi-toolhead FDM 3D printer. The desktop app is written in C# (.NET 10, Avalonia); its slicing engine, SliceCore, is a .NET implementation that replaces the C++ libslic3r library.

Vela Slicer.NET is a derivative work of OrcaSlicer, Snapmaker Orca, Bambu Studio, PrusaSlicer and Slic3r (all AGPL-3.0): parts of its algorithms, user interface, printer presets and resources are ported from them, and their authors' copyright and attribution are kept. This repository is released under the GNU Affero General Public License v3.0, see [LICENSE](LICENSE). Third-party licences are kept next to the components they cover (`engine/third_party/`, `app/third_party/plugin-runtime/`, `app/src/Vela.Desktop/Assets/Fonts/*-OFL.txt`, `app/src/Vela.Desktop/Assets/HandyModels/NOTICE.txt`). The build output and both packages carry `LICENSE.txt`, `THIRD-PARTY-NOTICES.txt` and a `licenses\` folder with every bundled component's licence (written by `packaging/collect-licenses.ps1` from the NuGet package metadata and the folders above).

## Download

[Releases](https://github.com/blivenwei/VELA-SLICER/releases):

- Windows x64: installer and portable zip. Both carry everything the program needs (including the Visual C++ runtime). If the Microsoft WebView2 Runtime is missing, the installer adds it and the portable app offers to install it with one click.
- macOS, Apple silicon (`.dmg`, test build): not notarized by Apple, so the first open needs "Open Anyway", see [macOS test build](#macos-test-build).

From 1.0.1 on, new versions can be installed from inside the app. Developed and tested for the Snapmaker U1 only; other printers are not guaranteed.

## Plugins

Vela runs Python plugins inside the app. Each plugin has its own repository under [github.com/velaslicer-plugins](https://github.com/velaslicer-plugins) and its own releases, independent of the slicer:

| Plugin | What it does |
| --- | --- |
| [snapmaker.space](https://github.com/velaslicer-plugins/snapmaker.space) | Online model library on the Home page: browse, search and open Snapmaker Space models, local favourites |
| [makerworld.library](https://github.com/velaslicer-plugins/makerworld.library) | The same for MakerWorld |
| [makerworld.web](https://github.com/velaslicer-plugins/makerworld.web) | The MakerWorld website inside the app; its "Open in Bambu Studio" links open the model in Vela |
| [bambu-lan](https://github.com/velaslicer-plugins/bambu-lan) | Bambu Lab printers on the local network, read-only (status, temperatures, progress, AMS) |
| [ai-assistant](https://github.com/velaslicer-plugins/ai-assistant) | Early preview: paint a model by chatting with it (signs in with a ChatGPT account); not under the AGPL, its core is closed source |

The release packages and a source build carry no plugins. Install them in the app: **Plugins → Online plugins**, then **Install** or **Update**. The app downloads the release zip, checks its SHA-256, shows what it is about to install and keeps the plugin up to date; plugins can also be installed from a zip (**Install plugin from disk…**). Plugins run with the same rights as the app, so install only the ones you trust.

Writing your own plugin: see the [plugin author guide](books/plugin-author-guide.md).

## Command line (`slicer-cli`)

`slicer-cli.exe`, beside `Vela.Desktop.exe`, drives a running app the way a user would: open a project, move or scale objects, change settings, slice, and read back the result. Every reply is one line of JSON (`--human` for readable text), so scripts and AI coding assistants (Claude Code, Codex and others) can use it. It never sends anything to a printer.

```
slicer-cli list                                  # every command of the running app, with its arguments
slicer-cli project open --path C:\models\model.3mf  # open a project or model in a tab (full path)
slicer-cli param set --key layer_height --value 0.16
slicer-cli slice run                             # replies at once with an operation id
slicer-cli wait --op <operation id>              # until the slice has finished
slicer-cli slice result                          # the active plate's result: G-code file, layers, warnings
slicer-cli slice export --path C:\models\model.gcode
```

Without `--data-dir` it talks to the app that is running. For scripts, start a separate app instance with its own data folder, so your own window and settings are not touched:

```
slicer-cli instance start --data-dir D:\vela-script --idle-exit 30
slicer-cli --data-dir D:\vela-script project open --path C:\models\model.3mf
slicer-cli --data-dir D:\vela-script project close --discard   # closing the last tab ends that instance
```

Exit codes: 0 ok, 1 usage, 2 busy or timeout, 3 no running app, 4 failed, 5 refused. The app accepts commands unless **Disable command-line control** is ticked in its preferences. `slicecore\slicecore.exe` is the slicing engine's own command line (slices without the app).

Full reference with every command, recipes and the reply format: [slicer-cli reference](books/slicer-cli.md).

## Building from source

### Layout

| Folder | Contents |
| --- | --- |
| `app/` | The desktop app (`Vela.Desktop`) and the projects it uses, the `slicer-cli` command line, the plugin Python runtime, printer presets and resources (`app/resources/`), printer calibration tables (`app/contracts/`) |
| `engine/` | The slicing engine: `SlicerNet.Core` (library), `SlicerNet.Cli` (the `slicecore` command line), the data and third-party code it uses |
| `engine/native/` | Native libraries used by the engine (polygon clipping, mesh booleans, Draco decoding, SVG parsing). The Windows x64 DLLs are prebuilt and committed; the build copies them and needs no C++ compiler. Their sources and build scripts are included (`engine/native/`, `engine/third_party/`, `engine/scripts/build-native-*.ps1`); the commit each DLL comes from is listed in `engine/native/build/win-x64/PROVENANCE.txt`. The `.lib` files beside the DLLs are only for a NativeAOT publish of the engine; the build and the packages do not use or ship them |
| `bundle/` | Assembles the build output into a folder that runs as is |
| `images/` | Pictures of the release notes |
| `packaging/` | Builds the Windows release packages (a portable zip and an installer) and the macOS test disk image (`build-macos.sh`) |

### Requirements

- Windows 10 / 11 x64
- .NET SDK 10.0.114 or a later 10.0.1xx patch (see `global.json`)
- Access to nuget.org for the first restore
- No Visual Studio or C++ toolchain is needed
- To run the build output: the Microsoft Visual C++ 2015-2022 Redistributable (x64) and the Microsoft Edge WebView2 Runtime (present on most Windows PCs); the release packages carry the Visual C++ runtime themselves (see [Release packages](#release-packages))

### Open and build

Open `Vela.sln` in Visual Studio 2026 or a JetBrains Rider version that supports .NET 10, or run:

```
dotnet build Vela.sln -c Release
```

The runnable program is then in `out\Vela-Slicer.NET\`:

- `Vela.Desktop.exe`: the desktop app; it finds the slicing engine, presets and calibration tables in the same folder; for where it keeps user data see [User data](#user-data)
- `slicer-cli.exe`: command line that drives a running app
- `slicecore\slicecore.exe`: the slicing engine command line

### Run

Double-click `out\Vela-Slicer.NET\Vela.Desktop.exe`. The .NET 10 runtime is required (it comes with the .NET SDK).

### User data

As in OrcaSlicer, the settings, logins, logs, plugins and downloaded models go to:

1. the folder given with `--datadir <folder>`, else the `VELA_DATA_DIR` environment variable;
2. else a folder named `data_dir` beside `Vela.Desktop.exe`, if it exists (portable use: create an empty `data_dir` folder there; the packages do not contain one);
3. else a folder named `user-data` beside `Vela.Desktop.exe`, if it exists (where earlier versions kept the data, so their portable copies keep it);
4. else `%APPDATA%\Vela Slicer.NET` (the installed program and an unpacked zip without either folder share it).

Neither the installer nor the uninstaller touches this data.

### Release packages

From the repository root, after a restore (PowerShell 7):

```
pwsh packaging\build-packages.ps1 -Nsis <folder with makensis.exe>
```

This publishes the app and the engine self-contained for win-x64 (no .NET runtime needed on the target PC; no C++ toolchain needed to build) and writes to `out\packages\`:

- `Vela-Slicer.NET_Windows_<version>_portable.zip`: the program folder; unzip anywhere and run `Vela.Desktop.exe`
- `Vela-Slicer.NET_Windows_Installer_<version>.exe`: installs the same files for the current user to `%LOCALAPPDATA%\Programs\Vela Slicer.NET` (no administrator rights), with a Start menu folder, an optional desktop shortcut and an uninstaller (Apps & features); silent install: `/S`, folder: `/D=<folder>` (last argument)
- a `.sha256` file for each

`<version>` is the desktop app's version. The installer needs [NSIS](https://nsis.sourceforge.io/) 3 (the portable zip does not: add `-PortableOnly`). Nothing has to be installed: the zip release `nsis-3.13.zip` unpacked to any folder works (OrcaSlicer's release build pins it by SHA-256 `ba63dffc4410ee89193e1cb5a41989991bd77c61068da17e3156d136b7b0b3d8`). As in OrcaSlicer, the packages carry the Microsoft Visual C++ runtime DLLs beside the program, so the target PC does not need the Visual C++ Redistributable: the script downloads Microsoft's Visual Studio component `Microsoft.VC.14.52.CRT.Redist.X64.base.vsix` (the redistribution folder `VC\Redist\MSVC\14.52.37025\x64\Microsoft.VC145.CRT`, pinned by SHA-256 in the script; `-VcRuntime <file>` uses a copy already downloaded), checks each DLL's hash and Microsoft signature and puts the same eight DLLs as OrcaSlicer beside `Vela.Desktop.exe` (`vcruntime140.dll`, `vcruntime140_1.dll`, `msvcp140.dll`, `msvcp140_1.dll`, `msvcp140_2.dll`, `msvcp140_atomic_wait.dll`, `msvcp140_codecvt_ids.dll`, `concrt140.dll`); a program file that needs another runtime DLL stops the build. The online model pages and the sign-in windows need Microsoft's WebView2 Runtime (Windows 11 and most Windows 10 PCs have it): the installer carries Microsoft's WebView2 Evergreen Bootstrapper (pinned by SHA-256 and checked for Microsoft's signature; `-WebView2Setup <file>` uses a copy already downloaded) and runs it when the runtime is missing; the portable app offers to download and install it, and the zip has a `WebView2-说明.txt` note. The packages carry no plugins: users install them from the plugin manager's Online plugins page ([velaslicer-plugins](https://github.com/velaslicer-plugins)). The build output and the packages are for Windows x64 only: other platforms' native files are left out.

### macOS test build

On an Apple-silicon Mac (macOS 12 or later; Xcode command line tools, the .NET SDK of `global.json`, PowerShell 7 for the licence notices):

```
bash packaging/build-macos.sh
```

writes `out/macos/Vela-Slicer.NET_macOS_arm64_<version>.dmg`: the app bundle `Vela Slicer.NET.app` (app and engine published self-contained for osx-arm64, the engine's native libraries from `engine/native/build/osx-arm64/`, the plugin runtime in `Contents/Resources/python`), a link to Applications and a first-open note. Web pages use the system WKWebView. The bundle is signed ad hoc and not notarized (there is no Apple developer account), so macOS stops the first open of a downloaded copy: open the app once, then click "Open Anyway" in System Settings > Privacy & Security (or run `xattr -dr com.apple.quarantine "/Applications/Vela Slicer.NET.app"`). When the app first looks for printers, macOS asks whether it may find devices on the local network: click "Allow", otherwise it cannot reach the printer.
