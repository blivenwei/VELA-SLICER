; Vela Slicer.NET Windows installer (NSIS 3, Unicode). Built by packaging\build-packages.ps1; do not run makensis by hand.
;
; Modelled on what OrcaSlicer's release ships (CPack NSIS generator, OrcaSlicer 2.5.2 CMakeLists.txt:1349-1410): a Start menu folder, an
; optional desktop shortcut, an "Apps & features" entry, the previous version uninstalled before installing
; (CPACK_NSIS_ENABLE_UNINSTALL_BEFORE_INSTALL), no file associations (the app offers them itself). User data is not in the install
; folder: the app keeps it in %APPDATA%\Vela Slicer.NET (or in a data_dir folder the user creates beside Vela.Desktop.exe), so neither
; install nor uninstall touches it.
;
; Install location (D-PKG-003 2, owner 2026-12-14; OrcaSlicer and Bambu Studio install per machine to Program Files): per user to
; %LOCALAPPDATA%\Programs\Vela Slicer.NET by default, without administrator rights, so the in-app update can replace the files without a
; UAC prompt. The user may pick another folder; when the installer cannot write it (Program Files and the like) it says that every update
; will then ask for administrator rights once, and on "Yes" runs itself again elevated (/ELEVATED) for that folder, writing the "Apps &
; features" entry and the shortcuts for all users (HKLM). A silent install (/S) into such a folder asks for elevation the same way.
; An earlier per-machine install (1.0.0, Program Files, HKLM) is found and its removal offered (silent: only with /REMOVEOLD); the
; user data stays either way.
;
; Uninstall: deletes the files listed in install-files.txt (written by the build script, kept current by the in-app update, which also
; replaces this list), then the folders it lists when they are empty, then the update's own .update folder; it never removes the install
; folder recursively, so a data_dir folder the user made there survives. Without install-files.txt it falls back to the list compiled in.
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
; LICENSE_FILE, WEBVIEW2_SETUP (the checked bootstrapper). SMOKE_TEST (optional, for the build script's self-test only): per-user to
; %TEMP%, no registry, no shortcuts; the WebView2 step reads VELA_TEST_WEBVIEW2_MISSING=1 (treat the runtime as missing) and never runs the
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

RequestExecutionLevel user
!ifdef SMOKE_TEST
  InstallDir "$TEMP\${APPNAME}"
!else
  InstallDir "$LOCALAPPDATA\Programs\${APPNAME}"
  InstallDirRegKey HKCU "${REGKEY}" ""
!endif

!include "MUI2.nsh"
!include "x64.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "Sections.nsh"

; 1 when this run installs for all users (elevated for a folder that needs administrator rights), else 0.
Var Machine

!define MUI_ICON "${__FILEDIR__}\..\app\src\Vela.Desktop\Assets\Icon\vela.ico"
!define MUI_UNICON "${__FILEDIR__}\..\app\src\Vela.Desktop\Assets\Icon\vela.ico"
!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN "$INSTDIR\${EXE}"
!define MUI_FINISHPAGE_RUN_NOTCHECKED
!define MUI_PAGE_CUSTOMFUNCTION_PRE SkipWhenElevated
!insertmacro MUI_PAGE_WELCOME
!define MUI_PAGE_CUSTOMFUNCTION_PRE SkipWhenElevated
!insertmacro MUI_PAGE_LICENSE "${LICENSE_FILE}"
!define MUI_PAGE_CUSTOMFUNCTION_PRE SkipWhenElevated
!insertmacro MUI_PAGE_COMPONENTS
!define MUI_PAGE_CUSTOMFUNCTION_PRE SkipWhenElevated
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE CheckFolderRights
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
LangString NeedsAdmin ${LANG_ENGLISH} "This folder needs administrator rights:$\r$\n$INSTDIR$\r$\n$\r$\nIf ${APPNAME} is installed here, Windows will ask you to confirm administrator rights every time it updates itself. The default folder needs no administrator rights.$\r$\n$\r$\nInstall here anyway? (No: choose another folder.)"
LangString NeedsAdmin ${LANG_SIMPCHINESE} "这个文件夹需要管理员权限：$\r$\n$INSTDIR$\r$\n$\r$\n装在这里，以后每次更新 ${APPNAME} 时 Windows 都会请你确认一次管理员权限。默认位置不需要管理员权限。$\r$\n$\r$\n仍然装在这里吗？（选“否”换一个文件夹）"
LangString NeedsAdmin ${LANG_TRADCHINESE} "這個資料夾需要系統管理員權限：$\r$\n$INSTDIR$\r$\n$\r$\n裝在這裡，以後每次更新 ${APPNAME} 時 Windows 都會請你確認一次系統管理員權限。預設位置不需要系統管理員權限。$\r$\n$\r$\n仍然裝在這裡嗎？（選「否」換一個資料夾）"
LangString OldMachineCopy ${LANG_ENGLISH} "An earlier version of ${APPNAME} is installed for all users in:$\r$\n$1$\r$\n$\r$\nRemove it? Your settings and data are kept. Windows will ask for administrator rights once.$\r$\n(No: keep both copies.)"
LangString OldMachineCopy ${LANG_SIMPCHINESE} "以前的 ${APPNAME} 装在（所有用户）：$\r$\n$1$\r$\n$\r$\n要删掉旧的吗？设置和数据会保留。Windows 会请你确认一次管理员权限。$\r$\n（选“否”两份都保留）"
LangString OldMachineCopy ${LANG_TRADCHINESE} "以前的 ${APPNAME} 裝在（所有使用者）：$\r$\n$1$\r$\n$\r$\n要刪掉舊的嗎？設定和資料會保留。Windows 會請你確認一次系統管理員權限。$\r$\n（選「否」兩份都保留）"
LangString NotRemoved ${LANG_ENGLISH} "The earlier version was not removed. You can uninstall it later in Apps & features."
LangString NotRemoved ${LANG_SIMPCHINESE} "旧版本没有删掉，以后可以在“应用和功能”里卸载。"
LangString NotRemoved ${LANG_TRADCHINESE} "舊版本沒有刪掉，以後可以在「應用程式與功能」裡解除安裝。"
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

!macro WriteEntries ROOT
  WriteRegStr ${ROOT} "${REGKEY}" "" "$INSTDIR"
  WriteRegStr ${ROOT} "${UNINSTKEY}" "DisplayName" "${APPNAME}"
  WriteRegStr ${ROOT} "${UNINSTKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr ${ROOT} "${UNINSTKEY}" "Publisher" "${APPNAME}"
  WriteRegStr ${ROOT} "${UNINSTKEY}" "DisplayIcon" "$INSTDIR\${EXE}"
  WriteRegStr ${ROOT} "${UNINSTKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr ${ROOT} "${UNINSTKEY}" "UninstallString" '"$INSTDIR\uninstall.exe"'
  WriteRegStr ${ROOT} "${UNINSTKEY}" "QuietUninstallString" '"$INSTDIR\uninstall.exe" /S'
  WriteRegDWORD ${ROOT} "${UNINSTKEY}" "NoModify" 1
  WriteRegDWORD ${ROOT} "${UNINSTKEY}" "NoRepair" 1
!macroend

Section "!${APPNAME}" SecMain
  SectionIn RO
!ifndef SMOKE_TEST
  ; A silent install has no folder page: the same check here (a folder that needs administrator rights runs elevated).
  ${If} $Machine != 1
    Call FolderWritable
    ${If} $R0 != 1
      ${If} ${Silent}
        Call RunElevated
      ${Else}
        Abort
      ${EndIf}
    ${EndIf}
  ${EndIf}
!endif
  !include "${FILES_INSTALL}"
  SetOutPath "$INSTDIR"
  WriteUninstaller "$INSTDIR\uninstall.exe"
!ifndef SMOKE_TEST
  ${If} $Machine == 1
    !insertmacro WriteEntries HKLM
  ${Else}
    !insertmacro WriteEntries HKCU
  ${EndIf}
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

; $R9 = 1 when the line $1 of install-files.txt is a plain relative path (no "..", no ":", not rooted).
Function un.SafeLine
  StrCpy $R9 1
  StrLen $R8 $1
  StrCpy $R7 0
  ${If} $R8 == 0
    StrCpy $R9 0
  ${EndIf}
  ${DoWhile} $R7 < $R8
    StrCpy $R6 $1 2 $R7
    ${If} $R6 == ".."
      StrCpy $R9 0
    ${EndIf}
    StrCpy $R6 $1 1 $R7
    ${If} $R6 == ":"
      StrCpy $R9 0
    ${EndIf}
    IntOp $R7 $R7 + 1
  ${Loop}
  StrCpy $R6 $1 1
  ${If} $R6 == "\"
  ${OrIf} $R6 == "/"
    StrCpy $R9 0
  ${EndIf}
FunctionEnd

Section "Uninstall"
  ${If} ${FileExists} "$INSTDIR\install-files.txt"
    ; One relative path per line (UTF-16LE with a byte order mark); folders end with "\" and come after the files, deepest first.
    ClearErrors
    FileOpen $0 "$INSTDIR\install-files.txt" r
    ${IfNot} ${Errors}
      FileReadWord $0 $1
      ${Do}
        ClearErrors
        FileReadUTF16LE $0 $1
        ${If} ${Errors}
          ${ExitDo}
        ${EndIf}
        ${Do}
          StrCpy $2 $1 1 -1
          ${If} $2 == "$\r"
          ${OrIf} $2 == "$\n"
            StrCpy $1 $1 -1
          ${Else}
            ${ExitDo}
          ${EndIf}
        ${Loop}
        Call un.SafeLine
        ${If} $R9 == 1
        ${AndIf} $1 != "install-files.txt"
          StrCpy $2 $1 1 -1
          ${If} $2 == "\"
            StrCpy $1 $1 -1
            ; Python writes __pycache__ beside the plugin runtime's own modules; it is the program's, not the user's.
            RMDir /r "$INSTDIR\$1\__pycache__"
            RMDir "$INSTDIR\$1"
          ${Else}
            Delete "$INSTDIR\$1"
          ${EndIf}
        ${EndIf}
      ${Loop}
      FileClose $0
    ${EndIf}
    Delete "$INSTDIR\install-files.txt"
  ${Else}
    !include "${FILES_UNINSTALL}"
  ${EndIf}
  ; The in-app update's folder (journal, backup of the previous version, downloads).
  RMDir /r "$INSTDIR\.update"
  Delete "$INSTDIR\uninstall.exe"
  RMDir "$INSTDIR"
!ifndef SMOKE_TEST
  Delete "$DESKTOP\${APPNAME}.lnk"
  Delete "$SMPROGRAMS\${APPNAME}\${APPNAME}.lnk"
  Delete "$SMPROGRAMS\${APPNAME}\Uninstall ${APPNAME}.lnk"
  RMDir "$SMPROGRAMS\${APPNAME}"
  ${If} $Machine == 1
    DeleteRegKey HKLM "${UNINSTKEY}"
    DeleteRegKey HKLM "${REGKEY}"
  ${Else}
    DeleteRegKey HKCU "${UNINSTKEY}"
    DeleteRegKey HKCU "${REGKEY}"
  ${EndIf}
!endif
SectionEnd

; Callbacks and helpers after the sections: they use the section indices.
; $R0 = 1 when the current process can create a file in $INSTDIR (made if missing; a folder made only for the test is removed).
Function FolderWritable
  Push $R1
  StrCpy $R0 0
  StrCpy $R1 0
  ${IfNot} ${FileExists} "$INSTDIR\*.*"
    StrCpy $R1 1
  ${EndIf}
  ClearErrors
  CreateDirectory "$INSTDIR"
  ClearErrors
  FileOpen $0 "$INSTDIR\.vela-write-test" w
  ${IfNot} ${Errors}
    FileClose $0
    Delete "$INSTDIR\.vela-write-test"
    StrCpy $R0 1
  ${EndIf}
  ${If} $R1 == 1
    RMDir "$INSTDIR"
  ${EndIf}
  ClearErrors
  Pop $R1
FunctionEnd

; Runs this installer again elevated for $INSTDIR (the user agreed, or a silent install) and ends this run.
Function RunElevated
  StrCpy $0 "/ELEVATED"
  ${If} ${Silent}
    StrCpy $0 "$0 /S"
  ${EndIf}
  ${If} ${SectionIsSelected} ${SecDesktop}
    StrCpy $0 "$0 /DESKTOP"
  ${EndIf}
  ExecShell "runas" "$EXEPATH" "$0 /D=$INSTDIR"
  Quit
FunctionEnd

Function SkipWhenElevated
  ${If} $Machine == 1
    Abort
  ${EndIf}
FunctionEnd

; Leaving the folder page: a folder this user cannot write needs administrator rights, and so will every update (D-PKG-003 2).
Function CheckFolderRights
!ifndef SMOKE_TEST
  ${If} $Machine != 1
    Call FolderWritable
    ${If} $R0 != 1
      MessageBox MB_YESNO|MB_ICONEXCLAMATION "$(NeedsAdmin)" /SD IDYES IDYES +2
      Abort
      Call RunElevated
    ${EndIf}
  ${EndIf}
!endif
FunctionEnd

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "$(Need64)" /SD IDOK
    Abort
  ${EndIf}
  StrCpy $Machine 0
!ifndef SMOKE_TEST
  SetRegView 64
  ${GetParameters} $R2
  ClearErrors
  ${GetOptions} $R2 "/ELEVATED" $R3
  ${IfNot} ${Errors}
    StrCpy $Machine 1
  ${EndIf}
  ClearErrors
  ${GetOptions} $R2 "/DESKTOP" $R3
  ${IfNot} ${Errors}
    !insertmacro SelectSection ${SecDesktop}
  ${EndIf}
  ${If} $Machine == 1
    SetShellVarContext all
    ; As CPack: uninstall the previous per-machine version first (its uninstaller removes only its own files).
    ReadRegStr $0 HKLM "${UNINSTKEY}" "UninstallString"
    ReadRegStr $1 HKLM "${UNINSTKEY}" "InstallLocation"
    ${If} $0 != ""
    ${AndIf} ${FileExists} "$1\uninstall.exe"
      ExecWait '"$1\uninstall.exe" /S _?=$1'
      Delete "$1\uninstall.exe"
      RMDir "$1"
    ${EndIf}
  ${Else}
    SetShellVarContext current
    ; An earlier per-machine copy (1.0.0 went to Program Files): offer to remove it; silent installs only with /REMOVEOLD.
    ReadRegStr $1 HKLM "${UNINSTKEY}" "InstallLocation"
    ${If} $1 != ""
    ${AndIf} ${FileExists} "$1\uninstall.exe"
      StrCpy $R4 0
      ${If} ${Silent}
        ClearErrors
        ${GetOptions} $R2 "/REMOVEOLD" $R3
        ${IfNot} ${Errors}
          StrCpy $R4 1
        ${EndIf}
      ${Else}
        MessageBox MB_YESNO|MB_ICONQUESTION "$(OldMachineCopy)" IDNO +2
        StrCpy $R4 1
      ${EndIf}
      ${If} $R4 == 1
        ; Its uninstaller copies itself to %TEMP% and returns at once: wait until its "Apps & features" entry is gone.
        ExecShell "runas" "$1\uninstall.exe" "/S"
        StrCpy $R5 0
        ${Do}
          Sleep 500
          IntOp $R5 $R5 + 1
          ReadRegStr $0 HKLM "${UNINSTKEY}" "UninstallString"
          ${If} $0 == ""
          ${OrIf} $R5 >= 240
            ${ExitDo}
          ${EndIf}
        ${Loop}
        ${If} $0 != ""
          MessageBox MB_OK|MB_ICONINFORMATION "$(NotRemoved)" /SD IDOK
        ${EndIf}
      ${EndIf}
    ${EndIf}
    ; As CPack: uninstall this user's previous version first.
    ReadRegStr $0 HKCU "${UNINSTKEY}" "UninstallString"
    ReadRegStr $1 HKCU "${UNINSTKEY}" "InstallLocation"
    ${If} $0 != ""
    ${AndIf} ${FileExists} "$1\uninstall.exe"
      MessageBox MB_OKCANCEL|MB_ICONINFORMATION "$(UninstallFirst)" /SD IDOK IDOK +2
      Abort
      ExecWait '"$1\uninstall.exe" /S _?=$1'
      Delete "$1\uninstall.exe"
      RMDir "$1"
    ${EndIf}
  ${EndIf}
!endif
FunctionEnd

Function un.onInit
!ifndef SMOKE_TEST
  SetRegView 64
  StrCpy $Machine 0
  ReadRegStr $1 HKLM "${UNINSTKEY}" "InstallLocation"
  ${If} $1 == $INSTDIR
    StrCpy $Machine 1
    SetShellVarContext all
    ; A per-machine copy needs administrator rights to remove: run again elevated.
    UserInfo::GetAccountType
    Pop $0
    ${If} $0 != "Admin"
      ${GetParameters} $R2
      ExecShell "runas" "$EXEPATH" "$R2"
      Quit
    ${EndIf}
  ${Else}
    SetShellVarContext current
  ${EndIf}
!endif
FunctionEnd

