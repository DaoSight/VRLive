@echo off
setlocal
REM ---------------------------------------------------------------------------
REM  VRLive native install helper
REM
REM  Copies the two native DLLs to where BepInEx looks for them:
REM      VRLiveBootstrap.dll  ->  BepInEx\plugins\
REM      VRLiveNative.dll     ->  BepInEx\VRLive\
REM
REM  Usage: unzip this package into your VaM folder (the one with VaM.exe),
REM  then run this file. Both target folders are created if missing, so this
REM  also works when BepInEx gets installed afterwards.
REM
REM  This script ships in the separate native ZIP only. It is deliberately NOT
REM  inside the .var: VaM does not allow a plugin package to carry or install
REM  executables, and this is the only reason the native layer is a second
REM  download.
REM ---------------------------------------------------------------------------

set "HERE=%~dp0"
set "ROOT="

REM  case 1: unzipped into VaM\VRLive-Native\  - the VaM folder is one level up
for %%I in ("%HERE%..") do if exist "%%~fI\VaM.exe" set "ROOT=%%~fI"
REM  case 2: unzipped straight into the VaM folder
if not defined ROOT if exist "%HERE%VaM.exe" set "ROOT=%HERE:~0,-1%"

if not defined ROOT goto :noroot
if not exist "%HERE%VRLiveNative.dll" goto :nodll

mkdir "%ROOT%\BepInEx\plugins" 2>nul
mkdir "%ROOT%\BepInEx\VRLive" 2>nul

copy /y "%HERE%VRLiveBootstrap.dll" "%ROOT%\BepInEx\plugins\" >nul
if errorlevel 1 goto :locked
copy /y "%HERE%VRLiveNative.dll" "%ROOT%\BepInEx\VRLive\" >nul
if errorlevel 1 goto :locked

echo.
echo    %ROOT%\
echo      VRLiveBootstrap.dll  ->  BepInEx\plugins\
echo      VRLiveNative.dll     ->  BepInEx\VRLive\
echo.
echo Done. Restart VaM.

if exist "%ROOT%\BepInEx\core\BepInEx.Preloader.dll" goto :end
echo.
echo NOTE: BepInEx is not installed yet. The DLLs above are already in place
echo       and will be picked up as soon as you install it.
goto :end

:locked
echo.
echo [VRLive] Copy failed - the target DLL is probably in use.
echo          Close VaM completely and run this again.
goto :end

:nodll
echo.
echo [VRLive] VRLiveNative.dll is not next to this script.
echo          Unzip the whole package first, then run install.bat from there.
goto :end

:noroot
echo.
echo [VRLive] Can't find VaM.exe.
echo          Unzip this package into your VaM folder (next to VaM.exe) and
echo          run install.bat from there.
goto :end

:end
echo.
pause
