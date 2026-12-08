# Vela Slicer.NET

English | [简体中文](README_CN.md)

Vela Slicer.NET is a slicer for the Snapmaker U1 multi-toolhead FDM 3D printer. The desktop app is written in C# (.NET 10, Avalonia); its slicing engine, SliceCore, is a .NET implementation that replaces the C++ libslic3r library.

Vela Slicer.NET is a derivative work of OrcaSlicer, Bambu Studio and PrusaSlicer (all AGPL-3.0): parts of its algorithms, user interface, printer presets and resources are ported from them, and their authors' copyright and attribution are kept. This repository is released under the GNU Affero General Public License v3.0, see [LICENSE](LICENSE). Third-party licences are kept next to the components they cover (`engine/third_party/`, `app/third_party/plugin-runtime/`, `app/src/Vela.Desktop/Assets/Fonts/OFL.txt`, `app/src/Vela.Desktop/Assets/HandyModels/NOTICE.txt`).

## Layout

| Folder | Contents |
| --- | --- |
| `app/` | The desktop app (`Vela.Desktop`) and the projects it uses, the `slicer-cli` command line, the built-in plugins and their Python runtime, printer presets and resources (`app/resources/`), printer calibration tables (`app/contracts/`) |
| `engine/` | The slicing engine: `SlicerNet.Core` (library), `SlicerNet.Cli` (the `slicecore` command line), the data and third-party code it uses |
| `engine/native/` | Native libraries used by the engine (polygon clipping, mesh booleans, Draco decoding, SVG parsing). The Windows x64 DLLs are prebuilt and committed; the build copies them and needs no C++ compiler. Their sources and build scripts are included (`engine/native/`, `engine/third_party/`, `engine/scripts/build-native-*.ps1`); the commit each DLL comes from is listed in `engine/native/build/win-x64/PROVENANCE.txt` |
| `bundle/` | Assembles the build output into a folder that runs as is |

## Requirements

- Windows 10 / 11 x64
- .NET SDK 10.0.114 or a later 10.0.1xx patch (see `global.json`)
- Access to nuget.org for the first restore
- No Visual Studio or C++ toolchain is needed
- To run: the Microsoft Visual C++ 2015-2022 Redistributable (x64) and the Microsoft Edge WebView2 Runtime (present on most Windows PCs)

## Open and build

Open `Vela.sln` in Visual Studio 2026 or a JetBrains Rider version that supports .NET 10, or run:

```
dotnet build Vela.sln -c Release
```

The runnable program is then in `out\Vela-Slicer.NET\`:

- `Vela.cmd`: starts the program (with the slicing engine and presets next to it; user data goes to `user-data\` in the same folder, or to the folder named by the `VELA_DATA_DIR` environment variable)
- `Vela.Desktop.exe`: the desktop app itself (start it through `Vela.cmd`)
- `slicer-cli.exe`: command line that drives a running app
- `slicecore\slicecore.exe`: the slicing engine command line

## Run

Double-click `out\Vela-Slicer.NET\Vela.cmd`. The .NET 10 runtime is required (it comes with the .NET SDK).
