@echo off
setlocal

REM ---------------------------------------------------------------
REM  Build VRLiveBootstrap.dll - the BepInEx plugin that loads the
REM  native DLL and calls VRLive_Init.
REM
REM  It has to be compiled against the exact assemblies VaM loads:
REM  VaM 1.22 runs the Unity 2018.1 legacy Mono profile (BepInEx reports
REM  CLR 2.0.50727, Managed\mscorlib.dll is the .NET 3.5 level one).
REM  Compiling against local .NET 4.x reference assemblies would produce
REM  an assembly asking for mscorlib 4.0.0.0 and fail to load there.
REM  Hence /nostdlib+ and explicit /r: paths into VaM_Data\Managed.
REM
REM  Usage:
REM    build_bootstrap.bat "D:\VaM"    build, then copy into that VaM
REM    build_bootstrap.bat             build only
REM    set VAM=D:\VaM & build_bootstrap.bat
REM
REM  ASCII only - cmd.exe reads .bat as GBK on a Chinese Windows.
REM ---------------------------------------------------------------

set VAM=%~1
if "%VAM%"=="" set VAM=%VAM_DIR%

if "%VAM%"=="" (
    echo [ERR] no VaM directory given.
    echo       build_bootstrap.bat "D:\path\to\VaM"
    echo       It is needed for VaM_Data\Managed and BepInEx\core.
    exit /b 1
)

set CSCR=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set MANAGED=%VAM%\VaM_Data\Managed
set BEPCORE=%VAM%\BepInEx\core

if not exist "%CSCR%" (
    echo [ERR] csc.exe not found
    exit /b 1
)
if not exist "%MANAGED%\mscorlib.dll" (
    echo [ERR] %MANAGED%\mscorlib.dll not found - wrong VaM directory?
    exit /b 1
)
if not exist "%BEPCORE%\BepInEx.dll" (
    echo [ERR] BepInEx.dll not found - install BepInEx 5.4.23.6 first
    exit /b 1
)

cd /d "%~dp0"

echo [1/2] compile...
"%CSCR%" /nologo /noconfig /nostdlib+ /target:library /platform:x64 /codepage:65001 /out:VRLiveBootstrap.dll /r:"%MANAGED%\mscorlib.dll" /r:"%MANAGED%\System.dll" /r:"%MANAGED%\System.Core.dll" /r:"%MANAGED%\UnityEngine.dll" /r:"%MANAGED%\UnityEngine.CoreModule.dll" /r:"%BEPCORE%\BepInEx.dll" Loader.cs
if errorlevel 1 (
    echo [ERR] compile failed
    exit /b 1
)

echo [2/2] deploy...
if not exist "%VAM%\BepInEx\plugins" mkdir "%VAM%\BepInEx\plugins"
copy /y VRLiveBootstrap.dll "%VAM%\BepInEx\plugins\VRLiveBootstrap.dll" >nul
if errorlevel 1 (
    echo [WARN] copy failed - is VaM running?
    exit /b 1
)

echo.
echo DONE
dir /b "%VAM%\BepInEx\plugins\VRLiveBootstrap.dll"
endlocal
