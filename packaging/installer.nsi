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
; Defines from the build script: VERSION (x.y.z), STAGE (the program folder to pack), OUTFILE, FILES_INSTALL, FILES_UNINSTALL,
; LICENSE_FILE. SMOKE_TEST (optional, for the build script's self-test only): per-user, no registry, no shortcuts.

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
