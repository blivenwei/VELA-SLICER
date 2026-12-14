; Vela Slicer.NET Windows installer (NSIS 3, Unicode). Built by packaging\build-packages.ps1; do not run makensis by hand.
;
; Modelled on what OrcaSlicer's release ships (CPack NSIS generator, OrcaSlicer 2.5.2 CMakeLists.txt:1349-1410): a per-machine
; install to Program Files\<name>, a Start menu folder, an optional desktop shortcut, an "Apps & features" entry, the previous
; version uninstalled before installing (CPACK_NSIS_ENABLE_UNINSTALL_BEFORE_INSTALL), no file associations (the app offers them
; itself). User data is not in the install folder: the app keeps it in %APPDATA%\Vela Slicer.NET (or in a data_dir folder the
; user creates beside Vela.Desktop.exe), so neither install nor uninstall touches it.
;
; Differences from CPack's template: the uninstaller deletes only the files this installer wrote (files.nsh lists them) and
; then the folders it made when they are empty; it never removes the install folder recursively, so a data_dir folder the user
; made there survives.
;
; WebView2 Runtime (D-PKG-001 3.3; not in OrcaSlicer's installer, which leaves it to the app): after the files, the installer checks
; the runtime's registry key as Microsoft documents it ("Detect if a WebView2 Runtime is already installed": the pv value of
; EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5} under HKLM, 32- and 64-bit views, and HKCU; present when it is neither
; empty nor 0.0.0.0) and, when missing, runs the bundled Evergreen Bootstrapper with /silent /install (elevated, so per-machine).
; The bootstrapper downloads the runtime from Microsoft. A failure does not undo the installation: the installer says in plain words
; what needs it and where to get it, and the app offers the same install when it starts (D-PKG-002). The uninstaller leaves the
; runtime alone (other programs share it).
;
; Defines from the build script: VERSION (x.y.z), STAGE (the program folder to pack), OUTFILE, FILES_INSTALL, FILES_UNINSTALL,
; LICENSE_FILE, WEBVIEW2_SETUP (the checked bootstrapper). SMOKE_TEST (optional, for the build script's self-test only): per-user,
; no registry, no shortcuts; the WebView2 step reads VELA_TEST_WEBVIEW2_MISSING=1 (treat the runtime as missing) and never runs the
; bootstrapper: it writes the command it would run to %TEMP%\vela-webview2-smoketest.log and takes the exit code from
; VELA_TEST_WEBVIEW2_EXIT (default 0).

Unicode true
SetCompressor /SOLID lzma
ManifestDPIAware true

!define APPNAME "Vela Slicer.NET"
!define EXE "Vela.Desktop.exe"
!define UNINSTKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}"
!define REGKEY "Software\${APPNAME}"

Name "${APPNAME} ${VERSION}"
OutFile "${OUTFILE}"
BrandingText "${APPNAME} ${VERSION}"
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "${APPNAME}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "FileDescription" "${APPNAME} installer"
VIAddVersionKey "LegalCopyright" "AGPL-3.0"

!ifdef SMOKE_TEST
  RequestExecutionLevel user
  InstallDir "$TEMP\${APPNAME}"
!else
  RequestExecutionLevel admin
  InstallDir "$PROGRAMFILES64\${APPNAME}"
  InstallDirRegKey HKLM "${REGKEY}" ""
!endif

!include "MUI2.nsh"
!include "x64.nsh"
!include "LogicLib.nsh"

!define MUI_ICON "${__FILEDIR__}\..\app\src\Vela.Desktop\Assets\Icon\vela.ico"
!define MUI_UNICON "${__FILEDIR__}\..\app\src\Vela.Desktop\Assets\Icon\vela.ico"
!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN "$INSTDIR\${EXE}"
!define MUI_FINISHPAGE_RUN_NOTCHECKED
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "${LICENSE_FILE}"
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_LANGUAGE "SimpChinese"
!insertmacro MUI_LANGUAGE "TradChinese"

LangString Need64 ${LANG_ENGLISH} "${APPNAME} needs 64-bit Windows 10 or 11."
LangString Need64 ${LANG_SIMPCHINESE} "${APPNAME} 需要 64 位 Windows 10 或 11。"
LangString Need64 ${LANG_TRADCHINESE} "${APPNAME} 需要 64 位元 Windows 10 或 11。"
LangString UninstallFirst ${LANG_ENGLISH} "${APPNAME} is already installed. It will be uninstalled first (your settings and data are kept)."
LangString UninstallFirst ${LANG_SIMPCHINESE} "已经装有 ${APPNAME}，将先卸载旧版本（设置和数据保留）。"
LangString UninstallFirst ${LANG_TRADCHINESE} "已經裝有 ${APPNAME}，將先解除安裝舊版本（設定和資料保留）。"
LangString DesktopShortcut ${LANG_ENGLISH} "Desktop shortcut"
LangString DesktopShortcut ${LANG_SIMPCHINESE} "桌面快捷方式"
LangString DesktopShortcut ${LANG_TRADCHINESE} "桌面捷徑"
LangString Wv2Installing ${LANG_ENGLISH} "Installing Microsoft WebView2 (needed for online models and sign-in; downloads from Microsoft, may take a few minutes)..."
LangString Wv2Installing ${LANG_SIMPCHINESE} "正在安装微软 WebView2 组件（在线模型和登录要用；从微软下载，可能需要几分钟）……"
LangString Wv2Installing ${LANG_TRADCHINESE} "正在安裝微軟 WebView2 元件（線上模型和登入要用；從微軟下載，可能需要幾分鐘）……"
LangString Wv2Present ${LANG_ENGLISH} "Microsoft WebView2 is already installed."
LangString Wv2Present ${LANG_SIMPCHINESE} "微软 WebView2 组件已安装。"
LangString Wv2Present ${LANG_TRADCHINESE} "微軟 WebView2 元件已安裝。"
LangString Wv2Failed ${LANG_ENGLISH} "Microsoft WebView2 could not be installed (no internet connection?).$\r$\n$\r$\n${APPNAME} is installed and works; only online models and sign-in need WebView2. The app will offer to install it when it starts, or download it yourself from:$\r$\nhttps://developer.microsoft.com/microsoft-edge/webview2/consumer/"
LangString Wv2Failed ${LANG_SIMPCHINESE} "微软 WebView2 组件没有装上（可能没有联网）。$\r$\n$\r$\n${APPNAME} 已经装好，可以正常使用；只有在线模型和登录需要 WebView2。软件启动时会提示一键安装，也可以自己到微软官网下载：$\r$\nhttps://developer.microsoft.com/microsoft-edge/webview2/consumer/"
LangString Wv2Failed ${LANG_TRADCHINESE} "微軟 WebView2 元件沒有裝上（可能沒有連網）。$\r$\n$\r$\n${APPNAME} 已經裝好，可以正常使用；只有線上模型和登入需要 WebView2。軟體啟動時會提示一鍵安裝，也可以自己到微軟官網下載：$\r$\nhttps://developer.microsoft.com/microsoft-edge/webview2/consumer/"

!define WV2_KEY "SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"
!define WV2_HKCU_KEY "Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"

; $R0 = 1 when a WebView2 Runtime is installed (see the header), else 0.
Function WebView2Present
  Push $R1
  StrCpy $R0 0
  SetRegView 32
  ReadRegStr $R1 HKLM "${WV2_KEY}" "pv"
  ${If} $R1 != ""
  ${AndIf} $R1 != "0.0.0.0"
    StrCpy $R0 1
  ${EndIf}
  SetRegView 64
  ReadRegStr $R1 HKLM "${WV2_KEY}" "pv"
  ${If} $R1 != ""
  ${AndIf} $R1 != "0.0.0.0"
    StrCpy $R0 1
  ${EndIf}
  ReadRegStr $R1 HKCU "${WV2_HKCU_KEY}" "pv"
  ${If} $R1 != ""
  ${AndIf} $R1 != "0.0.0.0"
    StrCpy $R0 1
  ${EndIf}
!ifdef SMOKE_TEST
  SetRegView default
  ReadEnvStr $R1 VELA_TEST_WEBVIEW2_MISSING
  ${If} $R1 == "1"
    StrCpy $R0 0
  ${EndIf}
!endif
  Pop $R1
FunctionEnd

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "$(Need64)" /SD IDOK
    Abort
  ${EndIf}
!ifndef SMOKE_TEST
  SetRegView 64
  SetShellVarContext all
  ; As CPack: uninstall the previous version first (its uninstaller removes only its own files).
  ReadRegStr $0 HKLM "${UNINSTKEY}" "UninstallString"
  ReadRegStr $1 HKLM "${UNINSTKEY}" "InstallLocation"
  ${If} $0 != ""
  ${AndIf} ${FileExists} "$1\uninstall.exe"
    MessageBox MB_OKCANCEL|MB_ICONINFORMATION "$(UninstallFirst)" /SD IDOK IDOK +2
    Abort
    ExecWait '"$1\uninstall.exe" /S _?=$1'
    Delete "$1\uninstall.exe"
    RMDir "$1"
  ${EndIf}
!endif
FunctionEnd

Function un.onInit
!ifndef SMOKE_TEST
  SetRegView 64
  SetShellVarContext all
!endif
FunctionEnd

Section "!${APPNAME}" SecMain
  SectionIn RO
  !include "${FILES_INSTALL}"
  SetOutPath "$INSTDIR"
  WriteUninstaller "$INSTDIR\uninstall.exe"
!ifndef SMOKE_TEST
  WriteRegStr HKLM "${REGKEY}" "" "$INSTDIR"
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayName" "${APPNAME}"
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKLM "${UNINSTKEY}" "Publisher" "${APPNAME}"
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayIcon" "$INSTDIR\${EXE}"
  WriteRegStr HKLM "${UNINSTKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${UNINSTKEY}" "UninstallString" '"$INSTDIR\uninstall.exe"'
  WriteRegStr HKLM "${UNINSTKEY}" "QuietUninstallString" '"$INSTDIR\uninstall.exe" /S'
  WriteRegDWORD HKLM "${UNINSTKEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINSTKEY}" "NoRepair" 1
  CreateDirectory "$SMPROGRAMS\${APPNAME}"
  CreateShortcut "$SMPROGRAMS\${APPNAME}\${APPNAME}.lnk" "$INSTDIR\${EXE}"
  CreateShortcut "$SMPROGRAMS\${APPNAME}\Uninstall ${APPNAME}.lnk" "$INSTDIR\uninstall.exe"
!endif
SectionEnd

; The WebView2 Runtime when it is missing (see the header). Hidden, always runs; never fails the installation.
Section "-WebView2" SecWebView2
  StrCpy $2 ""
  Call WebView2Present
  ${If} $R0 == 1
    DetailPrint "$(Wv2Present)"
  ${Else}
    DetailPrint "$(Wv2Installing)"
    InitPluginsDir
    File "/oname=$PLUGINSDIR\MicrosoftEdgeWebview2Setup.exe" "${WEBVIEW2_SETUP}"
!ifdef SMOKE_TEST
    FileOpen $1 "$TEMP\vela-webview2-smoketest.log" a
    FileSeek $1 0 END
    FileWrite $1 '"$PLUGINSDIR\MicrosoftEdgeWebview2Setup.exe" /silent /install$\r$\n'
    FileClose $1
    ReadEnvStr $2 VELA_TEST_WEBVIEW2_EXIT
    ${If} $2 == ""
      StrCpy $2 0
    ${EndIf}
    ClearErrors
!else
    ClearErrors
    ExecWait '"$PLUGINSDIR\MicrosoftEdgeWebview2Setup.exe" /silent /install' $2
!endif
    Delete "$PLUGINSDIR\MicrosoftEdgeWebview2Setup.exe"
    ${If} ${Errors}
    ${OrIf} $2 != 0
      DetailPrint "WebView2 bootstrapper exit code: $2"
      MessageBox MB_OK|MB_ICONEXCLAMATION "$(Wv2Failed)" /SD IDOK
    ${Else}
!ifndef SMOKE_TEST
      Call WebView2Present
      ${If} $R0 != 1
        MessageBox MB_OK|MB_ICONEXCLAMATION "$(Wv2Failed)" /SD IDOK
      ${EndIf}
!endif
    ${EndIf}
  ${EndIf}
!ifdef SMOKE_TEST
  FileOpen $1 "$TEMP\vela-webview2-smoketest.log" a
  FileSeek $1 0 END
  FileWrite $1 "present=$R0 exit=$2$\r$\n"
  FileClose $1
!endif
SectionEnd

; As CPACK_CREATE_DESKTOP_LINKS: offered, off by default.
Section /o "$(DesktopShortcut)" SecDesktop
!ifndef SMOKE_TEST
  CreateShortcut "$DESKTOP\${APPNAME}.lnk" "$INSTDIR\${EXE}"
!endif
SectionEnd

Section "Uninstall"
  !include "${FILES_UNINSTALL}"
  Delete "$INSTDIR\uninstall.exe"
  RMDir "$INSTDIR"
!ifndef SMOKE_TEST
  Delete "$DESKTOP\${APPNAME}.lnk"
  Delete "$SMPROGRAMS\${APPNAME}\${APPNAME}.lnk"
  Delete "$SMPROGRAMS\${APPNAME}\Uninstall ${APPNAME}.lnk"
  RMDir "$SMPROGRAMS\${APPNAME}"
  DeleteRegKey HKLM "${UNINSTKEY}"
  DeleteRegKey HKLM "${REGKEY}"
!endif
SectionEnd
