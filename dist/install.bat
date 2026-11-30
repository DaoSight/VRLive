@echo off
setlocal
REM ---------------------------------------------------------------------------
REM  VRLive install helper.
REM
REM  Puts the two native DLLs where BepInEx looks for them:
REM      VRLiveBootstrap.dll  ->  BepInEx\plugins\
REM      VRLiveNative.dll     ->  BepInEx\VRLive\
REM
REM  Both target folders are created if missing, so this also works before
REM  BepInEx itself is installed - the DLLs just sit there until it is.
REM  Run it once, then restart VaM.
REM
REM  Source of the DLLs, in this order:
REM    1. Custom\Scripts\VRLive\dist\          (zip or manual install)
REM    2. AddonPackages\DaoSight.VRLive.*.var  (Hub / Package Manager install)
REM ---------------------------------------------------------------------------

set "HERE=%~dp0"
for %%I in ("%HERE%..\..\..") do set "ROOT=%%~fI"

if not exist "%ROOT%\Custom" goto :noroot

set "SRC=%ROOT%\Custom\Scripts\VRLive\dist"
if exist "%SRC%\VRLiveNative.dll" goto :have

REM ---------- dist is not on disk: the plugin lives inside a .var ----------
echo [VRLive] dist\ not on disk, reading the DLLs out of the package...
set "VAR="
for %%F in ("%ROOT%\AddonPackages\DaoSight.VRLive.*.var") do set "VAR=%%~fF"
if "%VAR%"=="" goto :novar
REM without a match, for hands back the literal pattern with the *, so re-check
if not exist "%VAR%" goto :novar
echo [VRLive] package: %VAR%

set "TMP=%TEMP%\vrlive_pkg"
if exist "%TMP%" rd /s /q "%TMP%"
mkdir "%TMP%" 2>nul

REM tar ships with Windows 10 1803+ and reads .var fine (it is a zip)
tar -xf "%VAR%" -C "%TMP%" >nul 2>&1
if exist "%TMP%\Custom\Scripts\VRLive\dist\VRLiveNative.dll" goto :unpacked

REM older systems: hand it to PowerShell instead
powershell -NoProfile -ExecutionPolicy Bypass -Command "Expand-Archive -LiteralPath '%VAR%' -DestinationPath '%TMP%' -Force" >nul 2>&1
if not exist "%TMP%\Custom\Scripts\VRLive\dist\VRLiveNative.dll" goto :badpkg

:unpacked
set "SRC=%TMP%\Custom\Scripts\VRLive\dist"

:have
mkdir "%ROOT%\BepInEx\plugins" 2>nul
mkdir "%ROOT%\BepInEx\VRLive" 2>nul

copy /y "%SRC%\VRLiveBootstrap.dll" "%ROOT%\BepInEx\plugins\" >nul
if errorlevel 1 goto :locked
copy /y "%SRC%\VRLiveNative.dll" "%ROOT%\BepInEx\VRLive\" >nul
if errorlevel 1 goto :locked

echo.
echo    VRLiveBootstrap.dll  ->  BepInEx\plugins\
echo    VRLiveNative.dll     ->  BepInEx\VRLive\
echo.
echo Done. Restart VaM.

if exist "%ROOT%\BepInEx\core\BepInEx.Preloader.dll" goto :end
echo.
echo NOTE: BepInEx itself is not installed yet. The DLLs above are already in
echo       place and will be used as soon as you install BepInEx.
goto :end

:novar
echo.
echo [VRLive] Neither AddonPackages\DaoSight.VRLive.*.var nor dist\ was found.
echo          Reinstall the plugin first.
goto :end

:badpkg
echo.
echo [VRLive] Could not unpack the .var (tar and PowerShell both failed).
echo          Unzip DaoSight.VRLive.*.var by hand and copy dist\VRLive*.dll
echo          into BepInEx yourself.
goto :end

:locked
echo.
echo [VRLive] Copy failed - the target DLL is probably in use.
echo          Close VaM completely and run this again.
goto :end

:noroot
echo.
echo [VRLive] Unexpected layout: "%ROOT%" has no Custom folder.
echo          Put this file back into Custom\PluginData\VRLive and run it.
goto :end

:end
echo.
pause
