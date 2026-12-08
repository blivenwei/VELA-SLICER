@echo off
rem Vela Slicer.NET: starts the desktop app with the slicing engine in slicecore\ and the presets in resources\.
setlocal
set "VELA_SLICECORE_STANDALONE=1"
set "VELA_SLICECORE_WORKER=%~dp0slicecore\slicecore.exe"
set "VELA_DEPLOYMENT_DIR=%~dp0"
if not defined VELA_DATA_DIR if not defined ORCA_DATA_DIR set "VELA_DATA_DIR=%~dp0user-data"
start "" "%~dp0Vela.Desktop.exe" %*
endlocal
